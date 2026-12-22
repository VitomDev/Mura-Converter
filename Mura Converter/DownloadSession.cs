using System.IO;
using System.Text.Json;

namespace Mura_Converter;

/// <summary>
/// Follows what yt-dlp says during one download, and delivers each file as soon as it is finished.
/// </summary>
internal sealed class DownloadSession
{
    // Posts with more items than this only get the first ones, unless "all" is ticked.
    internal const int MaxPostItems = 20;
    // With the output folder gone, going on would only fill the system drive.
    private const int MaxFailedDeliveries = 3;

    /// <summary>A list being downloaded: a playlist, a post, or a show that comes in parts.</summary>
    private sealed class ListState
    {
        public bool IsShow;
        public string? Title;
        /// <summary>How many entries yt-dlp set out to download.</summary>
        public int? Entries;
        public int Shows;
        public int Skipped;
        public List<FinishedFile> Parts = new();
    }

    private sealed record FinishedFile(string Path, string? Title, string? Playlist, int? Index, string? Id);

    private readonly string staging;
    private readonly DownloadRequest request;
    private readonly IProgress<DownloadProgress>? progress;
    private readonly CancellationToken closing;
    private readonly string? record;
    private readonly bool isAudio;

    // Files are delivered on yt-dlp's output thread; whoever ends the download waits for the one in course.
    private readonly object delivering = new();
    private bool closed;

    private readonly Stack<ListState> lists = new();
    // A show whose parts yt-dlp is joining right now.
    private ListState? joining;
    private readonly List<string> errors = new();
    private readonly CancellationTokenSource giveUp = new();
    private Deliveries deliveries;
    private Delivery? waitingForCover;
    private string? lastPath;
    private string? keptPath;
    private string? keptError;
    private string? title;
    private string? counter;
    private string? note;
    private int saved;
    private int skipped;
    private int total;
    private int failedInARow;
    private int stream;
    private double lastPercent;
    // In the list that is ending, and in all of them.
    private int links;
    private int linked;
    private int beyondLimit;

    public DownloadSession(string staging, DownloadRequest request, IProgress<DownloadProgress>? progress, CancellationToken closing)
    {
        this.staging = staging;
        this.request = request;
        this.progress = progress;
        this.closing = closing;
        deliveries = new Deliveries(staging);
        isAudio = request.Kind == MediaKind.Audio;
        record = request.WholePlaylist ? PlaylistRecord.PathFor(request) : null;
        ReplacesCover = request is { Kind: MediaKind.Audio, AudioFormat: AudioFormat.Mp3 or AudioFormat.M4a, WholePlaylist: false,
                                     CoverStream: not null, CoverSeconds: not null };
    }

    /// <summary>The chosen frame replaces the thumbnail in the last file, so that one waits until yt-dlp ends.</summary>
    public bool ReplacesCover { get; }

    /// <summary>
    /// The link is one show in parts, and this pass left some of them out as if it were a list.
    /// </summary>
    public bool NeedsWholeShow { get; private set; }

    /// <summary>Canceled when files can't be delivered any more.</summary>
    public CancellationToken GivenUp => giveUp.Token;

    public string? CoverTarget => waitingForCover is { } d ? deliveries.PathOf(d) : null;

    // ---------- yt-dlp's output ----------

    public void OnError(string line)
    {
        if (line.StartsWith("ERROR:", StringComparison.Ordinal))
            AddError(line["ERROR:".Length..].Trim());
    }

    private void AddError(string error)
    {
        lock (errors)
            errors.Add(error);
    }

