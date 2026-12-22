using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Mura_Converter;

/// <summary>
/// Thin wrapper around the bundled yt-dlp.exe (+ ffmpeg/ffprobe for merging, cutting and audio encoding).
/// </summary>
internal static class YtDlpService
{
    // What each line for Mura on yt-dlp's output is about, after the tag of the session.
    internal const char ProgressLine = 'P', StartLine = 'S', ConvertLine = 'C', EndLine = 'E';

    /// <summary>
    /// The text of the option to download everything behind a link. Only a link that says so is called
    /// a playlist: it can also be a channel, a post or a page with several videos.
    /// </summary>
    public static string AllOption(string url, int? count) => HasPlaylist(url)
        ? "Download the whole playlist" + (count.HasValue ? $" ({count} items)" : "")
        : "Download all its videos" + (count.HasValue ? $" ({count})" : "");

    /// <summary>Why nothing, or not everything, was downloaded, and how to get the rest.</summary>
    internal static string LeftOut(string url, int count, bool nothingSaved)
    {
        var how = $"Paste the link in Mura and tick “{AllOption(url, null)}”.";
        if (!nothingSaved)
            return $"{count} more {(count == 1 ? "video" : "videos")} from this link {(count == 1 ? "was" : "were")} left out. {how}";
        return (HasPlaylist(url) ? "This link is a playlist. " : "This link has several videos. ") + how;
    }

