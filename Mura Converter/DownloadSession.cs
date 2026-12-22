using System.IO;
using System.Text;
using System.Text.Json;

namespace Mura_Converter;

/// <summary>
/// Follows one run of yt-dlp, and delivers each file as soon as it is finished.
/// <para>
/// yt-dlp writes down what it finishes in a file of the private folder. That file, and not what it
/// says on screen, decides what is delivered: nothing is lost if Mura reads it late. yt-dlp never
/// deletes nor joins what it downloaded; that is done here.
/// </para>
/// </summary>
internal sealed class DownloadSession
{
    // Posts with more items than this only get the first ones, unless "all" is ticked.
    internal const int MaxPostItems = 20;
    // With the output folder gone, going on would only fill the system drive.
    private const int MaxFailedDeliveries = 3;
    internal static long MaxStuckBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>Where yt-dlp writes down, in order, what it starts and finishes.</summary>
    internal const string LogName = "finished.txt";
    internal const string TargetMark = "to ", StartMark = "start ", FileMark = "file ", ListMark = "list ";

    // The files a download can leave when a step after it fails.
    private static readonly string[] MediaExtensions =
        { ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".3gp", ".flv", ".avi", ".ts", ".mp3", ".m4a", ".opus", ".ogg", ".oga", ".aac", ".flac", ".wav", ".mka" };

    /// <summary>Where the files of a run go: with their names, all that is needed to save them later.</summary>
    private sealed record Target(string Folder, bool WholePlaylist, TimeSpan? TrimStart, TimeSpan? TrimEnd);

    /// <summary>A finished file as yt-dlp wrote it down, and the place it has if nothing more is known. Folder is null if it is not known.</summary>
    internal sealed record LoggedFile(string Path, string? Folder, string Name);

    /// <summary>A file of this run. ListId and ListTitle are those of the list it came in, if any.</summary>
    private sealed record Item(string Path, string? Title, string? Id, string? Site, string? Url, string? ListId, string? ListTitle, int? Index, string? ListUrl);

    private readonly string staging;
    private readonly DownloadRequest request;
    private readonly IProgress<DownloadProgress>? progress;
    private readonly CancellationToken closing;
    private readonly PlaylistPlan? plan;
    private readonly string? record;
    private readonly bool isAudio;

    // Files are delivered on yt-dlp's output thread; whoever ends the download waits for the one in course.
    private readonly object delivering = new();
    private readonly Deliveries deliveries;
    private readonly CancellationTokenSource giveUp = new();
    private bool closed;
    private long read;

    // Files of a list that may be a show in parts: it is only known when the list ends.
    private readonly List<Item> waiting = new();
    // By their name without extension.
    private readonly Dictionary<string, Item> unfinished = new();
    private readonly List<string> errors = new();
    private readonly List<KeptFile> kept = new();
    private readonly HashSet<string> notedLists = new();
    private Delivery? waitingForCover;
    private string? lastPath;
    private string? title;
    private string? counter;
    private string? note;
    private int joined;
    private int saved;
    private int total;
    private int links;
    private int beyondLimit;
    private int failedInARow;
    private int stream;
    private double lastPercent;
    private bool endedInShow;

    public DownloadSession(string staging, DownloadRequest request, IProgress<DownloadProgress>? progress, CancellationToken closing,
        PlaylistPlan? plan = null)
    {
        this.staging = staging;
        this.request = request;
        this.progress = progress;
        this.closing = closing;
        this.plan = plan;
        deliveries = new Deliveries(staging);
        isAudio = request.Kind == MediaKind.Audio;
        record = request.WholePlaylist ? PlaylistRecord.PathFor(request) : null;
        ReplacesCover = request is { Kind: MediaKind.Audio, AudioFormat: AudioFormat.Mp3 or AudioFormat.M4a, WholePlaylist: false,
                                     CoverStream: not null, CoverSeconds: not null };
    }