    public void OnLine(string line)
    {
        if (line.StartsWith(YtDlpService.ProgressTag, StringComparison.Ordinal))
        {
            var p = YtDlpService.ParseProgress(line[YtDlpService.ProgressTag.Length..]);
            // Video downloads fetch video then audio: a drop in percent means the second stream started.
            if (p.percent.HasValue && p.percent < lastPercent - 50)
                stream++;
            if (p.percent.HasValue)
                lastPercent = p.percent.Value;
            Report(!isAudio && stream > 0 ? "Downloading audio" : "Downloading", p.percent, p.detail);
        }
        else if (YtDlpService.ParseTagged(line, YtDlpService.TitleTag) is { } start)
            OnStart(start);
        else if (YtDlpService.ParseTagged(line, YtDlpService.FileTag) is { } file)
            OnFile(file);
        else if (After(line, YtDlpService.LinksTag) is { } types)
            // The types of a list's entries: those still "url" or "url_transparent" were left alone.
            links = types.Split("\"url").Length - 1;
        else if (YtDlpService.ParseTagged(line, YtDlpService.ListTag) is { } list)
            OnListEnd(list);
        else if (After(line, "[download] Downloading playlist: ") is { } playlist)
            lists.Push(new ListState { Title = playlist });
        else if (After(line, "[download] Downloading multi_video: ") is { } show)
            lists.Push(new ListState { Title = show, IsShow = true });
        else if (After(line, "[download] Finished downloading playlist: ") != null)
            FinishShow();
        else if (line.EndsWith(" has already been recorded in the archive", StringComparison.Ordinal))
        {
            if (lists.TryPeek(out var current))
                current.Skipped++;
        }
        else if (line.StartsWith("[Merger]") || line.StartsWith("[ExtractAudio]") ||
                 line.StartsWith("[VideoRemuxer]") || line.StartsWith("[EmbedThumbnail]"))
            Report(isAudio ? $"Converting to {request.AudioFormat.ToString().ToUpperInvariant()}" : "Merging video and audio", null, null);
        else if (line.StartsWith("[Concat]"))
            Report("Joining the parts", null, null);
    }

    private static string? After(string line, string start) =>
        line.StartsWith(start, StringComparison.Ordinal) ? line[start.Length..] : null;

    private void Report(string stage, double? percent, string? detail) =>
        progress?.Report(new DownloadProgress(counter + stage, percent, detail, title));

    private void OnStart(JsonElement start)
    {
        title = YtDlpService.GetString(start, "title");
        var index = YtDlpService.GetInt(start, "playlist_index");
        var count = YtDlpService.GetInt(start, "n_entries");
        counter = index.HasValue && count.HasValue ? $"{index}/{count} · " : null;
        if (count.HasValue && lists.TryPeek(out var current))
            current.Entries = count;
        stream = 0;
        lastPercent = 0;
        Report("Downloading", 0, null);
    }

    private void OnFile(JsonElement file)
    {
        var path = YtDlpService.GetString(file, "filepath");
        // Only files yt-dlp has just written in this download's own folder.
        if (path == null || !YtDlpService.IsInside(path, staging) || !File.Exists(path))
            return;

        var finished = new FinishedFile(path, YtDlpService.GetString(file, "title"),
            YtDlpService.GetString(file, "playlist_title") ?? YtDlpService.GetString(file, "playlist_id"),
            YtDlpService.GetInt(file, "playlist_index"),
            PlaylistRecord.IdOf(YtDlpService.GetString(file, "extractor_key"), YtDlpService.GetString(file, "id")));
        // yt-dlp still needs the parts of a show, to join them.
        if (lists.TryPeek(out var current) && current.IsShow)
            current.Parts.Add(finished);
        else
            Finish(path, FileNames.For(request, finished.Title, finished.Playlist, finished.Index), finished.Id);
    }

    private void OnListEnd(JsonElement info)
    {
        var list = lists.Count > 0 ? lists.Pop() : new ListState();
        list.IsShow = YtDlpService.GetString(info, "_type") == "multi_video";
        list.Title = YtDlpService.GetString(info, "title") ?? list.Title;
        var count = YtDlpService.GetInt(info, "playlist_count") ?? 0;

        if (list.IsShow)
        {
            if (lists.TryPeek(out var parent))
                parent.Shows++;
            else
                total++;
            if (!request.WholePlaylist && !WholeShow && (links > 0 || count > MaxPostItems))
                NeedsWholeShow = true;
            else if (list.Parts.Count > 0)
                joining = list;
            else if (list.Skipped > 0)
                skipped++;
            return;
        }

        skipped += list.Skipped;
        // yt-dlp's playlist_count also counts videos that YouTube hides, so it is not used for the total.
        total += list.Entries ?? list.Shows + list.Skipped + links;
        if (!request.WholePlaylist)
        {
            linked += links;
            beyondLimit = Math.Max(beyondLimit, count - MaxPostItems);
        }
    }