    private static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    private static readonly string YtDlpPath = Path.Combine(ToolsDir, "yt-dlp.exe");
    private static readonly string FfmpegPath = Path.Combine(ToolsDir, "ffmpeg.exe");
    private static readonly string FfprobePath = Path.Combine(ToolsDir, "ffprobe.exe");
    // Partial downloads live here until they are finished and moved to the output folder.
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "MuraConverter");
    // Where each running yt-dlp unpacks itself. The one of a preview may be there while the queue cleans.
    private static readonly HashSet<string> InUse = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes what canceled or failed downloads left behind. Only call it while nothing is downloading.
    /// </summary>
    public static void CleanTemp()
    {
        try
        {
            if (!Directory.Exists(TempDir))
                return;
            foreach (var file in Directory.GetFiles(TempDir))
                TryDelete(() => File.Delete(file));
            // Finished downloads that could not be moved are not leftovers.
            foreach (var folder in Directory.GetDirectories(TempDir).Where(f => !Deliveries.HasPending(f) && !IsInUse(f)))
                TryDelete(() => Directory.Delete(folder, recursive: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Try again next time.
        }

        static bool IsInUse(string folder)
        {
            lock (InUse)
                return InUse.Contains(folder);
        }

        static void TryDelete(Action delete)
        {
            try
            {
                delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use (e.g. a yt-dlp that has not exited yet); try again next time.
            }
        }
    }

    /// <summary>Finishes the downloads that an earlier session could not move to their folder.</summary>
    public static List<Recovered> RecoverDeliveries(CancellationToken closing) => Deliveries.Recover(TempDir, closing);

    // Sites whose links get auto-pasted from the clipboard. Any other URL can still be pasted by hand.
    private static readonly string[] KnownHosts =
    {
        "youtube.com", "youtu.be", "tiktok.com", "instagram.com", "x.com", "twitter.com", "twitch.tv",
        "soundcloud.com", "vimeo.com", "facebook.com", "fb.watch", "reddit.com", "dailymotion.com",
        "bilibili.com", "kick.com", "bandcamp.com",
    };

    public static bool LooksLikeUrl(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static bool IsKnownSiteUrl(string? text)
    {
        if (!LooksLikeUrl(text))
            return false;
        var host = new Uri(text!.Trim()).Host.ToLowerInvariant();
        return KnownHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal));
    }

    public static bool IsYouTube(string? url)
    {
        if (!LooksLikeUrl(url))
            return false;
        var host = new Uri(url!.Trim()).Host.ToLowerInvariant();
        return host is "youtu.be" or "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal);
    }

    /// <summary>
    /// yt-dlp needs a JavaScript runtime (Deno) to see every YouTube format; without it some
    /// qualities are missing. It finds Deno on the PATH, so that is what this checks too.
    /// </summary>
    public static bool HasDeno()
    {
        return CurrentPath().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(dir =>
            {
                try { return File.Exists(Path.Combine(dir, "deno.exe")); }
                catch { return false; }
            });
    }

    /// <summary>
    /// The PATH as Windows has it now (machine + user), plus Mura's own. A program installed while
    /// Mura is open (e.g. Deno) is then found without restarting Mura.
    /// </summary>
    private static string CurrentPath()
    {
        var parts = new[]
            {
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH"),
            }
            .Where(p => !string.IsNullOrEmpty(p))
            .SelectMany(p => Environment.ExpandEnvironmentVariables(p!).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(';', parts);
    }

    /// <summary>
    /// Subtitle languages to fetch: the Windows display language, then English. Exact codes only:
    /// a pattern like "es.*" would also pull YouTube's machine translations ("es-en", "es-de"…),
    /// one request each, and YouTube soon answers those with "429 Too Many Requests".
    /// Manual subtitles win over auto-generated ones of the same language.
    /// </summary>
    public static string SubtitleLanguages(CultureInfo culture)
    {
        var languages = new List<string>();
        var language = culture.TwoLetterISOLanguageName;
        if (language is not ("en" or "iv" or ""))
        {
            languages.Add(language);
            if (culture.Name.Contains('-'))
                languages.Add(culture.Name);
            if (language == "es")
                languages.Add("es-419");
        }
        languages.AddRange(new[] { "en", "en-US", "en-GB" });
        return string.Join(',', languages.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public static bool HasPlaylist(string url) =>
        url.Contains("list=", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/playlist", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("/sets/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Fetches title/thumbnail/duration for the preview. For links that carry a playlist, also its size.
    /// </summary>
    public static async Task<MediaInfo> GetInfoAsync(string url, CancellationToken cancellationToken)
    {
        // Only the first entry of a list: enough for title and size without paging through all of it.
        string[] firstEntry = { "--flat-playlist", "--playlist-end", "1" };
        var single = DumpJsonAsync(new[] { "--no-playlist" }.Concat(firstEntry), url, cancellationToken);
        var list = HasPlaylist(url)
            ? DumpJsonAsync(new[] { "--yes-playlist" }.Concat(firstEntry), url, cancellationToken)
            : Task.FromResult<JsonElement?>(null);

        // The video of a playlist link may be gone while the playlist is still there.
        JsonElement? video = null;
        try { video = await single; } catch (InvalidOperationException) when (HasPlaylist(url)) { }
        // A post brings its videos inside, but may also link to others: that takes seeing all of it.
        if (video is { } post && GetString(post, "_type") == "playlist" && !IsList(post) && GetInt(post, "playlist_count") != 1)
            video = await DumpJsonAsync(new[] { "--no-playlist", "--flat-playlist", "--playlist-end", DownloadSession.MaxPostItems.ToString(CultureInfo.InvariantCulture) },
                url, cancellationToken);
        return ReadInfo(video, await list);
    }

    /// <summary>
    /// Joins what yt-dlp says about a link without its playlist (<paramref name="video"/>) and with it.
    /// </summary>
    internal static MediaInfo ReadInfo(JsonElement? video, JsonElement? playlist)
    {
        // Playlists, channels and user pages are lists in both modes, whatever their address looks like.
        if (video is { } v && IsList(v))
        {
            playlist = v;
            video = null;
        }

        if (video == null && playlist == null)
            throw new InvalidOperationException("Could not read the link.");

        // A post that also links to other videos can be downloaded with or without them.
        if (video is { } mixed && GetString(mixed, "_type") == "playlist" && playlist == null &&
            Entries(mixed).Any(e => GetString(e, "_type") is "url" or "url_transparent"))
            playlist = mixed;

        string? playlistTitle = null;
        int? playlistCount = null;
        var isPlaylist = false;
        if (playlist is { } p && GetString(p, "_type") == "playlist")
        {
            isPlaylist = true;
            playlistTitle = GetString(playlist.Value, "title");
            // The entries of a channel are its tabs (videos, shorts…): their number says nothing.
            if (FirstEntry(playlist.Value) is not { } entry || GetString(entry, "ie_key") != "YoutubeTab")
                playlistCount = GetInt(playlist.Value, "playlist_count");
        }

        var main = video ?? playlist!.Value;
        return new MediaInfo(
            Title: GetString(main, "title") ?? playlistTitle ?? "Untitled",
            Uploader: GetString(main, "uploader") ?? GetString(main, "channel"),
            Duration: ToTimeSpan(GetDouble(main, "duration")),
            ThumbnailUrl: GetString(main, "thumbnail") ?? FirstThumbnail(main),
            IsPlaylist: isPlaylist && (video == null || playlistCount is null or > 1),
            PlaylistCount: playlistCount,
            PlaylistTitle: playlistTitle,
            Stream: video is { } s ? PickPreviewStream(s) : null,
            CoverStream: video is { } c ? PickPreviewStream(c, maxHeight: 1080) : null,
            OnlyPlaylist: isPlaylist && video == null);
    }

    /// <summary>
    /// True for playlists, channels and user pages, whose entries are links to other videos. False for
    /// a video, for a post with several videos, which come complete inside it, and for a show that comes
    /// in parts ("multi_video"), which yt-dlp joins into one file.
    /// </summary>
    private static bool IsList(JsonElement info)
    {
        if (GetString(info, "_type") != "playlist")
            return false;
        return FirstEntry(info) is not { } first ||
               GetString(first, "_type") is "url" or "url_transparent" ||
               GetInt(info, "playlist_count") > DownloadSession.MaxPostItems;
    }

    private static JsonElement? FirstEntry(JsonElement info) =>
        Entries(info).Select(e => (JsonElement?)e).FirstOrDefault();

    private static IEnumerable<JsonElement> Entries(JsonElement info) =>
        info.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array
            ? entries.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : Enumerable.Empty<JsonElement>();

    /// <summary>
    /// Runs one queued download. yt-dlp works in a private folder, and each finished file is moved
    /// from there to the output folder under a free name. Canceling stops yt-dlp, but a file that is
    /// already finished is still delivered; <paramref name="closing"/> also stops that, and leaves it
    /// for the next session.
    /// </summary>
    public static async Task<DownloadResult> DownloadAsync(
        DownloadRequest request,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken,
        CancellationToken closing = default)
    {
        EnsureTools();
        // Off the UI thread: when Mura closes, the end of this must not need it.
        return await Task.Run(async () =>
        {
            if (Deliveries.StuckBytes > DownloadSession.MaxStuckBytes)
                throw new InvalidOperationException(
                    $"Downloads that could not be saved take up {FormatBytes(Deliveries.StuckBytes)}. Save them in another folder or discard them, and retry.");
            Directory.CreateDirectory(request.OutputFolder);
            var (result, wholeShow) = await RunPassAsync(request, wholeShow: false, progress, cancellationToken, closing);
            if (wholeShow)
                (result, _) = await RunPassAsync(request, wholeShow: true, progress, cancellationToken, closing);
            return result!;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<(DownloadResult? Result, bool NeedsWholeShow)> RunPassAsync(
        DownloadRequest request, bool wholeShow, IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken, CancellationToken closing)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlaylistPlan? plan = null;
        if (request.WholePlaylist)
        {
            progress?.Report(new DownloadProgress("Reading the list", null, null, null));
            plan = await ReadPlanAsync(request, cancellationToken);
        }

        var staging = Path.Combine(TempDir, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(staging);
        var session = new DownloadSession(staging, request, progress, closing, plan) { WholeShow = wholeShow };
        try
        {
            if (plan is { IsDone: true })
                return (session.Result(0), false);

            session.WriteTarget();
            string? list = null;
            if (plan?.List is { } entries)
            {
                list = Path.Combine(staging, "list.json");
                await File.WriteAllTextAsync(list, entries.ToJsonString(), cancellationToken);
            }

            var exitCode = 0;
            var stopped = false;
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.GivenUp))
            {
                try
                {
                    exitCode = await RunAsync(BuildDownloadArgs(request, staging, session.Tag, wholeShow, list), session.OnLine, session.OnError, stop.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Nothing can be saved any more: the result says so.
                    stopped = true;
                }
                catch (OperationCanceledException)
                {
                    // What was finished is saved, and it says so.
                    session.Close(stopped: true);
                    if (closing.IsCancellationRequested || !session.HasResult)
                        throw;
                    return (session.Result(exitCode, canceled: true), false);
                }
            }

            if (!stopped)
                session.ReadToEnd();
            if (session.NeedsWholeShow)
                return (null, true);

            if (session.CoverTarget is { } audio)
            {
                progress?.Report(new DownloadProgress("Adding the cover", null, null, null));
                try
                {
                    await TrySetCoverAsync(audio, staging, request.CoverStream!, request.CoverSeconds!.Value, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Canceling the cover keeps the audio, with the thumbnail.
                }
            }
            session.Close(stopped);
            if (closing.IsCancellationRequested && !session.HasResult)
                throw new OperationCanceledException(closing);
            return (session.Result(exitCode), false);
        }
        finally
        {
            session.Clean();
        }
    }

    /// <summary>Null if the link can't be read this way: yt-dlp then gets the link, and nothing is skipped.</summary>
    private static async Task<PlaylistPlan?> ReadPlanAsync(DownloadRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var saved = PlaylistRecord.Read(PlaylistRecord.PathFor(request), request.OutputFolder);
            return await PlaylistPlan.CreateAsync(request.Url, saved, async url =>
            {
                try
                {
                    return System.Text.Json.Nodes.JsonNode.Parse(await DumpJsonTextAsync(
                        new[] { "--yes-playlist", "--flat-playlist" }, url, cancellationToken)) as System.Text.Json.Nodes.JsonObject;
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException)
                {
                    // The download itself will tell what is wrong.
                    return null;
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write(ex);
            return null;
        }
    }

    internal static JsonElement? ParseObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(RepairText(json));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The types of a list's entries: null for a video. Those that failed are not there.</summary>
    internal static List<string?> ParseTypes(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(RepairText(json ?? ""));
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => GetString(e, "_type")).ToList()
                : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>
    /// Replaces the halves of a broken emoji ("\\ud83d" alone, as in a title cut by its site) with U+FFFD:
    /// JsonElement.GetString throws on them.
    /// </summary>
    internal static string RepairText(string json)
    {
        if (!json.Contains("\\u", StringComparison.Ordinal))
            return json;

        static int Code(string text, int at) =>
            at + 6 <= text.Length && text[at] == '\\' && text[at + 1] == 'u' &&
            int.TryParse(text.AsSpan(at + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) ? code : -1;

        var result = new StringBuilder(json.Length);
        for (var i = 0; i < json.Length;)
        {
            if (json[i] != '\\')
            {
                result.Append(json[i++]);
                continue;
            }
            var length = Code(json, i) switch
            {
                >= 0xD800 and <= 0xDBFF when Code(json, i + 6) is >= 0xDC00 and <= 0xDFFF => 12,
                >= 0xD800 and <= 0xDFFF => 0,
                >= 0 => 6,
                _ => 2,
            };
            if (length == 0)
            {
                result.Append("\\ufffd");
                i += 6;
                continue;
            }
            length = Math.Min(length, json.Length - i);
            result.Append(json, i, length);
            i += length;
        }
        return result.ToString();
    }

    internal static bool IsInside(string path, string folder)
    {
        try
        {
            var root = Path.GetFullPath(folder);
            if (!Path.EndsInDirectorySeparator(root))
                root += Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The yt-dlp command line for one queued download.</summary>
    /// <param name="tag">Starts every line that is for Mura.</param>
    /// <param name="list">A file with the entries to download, instead of the link.</param>
    internal static List<string> BuildDownloadArgs(DownloadRequest request, string staging, string tag, bool wholeShow = false, string? list = null)
    {
        var trimmed = request.TrimStart.HasValue || request.TrimEnd.HasValue;
        var args = new List<string>
        {
            request.WholePlaylist ? "--yes-playlist" : "--no-playlist",
            "--ignore-errors",
            "--newline",
            "--no-simulate",
            "--progress",
            "--encoding", "utf-8",
            "--ffmpeg-location", ToolsDir,
            "--concurrent-fragments", "4",
            "--no-mtime",
            "--paths", staging,
            // One number per file, so two videos with the same title can't meet here. FileNames gives the real name.
            "--output", "%(autonumber)05d.%(ext)s",
            // Mura joins the parts of a show: yt-dlp would delete them at once.
            "--concat-playlist", "never",
            "--progress-template",
            "download:" + tag + ProgressLine + "%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s",
            // As JSON: a line break in a title can't start a line of its own.
            "--print", "before_dl:" + tag + StartLine + "%(.{title,playlist_autonumber,n_entries})j",
            "--print", "post_process:" + tag + ConvertLine,
            "--print", "after_video:" + tag + EndLine,
            // What DownloadSession goes by.
            "--print-to-file", "before_dl:" + DownloadSession.StartMark + "%(.{filename,id,extractor_key,title,original_url,playlist_title,playlist_id,playlist_index})j", DownloadSession.LogName,
            "--print-to-file", "after_move:" + DownloadSession.FileMark + "%(.{filepath,id,extractor_key,title,original_url,playlist_title,playlist_id,playlist_index,playlist_webpage_url})j", DownloadSession.LogName,
            "--print-to-file", "playlist:" + DownloadSession.ListMark + "%(.{_type,id,extractor_key,title,original_url,playlist_count,requested_entries})j\t%(entries.:.{_type,id})j", DownloadSession.LogName,
            "--embed-metadata",
        };

        // Without the playlist option, entries that are links to other videos are left alone: a playlist
        // or channel downloads nothing (and Mura says why), while a post still gives all its videos.
        // The parts of a show may also be links; those are followed in a second pass.
        if (!request.WholePlaylist && !wholeShow)
            args.AddRange(new[] { "--flat-playlist", "--playlist-end", DownloadSession.MaxPostItems.ToString(CultureInfo.InvariantCulture) });

        if (request.Kind == MediaKind.Audio)
        {
            var codec = request.AudioFormat.ToString().ToLowerInvariant();
            args.AddRange(new[] { "--format", "bestaudio/best", "--extract-audio", "--audio-format", codec });
            if (request.AudioFormat != AudioFormat.Wav)
            {
                args.AddRange(new[] { "--audio-quality", request.Quality + "K" });
                args.AddRange(new[] { "--embed-thumbnail", "--convert-thumbnails", "jpg" });
            }
        }
        else
        {
            // Highest resolution up to the cap, never re-encoded. MP4 prefers H.264 + AAC so it plays
            // everywhere; MKV takes the best streams as they are; WebM prefers VP9/AV1 + Opus and falls
            // back to MKV when the site has no WebM streams (H.264 can't go in a WebM container).
            var res = request.Quality > 0 ? $"res:{request.Quality}," : "";
            var (sort, container) = request.VideoFormat switch
            {
                VideoFormat.Mkv => (res + "vcodec,acodec", "mkv"),
                VideoFormat.Webm => (res + "vext:webm,aext:webm", "webm/mkv"),
                _ => (res + "vcodec:h264,acodec:aac", "mp4"),
            };
            args.AddRange(new[]
            {
                "--format", "bv*+ba/b",
                "--format-sort", sort,
                "--merge-output-format", container,
            });
            if (request.VideoFormat != VideoFormat.Webm)
                args.AddRange(new[] { "--remux-video", container });
        }

        // Subtitles go inside the video file. yt-dlp doesn't cut them, so a trimmed clip goes without.
        if (request.Subtitles && request.Kind == MediaKind.Video && !trimmed)
        {
            args.AddRange(new[]
            {
                // The site's own subtitles and, for languages without them, the automatic ones.
                // The .vtt files stay in the private folder, and are deleted with it.
                "--write-subs",
                "--write-auto-subs",
                "--sub-langs", SubtitleLanguages(CultureInfo.CurrentUICulture),
                "--embed-subs",
            });
        }

        if (trimmed)
        {
            // yt-dlp only fetches the requested section, so a 2-minute cut of a 3-hour stream is quick.
            var start = request.TrimStart ?? TimeSpan.Zero;
            var end = request.TrimEnd.HasValue ? request.TrimEnd.Value.TotalSeconds.ToString(CultureInfo.InvariantCulture) : "inf";
            args.AddRange(new[] { "--download-sections", $"*{start.TotalSeconds.ToString(CultureInfo.InvariantCulture)}-{end}" });
            if (request.Kind == MediaKind.Video)
                args.Add("--force-keyframes-at-cuts");
        }

        if (list != null)
        {
            args.AddRange(new[] { "--no-clean-info-json", "--load-info-json", list });
            return args;
        }

        args.Add("--");
        args.Add(request.Url.Trim());

        return args;
    }

    /// <summary>
    /// Finds a small video stream (360p or less) for the trim preview. Nothing is downloaded:
    /// ffmpeg later reads just the bytes around each requested frame. Null for audio-only links.
    /// </summary>
    public static async Task<PreviewStream?> GetPreviewStreamAsync(string url, CancellationToken cancellationToken)
    {
        EnsureTools();
        var lines = new List<string>();
        var args = new List<string>
        {
            "--no-playlist", "--no-warnings", "--encoding", "utf-8",
            "--format", "bv*[height<=360]/b[height<=360]/wv*/w",
            "--print", "%(vcodec)s",
            "--print", "%(url)s",
            "--print", "%(http_headers)j",
            "--", url.Trim(),
        };

        var exit = await RunAsync(args, lines.Add, _ => { }, cancellationToken);
        if (exit != 0 || lines.Count < 3 || lines[0] == "none" || !LooksLikeUrl(lines[1]))
            return null;

        var headers = new Dictionary<string, string>();
        try
        {
            using var doc = JsonDocument.Parse(RepairText(lines[2]));
            foreach (var header in doc.RootElement.EnumerateObject())
                if (header.Value.ValueKind == JsonValueKind.String)
                    headers[header.Name] = header.Value.GetString()!;
        }
        catch (JsonException)
        {
            // No headers: most sites work without them.
        }

        return new PreviewStream(lines[1], headers);
    }

    /// <summary>
    /// Picks a stream to read frames from in the info Mura already has, so frames need no extra
    /// yt-dlp run: a direct file is preferred (ffmpeg seeks in it by byte range), the largest
    /// one up to maxHeight (360p for previews, sharper for covers), or else the smallest available.
    /// </summary>
    internal static PreviewStream? PickPreviewStream(JsonElement info, int maxHeight = 360)
    {
        if (!info.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array)
            return null;

        var best = formats.EnumerateArray()
            .Select(f => (Format: f, Url: GetString(f, "url"), Height: GetInt(f, "height") ?? 0,
                          Vcodec: GetString(f, "vcodec"), Protocol: GetString(f, "protocol") ?? ""))
            .Where(f => f.Url != null && f.Height > 0 && f.Vcodec != "none" &&
                        (f.Protocol.StartsWith("http", StringComparison.Ordinal) || f.Protocol.StartsWith("m3u8", StringComparison.Ordinal)))
            .OrderBy(f => f.Protocol.StartsWith("http", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(f => f.Height <= maxHeight ? 0 : 1)
            .ThenBy(f => f.Height <= maxHeight ? -f.Height : f.Height)
            .Select(f => ((JsonElement, string, int)?)(f.Format, f.Url!, f.Height))
            .FirstOrDefault();
        if (best == null)
            return null;
        var (format, url, _) = best.Value;

        var headers = new Dictionary<string, string>();
        if (format.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
            foreach (var header in h.EnumerateObject())
                if (header.Value.ValueKind == JsonValueKind.String)
                    headers[header.Name] = header.Value.GetString()!;
        return new PreviewStream(url, headers);
    }

    /// <summary>
    /// The ffmpeg command line that writes one JPEG frame to stdout, at most <paramref name="height"/>
    /// pixels high (quality: 2 = best, 31 = worst).
    /// </summary>
    internal static List<string> BuildFrameArgs(PreviewStream stream, double seconds, int height = 180, int quality = 4)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        if (stream.Headers.Count > 0)
            args.AddRange(new[] { "-headers", string.Concat(stream.Headers.Select(h => $"{h.Key}: {h.Value}\r\n")) });
        args.AddRange(new[]
        {
            // -ss before -i: ffmpeg jumps there by byte range instead of reading the whole stream.
            "-ss", Math.Max(seconds, 0).ToString("0.###", CultureInfo.InvariantCulture),
            "-i", stream.Url,
            "-frames:v", "1",
            "-vf", $"scale=-2:'min({height},ih)'",
            "-q:v", quality.ToString(CultureInfo.InvariantCulture),
            "-c:v", "mjpeg",
            "-f", "image2pipe",
            "pipe:1",
        });
        return args;
    }

    /// <summary>Grabs one frame as JPEG bytes, or null if the stream gives none.</summary>
    public static async Task<byte[]?> GrabFrameAsync(
        PreviewStream stream, double seconds, CancellationToken cancellationToken, int height = 180, int quality = 4)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in BuildFrameArgs(stream, seconds, height, quality))
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var image = new MemoryStream();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await process.StandardOutput.BaseStream.CopyToAsync(image, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        return image.Length > 0 ? image.ToArray() : null;
    }

    /// <summary>
    /// Replaces the cover yt-dlp embedded (the video thumbnail) with the chosen frame, up to 720p.
    /// If anything fails the file simply keeps the thumbnail.
    /// </summary>
    private static async Task TrySetCoverAsync(
        string audioPath, string staging, PreviewStream stream, double seconds, CancellationToken cancellationToken)
    {
        var cover = Path.Combine(staging, "cover.jpg");
        var output = Path.Combine(staging, "cover" + Path.GetExtension(audioPath));
        try
        {
            var image = await GrabFrameAsync(stream, seconds, cancellationToken, height: 720, quality: 2);
            if (image == null)
                return;
            await File.WriteAllBytesAsync(cover, image, cancellationToken);
            if (await RunFfmpegAsync(BuildCoverArgs(audioPath, cover, output), cancellationToken) == 0 && File.Exists(output))
                File.Move(output, audioPath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Keeps the thumbnail as its cover.
        }
    }

    /// <summary>The ffmpeg command line that copies the audio as-is with a new cover picture.</summary>
    internal static List<string> BuildCoverArgs(string audioPath, string coverPath, string outputPath)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-i", audioPath,
            "-i", coverPath,
            // Only the audio of the original: its old cover is dropped. Tags are kept.
            "-map", "0:a", "-map", "1:v",
            "-c", "copy",
            "-map_metadata", "0",
        };
        if (audioPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            args.AddRange(new[] { "-id3v2_version", "3", "-metadata:s:v", "title=Album cover", "-metadata:s:v", "comment=Cover (front)" });
        args.AddRange(new[] { "-disposition:v:0", "attached_pic", outputPath });
        return args;
    }

    /// <summary>
    /// Joins the parts of a show without converting them. False if they are too different, or if the
    /// result is shorter than they are. The parts are not touched.
    /// </summary>
    public static async Task<bool> JoinAsync(IReadOnlyList<string> parts, string output, CancellationToken cancellationToken)
    {
        var first = await ProbeAsync(parts[0], cancellationToken);
        var (seconds, shortest) = (first.Seconds, first.Seconds);
        foreach (var part in parts.Skip(1))
        {
            var next = await ProbeAsync(part, cancellationToken);
            if (next.Streams != first.Streams)
                return false;
            seconds += next.Seconds;
            shortest = Math.Min(shortest, next.Seconds);
        }
        if (shortest <= 0)
            return false;

        var list = output + ".txt";
        await File.WriteAllLinesAsync(list, parts.Select(p => $"file '{p.Replace("'", @"'\''")}'"), cancellationToken);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", list,
            "-map", "0", "-dn", "-ignore_unknown", "-c", "copy",
        };
        if (Path.GetExtension(output).ToLowerInvariant() is ".mp4" or ".mov" or ".m4a")
            args.AddRange(new[] { "-c:s", "mov_text" });
        args.Add(output);

        return await RunFfmpegAsync(args, cancellationToken) == 0 && File.Exists(output) &&
               // ffmpeg can leave out a part it can't read and still say that all went well.
               (await ProbeAsync(output, cancellationToken)).Seconds > seconds - shortest / 2;
    }

    /// <summary>What has to be the same in all the parts of a show, and the duration (0 if it is not known).</summary>
    private static async Task<(string Streams, double Seconds)> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        await RunToolAsync(FfprobePath, new[]
        {
            "-v", "error", "-show_entries", "stream=codec_name,width,height,sample_rate,channels:format=duration", "-of", "json", path,
        }, lines, cancellationToken);
        if (ParseObject(string.Concat(lines)) is not { } info || !info.TryGetProperty("streams", out var streams))
            return ("", 0);

        // The covers of audio files can have any size.
        var text = string.Join('|', streams.EnumerateArray().Select(s =>
            GetString(s, "codec_name") is "mjpeg" or "png" ? "cover" : s.GetRawText()));
        var duration = info.TryGetProperty("format", out var format) ? GetString(format, "duration") : null;
        return (text, double.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0);
    }

    private static Task<int> RunFfmpegAsync(IEnumerable<string> arguments, CancellationToken cancellationToken) =>
        RunToolAsync(FfmpegPath, arguments, null, cancellationToken);

    private static async Task<int> RunToolAsync(string tool, IEnumerable<string> arguments, List<string>? output, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = tool,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        var text = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }
        output?.Add(await text);
        return process.ExitCode;
    }

    /// <summary>
    /// Turns yt-dlp's error text into a sentence people understand. Unknown errors keep their
    /// own first line, without yt-dlp's "[site] id:" prefix.
    /// </summary>
    public static string FriendlyError(string? raw)
    {
        var text = (raw ?? "").Replace("ERROR:", "").Trim();
        bool Has(params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));

        if (Has("Private video", "This video is private"))
            return "This video is private.";
        if (Has("confirm your age", "age-restricted", "age restricted", "inappropriate for some users"))
            return "This video is age-restricted: it needs a signed-in account.";
        if (Has("not a bot"))
            return "YouTube wants to check you are not a bot. Try again in a while.";
        if (Has("members-only", "members only", "Join this channel"))
            return "This video is only for channel members.";
        if (Has("Premieres in", "live event will begin", "This live event", "is upcoming"))
            return "This premiere or live stream has not started yet.";
        if (Has("Video unavailable", "This video is unavailable", "has been removed", "no longer available", "copyright claim"))
            return "This video is unavailable or was removed.";
        if (Has("Unsupported URL"))
            return "This site or link is not supported.";
        if (Has("login required", "log in", "sign in", "--cookies"))
            return "This content needs a signed-in account.";
        if (Has("HTTP Error 429", "Too Many Requests", "rate-limit"))
            return "The site is limiting downloads right now. Try again in a while.";
        if (Has("HTTP Error 404"))
            return "Nothing was found at this link (error 404).";
        if (Has("HTTP Error 403"))
            return "The site refused the download (error 403). Try again in a while.";
        if (Has("Requested format is not available"))
            return "That format or quality is not available for this video.";
        if (Has("getaddrinfo", "Failed to resolve", "Name or service not known", "timed out", "Connection refused",
                "Network is unreachable", "No route to host", "Remote end closed connection", "Connection reset"))
            return "Could not connect. Check your internet connection.";
        if (Has("No space left on device", "not enough space on the disk"))
            return "The disk is full.";
        if (Has("Permission denied", "Access is denied", "Access to the path"))
            return "Mura could not write to the download folder.";

        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        line = System.Text.RegularExpressions.Regex.Replace(line, @"^\[[^\]]+\]\s*[^:\s]+:\s*", "");
        return line.Length > 0 ? line : "The download failed.";
    }

    /// <summary>
    /// Keeps yt-dlp current: YouTube changes often and an outdated yt-dlp is the #1 cause of failures.
    /// </summary>
    public static async Task<bool> TryUpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            EnsureTools();
            var exit = await RunAsync(new[] { "--update" }, _ => { }, _ => { }, cancellationToken);
            return exit == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Parses "90", "1:30" or "1:02:03" into a TimeSpan.</summary>
    public static bool TryParseTime(string? text, out TimeSpan? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        double seconds = 0;
        foreach (var part in text.Trim().Replace(',', '.').Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0)
                return false;
            seconds = seconds * 60 + n;
        }

        // Also false for NaN and infinity ("1e999" is one).
        if (!(seconds <= MaxSeconds))
            return false;

        value = TimeSpan.FromSeconds(seconds);
        return true;
    }

    // Over a year: more than any media lasts, and well within what a TimeSpan can hold.
    private const double MaxSeconds = 10_000 * 3600d;

    private static TimeSpan? ToTimeSpan(double? seconds) =>
        seconds is > 0 and <= MaxSeconds ? TimeSpan.FromSeconds(seconds.Value) : null;

    public static string FormatDuration(TimeSpan t) => t.TotalHours >= 1
        ? ((long)t.TotalHours).ToString(CultureInfo.InvariantCulture) + t.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
        : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static async Task<JsonElement?> DumpJsonAsync(IEnumerable<string> extra, string url, CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(await DumpJsonTextAsync(extra, url, cancellationToken));
        return doc.RootElement.Clone();
    }

    private static async Task<string> DumpJsonTextAsync(IEnumerable<string> extra, string url, CancellationToken cancellationToken)
    {
        EnsureTools();
        var json = new StringBuilder();
        var errors = new StringBuilder();
        var args = new List<string> { "--dump-single-json", "--no-warnings", "--encoding", "utf-8" };
        args.AddRange(extra);
        args.Add("--");
        args.Add(url.Trim());

        var exit = await RunAsync(args, l => json.AppendLine(l), l => errors.AppendLine(l), cancellationToken);
        if (exit != 0 || json.Length == 0)
            throw new InvalidOperationException(errors.ToString().Replace("ERROR:", "").Trim());

        return RepairText(json.ToString());
    }

    internal static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    internal static int? GetInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string? FirstThumbnail(JsonElement e)
    {
        if (!e.TryGetProperty("thumbnails", out var thumbs) || thumbs.ValueKind != JsonValueKind.Array)
            return null;
        return thumbs.EnumerateArray().Select(t => GetString(t, "url")).LastOrDefault(u => u != null);
    }

    internal static (double? percent, string? detail) ParseProgress(string payload)
    {
        var parts = payload.Split('|');
        if (parts.Length < 5)
            return (null, null);

        var downloaded = ParseDouble(parts[0]);
        var total = ParseDouble(parts[1]) ?? ParseDouble(parts[2]);
        var speed = ParseDouble(parts[3]);
        var eta = ParseDouble(parts[4]);

        double? percent = downloaded.HasValue && total is > 0 ? Math.Min(100, downloaded.Value * 100 / total.Value) : null;

        var detail = new StringBuilder();
        if (total is > 0)
            detail.Append(FormatBytes(downloaded ?? 0)).Append(" / ").Append(FormatBytes(total.Value));
        if (speed is > 0)
            detail.Append("  ·  ").Append(FormatBytes(speed.Value)).Append("/s");
        if (ToTimeSpan(eta) is { } left)
            detail.Append("  ·  ").Append(FormatDuration(left));

        return (percent, detail.ToString());
    }

    private static double? ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    internal static string FormatBytes(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }
        return bytes.ToString(i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[i];
    }

    private static void EnsureTools()
    {
        if (!File.Exists(YtDlpPath))
            throw new FileNotFoundException("yt-dlp.exe was not found. Reinstall Mura Converter.", YtDlpPath);
    }

    internal static void Guard(Action<string> handle, string? line, Action<string>? onFailure)
    {
        if (line == null)
            return;
        try
        {
            handle(line);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            // It counts as an error of the download, so it is not passed over in silence.
            if (onFailure != null)
                Guard(onFailure, "ERROR: " + ex.Message, null);
        }
    }

    private static async Task<int> RunAsync(
        IEnumerable<string> arguments,
        Action<string> onOutput,
        Action<string> onError,
        CancellationToken cancellationToken)
    {
        // yt-dlp unpacks itself on every run, and leaves that behind when it is stopped.
        var temp = Path.Combine(TempDir, "run-" + Guid.NewGuid().ToString("N")[..12]);
        lock (InUse)
            InUse.Add(temp);
        try
        {
            Directory.CreateDirectory(temp);
            return await RunAsync(arguments, temp, onOutput, onError, cancellationToken);
        }
        finally
        {
            await Task.Run(() => Deliveries.DeleteFolder(temp), CancellationToken.None);
            lock (InUse)
                InUse.Remove(temp);
        }
    }

    private static async Task<int> RunAsync(
        IEnumerable<string> arguments,
        string temp,
        Action<string> onOutput,
        Action<string> onError,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = YtDlpPath,
            WorkingDirectory = ToolsDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PATH"] = CurrentPath();
        startInfo.Environment["TEMP"] = startInfo.Environment["TMP"] = temp;

        // The user's own yt-dlp settings could change names, folders or formats behind Mura's back.
        startInfo.ArgumentList.Add("--ignore-config");
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        // An exception here would end Mura: there is nobody above to catch it.
        process.OutputDataReceived += (_, e) => Guard(onOutput, e.Data, onError);
        process.ErrorDataReceived += (_, e) => Guard(onError, e.Data, null);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        void Kill()
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }

        // At once, and not after the await: when Mura is closing there may be no after.
        using var kill = cancellationToken.Register(Kill);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // Its files can only be deleted once it is gone.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(limit.Token); } catch (OperationCanceledException) { /* cleaned later */ }
            throw;
        }

        // Flush the async readers.
        process.WaitForExit();
        return process.ExitCode;
    }
}