    /// <summary>
    /// Starts every line for Mura on yt-dlp's output. It changes each time, so a title can't imitate it.
    /// The "#" keeps yt-dlp from taking a tag alone for the name of a field.
    /// </summary>
    public string Tag { get; } = $"mura#{Guid.NewGuid():N}#";

    /// <summary>The chosen frame replaces the thumbnail in the last file, so that one waits until yt-dlp ends.</summary>
    public bool ReplacesCover { get; }

    /// <summary>This pass downloads all the parts of a show.</summary>
    public bool WholeShow { get; init; }

    /// <summary>Joins the parts of a show in a new file.</summary>
    public Func<IReadOnlyList<string>, string, CancellationToken, Task<bool>> JoinParts { get; init; } = YtDlpService.JoinAsync;

    /// <summary>The link is one show in parts, and this pass left some of them out as if it were a list.</summary>
    public bool NeedsWholeShow { get; private set; }

    /// <summary>Canceled when files can't be delivered any more.</summary>
    public CancellationToken GivenUp => giveUp.Token;

    public string? CoverTarget => waitingForCover is { } d ? deliveries.PathOf(d) : null;

    // ---------- yt-dlp's output: only for the progress ----------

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
        if (!line.StartsWith(Tag, StringComparison.Ordinal) || line.Length == Tag.Length)
            return;
        var text = line[(Tag.Length + 1)..];
        switch (line[Tag.Length])
        {
            case YtDlpService.ProgressLine:
                var p = YtDlpService.ParseProgress(text);
                // Video downloads fetch video then audio: a drop in percent means the second stream started.
                if (p.percent.HasValue && p.percent < lastPercent - 50)
                    stream++;
                if (p.percent.HasValue)
                    lastPercent = p.percent.Value;
                Report(!isAudio && stream > 0 ? "Downloading audio" : "Downloading", p.percent, p.detail);
                break;
            case YtDlpService.StartLine:
                Read();
                if (YtDlpService.ParseObject(text) is { } start)
                    OnStart(start);
                break;
            case YtDlpService.ConvertLine:
                Report(isAudio ? $"Converting to {request.AudioFormat.ToString().ToUpperInvariant()}" : "Finishing the video", null, null);
                break;
            case YtDlpService.EndLine:
                Read();
                break;
        }
    }

    private void Report(string stage, double? percent, string? detail) =>
        progress?.Report(new DownloadProgress(counter + stage, percent, detail, title));

    private void OnStart(JsonElement start)
    {
        title = YtDlpService.GetString(start, "title");
        var number = YtDlpService.GetInt(start, "playlist_autonumber");
        var count = YtDlpService.GetInt(start, "n_entries");
        counter = number.HasValue && count.HasValue ? $"{number}/{count} · " : null;
        stream = 0;
        lastPercent = 0;
        Report("Downloading", 0, null);
    }

    // ---------- What yt-dlp wrote down ----------

    /// <summary>The first line of yt-dlp's list, for the next session if Mura is killed in this one.</summary>
    public void WriteTarget() =>
        File.WriteAllText(Path.Combine(staging, LogName), TargetMark + JsonSerializer.Serialize(
            new Target(Path.GetFullPath(request.OutputFolder), request.WholePlaylist, request.TrimStart, request.TrimEnd)) + "\n");

    /// <summary>The finished files that the list of a private folder names, of an earlier session.</summary>
    internal static List<LoggedFile> ReadLoggedFiles(string staging)
    {
        var result = new List<LoggedFile>();
        var path = Path.Combine(staging, LogName);
        if (!File.Exists(path))
            return result;
        Target? target = null;
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith(TargetMark, StringComparison.Ordinal))
            {
                try { target ??= JsonSerializer.Deserialize<Target>(line[TargetMark.Length..]); } catch (JsonException) { }
            }
            else if (line.StartsWith(FileMark, StringComparison.Ordinal) && ParseItem(line[FileMark.Length..], "filepath") is { } item)
            {
                var request = new DownloadRequest("", default, default, default, 0, target?.WholePlaylist == true, target?.TrimStart, target?.TrimEnd, "");
                result.Add(new LoggedFile(item.Path, target?.Folder, NameOf(request, item)));
            }
        }
        return result;
    }

    private static string NameOf(DownloadRequest request, Item item) =>
        FileNames.For(request, item.Title, item.ListTitle ?? item.ListId, item.Index);

    /// <summary>Call it when yt-dlp has ended, before looking at NeedsWholeShow or CoverTarget.</summary>
    public void ReadToEnd() => Read();

    /// <summary>Handles what is new in yt-dlp's list of finished files.</summary>
    private void Read()
    {
        lock (delivering)
        {
            if (closed)
                return;
            foreach (var line in ReadNewLines())
            {
                if (line.StartsWith(StartMark, StringComparison.Ordinal))
                {
                    if (ReadItem(line[StartMark.Length..], "filename") is { } item)
                        unfinished[Path.GetFileNameWithoutExtension(item.Path)] = item;
                }
                else if (line.StartsWith(FileMark, StringComparison.Ordinal))
                {
                    if (ReadItem(line[FileMark.Length..], "filepath") is { } item)
                    {
                        unfinished.Remove(Path.GetFileNameWithoutExtension(item.Path));
                        OnFile(item);
                    }
                }
                else if (line.StartsWith(ListMark, StringComparison.Ordinal))
                {
                    var parts = line[ListMark.Length..].Split('\t');
                    if (YtDlpService.ParseObject(parts[0]) is { } list)
                        OnListEnd(list, YtDlpService.ParseTypes(parts.ElementAtOrDefault(1)));
                }
            }
        }
    }

    private List<string> ReadNewLines()
    {
        var path = Path.Combine(staging, LogName);
        if (!File.Exists(path))
            return new();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = read;
        var bytes = new byte[file.Length - read];
        file.ReadExactly(bytes);
        // The last line may still be half written.
        var end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        read += end;
        return Encoding.UTF8.GetString(bytes, 0, end).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private Item? ReadItem(string json, string pathField)
    {
        var item = ParseItem(json, pathField);
        // Only files in this download's own folder.
        if (item == null || YtDlpService.IsInside(item.Path, staging))
            return item;
        AddError("yt-dlp saved a file outside its folder: " + item.Path);
        return null;
    }

    private static Item? ParseItem(string json, string pathField)
    {
        if (YtDlpService.ParseObject(json) is not { } info || YtDlpService.GetString(info, pathField) is not { } path)
            return null;
        string? Text(string name) => YtDlpService.GetString(info, name);
        return new Item(path, Text("title"), Text("id"), Text("extractor_key"), Text("original_url"),
            Text("playlist_id"), Text("playlist_title"), YtDlpService.GetInt(info, "playlist_index"), Text("playlist_webpage_url"));
    }

    private void OnFile(Item item)
    {
        // Not only when the list ends: if this is canceled, its videos are recognized next time.
        NoteList(item.ListUrl);
        if (!File.Exists(item.Path))
            AddError($"“{item.Title}” disappeared before it could be saved.");
        else if (item.ListId == null && item.ListTitle == null || plan?.IsPlaylist(item.ListId, item.ListTitle) == true)
            Finish(item);
        else
        {
            waiting.Add(item);
            // If Mura is killed before the list ends, the next session saves it as it is.
            deliveries.Add(item.Path, request.OutputFolder, NameOf(request, item), record, PlaceIn(item));
        }
    }

    private static PlaylistItem? PlaceIn(Item item) => PlaylistRecord.ItemFor(item.ListId, item.Site, item.Id, item.Url, item.Index);

    private void OnListEnd(JsonElement list, IReadOnlyList<string?> types)
    {
        var id = YtDlpService.GetString(list, "id");
        var listTitle = YtDlpService.GetString(list, "title");
        var url = YtDlpService.GetString(list, "original_url");
        // Without requested_entries it was the whole list. Failed entries count here, but have no type.
        var all = YtDlpService.GetInt(list, "playlist_count") ?? 0;
        var count = list.TryGetProperty("requested_entries", out var requested) && requested.ValueKind == JsonValueKind.Array
            ? requested.GetArrayLength() : all;
        var linked = types.Count(t => t is "url" or "url_transparent");
        var items = waiting.Where(i => i.ListId == id && i.ListTitle == listTitle).ToList();
        waiting.RemoveAll(items.Contains);

        endedInShow = YtDlpService.GetString(list, "_type") == "multi_video";
        if (endedInShow)
        {
            if (!request.WholePlaylist && !WholeShow && (linked > 0 || all > MaxPostItems))
            {
                NeedsWholeShow = true;
                deliveries.Forget(items.Select(i => i.Path));
            }
            else if (items.Count > 0)
                FinishShow(items, listTitle ?? id, items.Count == count,
                    PlaceOf(url) is { } place ? PlaylistRecord.ItemFor(place.List, YtDlpService.GetString(list, "extractor_key"), id, url, place.Index) : null, url);
            return;
        }

        if (NeedsWholeShow)
        {
            // The second pass brings them again, with the show.
            deliveries.Forget(items.Select(i => i.Path));
            return;
        }

        foreach (var item in items)
            Finish(item);
        // The lists inside this one count their own entries.
        total += count - types.Count(t => t == "playlist");
        if (!request.WholePlaylist)
        {
            links += linked;
            beyondLimit += Math.Max(all - MaxPostItems, 0);
        }
        NoteList(url);
    }

    /// <summary>Notes that an entry of the playlist is another list, so that next time Mura looks inside.</summary>
    private void NoteList(string? url)
    {
        if (record != null && url != null && PlaceOf(url) != null && notedLists.Add(url))
            PlaylistRecord.AddList(record, url);
    }

    private (string? List, string? Title, int Index)? PlaceOf(string? url) => plan?.Find(url);

    private void FinishShow(List<Item> parts, string? show, bool complete, PlaylistItem? place, string? url)
    {
        var parent = request.WholePlaylist ? PlaceOf(url)?.Title ?? plan?.Title : null;
        var file = complete ? Join(parts) : null;
        if (file != null)
        {
            Finish(file, FileNames.For(request with { WholePlaylist = parent != null }, show, parent, PlaceOf(url)?.Index), place,
                replaces: parts.Select(p => p.Path));
            return;
        }

        note = $"The parts of “{show}” could not be joined, so they were saved one by one.";
        var before = saved;
        for (var i = 0; i < parts.Count; i++)
        {
            // With a part missing the show is not noted as saved: next time it is downloaded again.
            Finish(parts[i].Path, FileNames.For(request with { WholePlaylist = true }, parts[i].Title, show, parts[i].Index),
                complete && place != null ? place with { Part = i + 1, Parts = parts.Count } : null);
        }
        // One show, however many files.
        saved = Math.Min(saved, before + 1);
    }

    /// <summary>Joins the parts in a new file and leaves them where they are. Null if it can't be done well.</summary>
    private string? Join(List<Item> parts)
    {
        if (parts.Count == 1)
            return parts[0].Path;
        Report("Joining the parts", null, null);
        try
        {
            var extension = parts.Select(p => Path.GetExtension(p.Path)).Distinct().ToArray() is [var only] ? only : ".mkv";
            var output = Path.Combine(staging, $"joined-{++joined:00000}{extension}");
            return JoinParts(parts.Select(p => p.Path).ToList(), output, closing).GetAwaiter().GetResult() ? output : null;
        }
        catch (OperationCanceledException)
        {
            // Mura is closing: the parts are left for the next session.
            return null;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            return null;
        }
    }

    // ---------- Delivery ----------

    private void Finish(Item item)
    {
        // yt-dlp goes on when a conversion fails, with the file as it came.
        if (!IsConverted(item.Path))
            NoteUnconverted(item);
        Finish(item.Path, NameOf(request, item), PlaceIn(item));
    }

    private bool IsConverted(string path)
    {
        var extension = Path.GetExtension(path).TrimStart('.');
        return isAudio ? extension.Equals(request.AudioFormat.ToString(), StringComparison.OrdinalIgnoreCase)
            : request.VideoFormat == VideoFormat.Webm || extension.Equals(request.VideoFormat.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private void NoteUnconverted(Item item) =>
        note = $"The last step of “{item.Title}” failed, so it was saved as it was downloaded.";

    private void Finish(string path, string name, PlaylistItem? place, IEnumerable<string>? replaces = null)
    {
        var delivery = deliveries.Add(path, request.OutputFolder, name, record, place, replaces);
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
            kept.Add(new KeptFile(deliveries.PathOf(delivery), ex.Message, Path.GetFileName(delivery.Name)));
            AddError(ex.Message);
            if (++failedInARow >= MaxFailedDeliveries || Deliveries.StuckBytes > MaxStuckBytes)
                giveUp.Cancel();
        }
    }

    /// <summary>
    /// After yt-dlp ends, or is stopped: waits for the file being delivered, and delivers everything
    /// that was finished. When unsure of what a file is, it is saved as it is.
    /// </summary>
    public void Close(bool stopped = false)
    {
        lock (delivering)
        {
            if (closed)
                return;
            Read();
            if (!NeedsWholeShow)
            {
                foreach (var item in waiting)
                    Finish(item);
                if (!stopped)
                    FinishUnconverted();
            }
            if (waitingForCover is { } delivery)
            {
                waitingForCover = null;
                Deliver(delivery);
            }
            closed = true;
        }
    }

    /// <summary>
    /// Downloads whose last step failed, such as converting them or adding the thumbnail: yt-dlp leaves
    /// the file as it came.
    /// </summary>
    private void FinishUnconverted()
    {
        foreach (var (name, item) in unfinished)
        {
            var files = Directory.GetFiles(staging, name + ".*")
                .Where(f => Path.GetFileNameWithoutExtension(f) == name && MediaExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                // If the conversion stopped halfway, the original is the good one.
                .OrderBy(f => isAudio && Path.GetExtension(f).Equals("." + request.AudioFormat, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (files.Count == 0)
                continue;
            NoteUnconverted(item);
            Finish(files[0], NameOf(request, item), null);
        }
    }

    public void Clean()
    {
        // Whatever happened, what was finished is saved first.
        try
        {
            Close(stopped: true);
        }
        catch (Exception ex)
        {
            // Nothing is deleted without knowing what it is.
            ErrorLog.Write(ex);
            return;
        }
        deliveries.Clean();
    }

    public bool HasResult => saved > 0 || kept.Count > 0;

    /// <summary>What to tell the user. Throws the first error if nothing was saved.</summary>
    public DownloadResult Result(int exitCode, bool canceled = false)
    {
        var skipped = plan?.Skipped ?? 0;
        // The places of what was already there are in yt-dlp's list, but empty. A show alone is one item.
        var count = total + beyondLimit - (plan?.Removed ?? 0) + (endedInShow ? 1 : 0);
        if (links + beyondLimit > 0)
            note = YtDlpService.LeftOut(request.Url, links + beyondLimit, nothingSaved: saved == 0);

        if (!HasResult && skipped == 0)
            throw new InvalidOperationException(errors.Count > 0 ? errors[0] : note ?? (exitCode == 0
                ? "There was nothing to download at this link." : $"yt-dlp exited with code {exitCode}."));

        return new DownloadResult(lastPath ?? kept.LastOrDefault()?.Path ?? plan?.SavedFile ?? "", saved,
            Math.Max(count, saved + kept.Count), errors, skipped, note, kept, canceled);
    }
}