    /// <summary>This pass downloads all the parts of a show.</summary>
    public bool WholeShow { get; init; }

    private void FinishShow()
    {
        if (joining is not { } show)
            return;
        joining = null;

        // yt-dlp deletes the parts once they are joined.
        var joined = Directory.GetFiles(staging, YtDlpService.JoinedPrefix + "*").FirstOrDefault();
        var parent = lists.TryPeek(out var outer) ? outer.Title : null;
        if (joined != null && !show.Parts.Any(p => File.Exists(p.Path)))
        {
            var name = FileNames.For(request with { WholePlaylist = request.WholePlaylist && parent != null }, show.Title, parent, null);
            Finish(joined, name, show.Parts.Select(p => p.Id).ToArray());
            return;
        }

        if (joined != null)
        {
            try { File.Delete(joined); } catch { /* deleted with the folder */ }
        }
        note = $"The parts of “{show.Title}” could not be joined, so they were saved one by one.";
        var before = saved;
        foreach (var part in show.Parts.Where(p => File.Exists(p.Path)))
            Finish(part.Path, FileNames.For(request with { WholePlaylist = true }, part.Title, show.Title, part.Index));
        // One show, however many files.
        saved = Math.Min(saved, before + 1);
    }

    // ---------- Delivery ----------

    private void Finish(string path, string name, params string?[] ids)
    {
        lock (delivering)
        {
            if (closed)
                return;
            var delivery = deliveries.Add(path, request.OutputFolder, name, record, ids.OfType<string>().ToArray());
            if (!ReplacesCover)
            {
                Deliver(delivery);
                return;
            }
            // Only the last file gets the cover, as there may be several in a post.
            if (waitingForCover != null)
                Deliver(waitingForCover);
            waitingForCover = delivery;
        }
    }

    private void Deliver(Delivery delivery)
    {
        Report("Saving", null, null);
        try
        {
            lastPath = deliveries.Deliver(delivery, closing);
            saved++;
            failedInARow = 0;
        }
        catch (OperationCanceledException)
        {
            // Mura is closing: the next session goes on with it.
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            keptPath = deliveries.PathOf(delivery);
            keptError = ex.Message;
            AddError(ex.Message);
            if (++failedInARow >= MaxFailedDeliveries)
                giveUp.Cancel();
        }
    }

    /// <summary>
    /// After yt-dlp ends, or is stopped: waits for the file being delivered, and delivers what was finished.
    /// </summary>
    public void Close(bool stopped = false)
    {
        lock (delivering)
        {
            if (closed)
                return;
            // Its last line may be missing. If it was stopped, the show may be half joined.
            if (!stopped)
                FinishShow();
            if (waitingForCover is { } delivery)
            {
                waitingForCover = null;
                Deliver(delivery);
            }
            closed = true;
        }
    }

    public void Clean()
    {
        lock (delivering)
            closed = true;
        deliveries.Clean();
    }

    public bool HasSaved => saved > 0;

    /// <summary>What to tell the user. Throws the first error if nothing was saved.</summary>
    public DownloadResult Result(int exitCode, IEnumerable<string> alreadyThere)
    {
        if (beyondLimit > 0)
            total += beyondLimit;
        if (linked + beyondLimit > 0)
            note = YtDlpService.LeftOut(request.Url, linked + beyondLimit, nothingSaved: saved == 0);

        if (saved == 0 && keptPath == null && skipped == 0)
            throw new InvalidOperationException(errors.Count > 0 ? errors[0] : note ?? $"yt-dlp exited with code {exitCode}.");

        return new DownloadResult(lastPath ?? keptPath ?? alreadyThere.FirstOrDefault() ?? "", saved,
            Math.Max(total - skipped, saved + (saved == 0 && keptPath != null ? 1 : 0)), errors, skipped, note,
            keptPath == null ? null : new KeptFile(keptPath, keptError!));
    }
}
