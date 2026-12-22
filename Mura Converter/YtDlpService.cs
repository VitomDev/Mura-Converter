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
    private const string ProgressTag = "[P]";
    private const string TitleTag = "[T]";
    private const string FileTag = "[F]";
    private const string ListTag = "[L]";

    // A post on a social network can hold several videos, and they all download together (20 is
    // Instagram's limit). Anything longer is a list, and needs "Download the whole playlist".
    private const int MaxPostItems = 20;
    internal const string NeedsPlaylistOption =
        "This link is a playlist or channel. Paste it in Mura and tick “Download the whole playlist”.";

    private static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    private static readonly string YtDlpPath = Path.Combine(ToolsDir, "yt-dlp.exe");
    private static readonly string FfmpegPath = Path.Combine(ToolsDir, "ffmpeg.exe");
    // Partial downloads live here until they are finished and moved to the output folder.
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "MuraConverter");

    /// <summary>
    /// Deletes what canceled or failed downloads left behind. Only call it while nothing is downloading.
    /// </summary>
    public static void CleanTemp()
    {
        try
        {
            if (Directory.Exists(TempDir))
                Directory.Delete(TempDir, recursive: true);
        }
        catch
        {
            // A file still in use (e.g. a yt-dlp that has not exited yet); try again next time.
        }
    }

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

        string? playlistTitle = null;
        int? playlistCount = null;
        var isPlaylist = false;
        if (playlist is { } p && GetString(p, "_type") is "playlist" or "multi_video")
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
    /// a video, and for a post with several videos, which come complete inside it.
    /// </summary>
    private static bool IsList(JsonElement info)
    {
        if (GetString(info, "_type") is not ("playlist" or "multi_video"))
            return false;
        return FirstEntry(info) is not { } first ||
               GetString(first, "_type") is "url" or "url_transparent" ||
               GetInt(info, "playlist_count") > MaxPostItems;
    }

    private static JsonElement? FirstEntry(JsonElement info) =>
        info.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array &&
        entries.GetArrayLength() > 0 && entries[0].ValueKind == JsonValueKind.Object
            ? entries[0]
            : null;

    /// <summary>
    /// Runs one queued download. yt-dlp works in a private folder, and each finished file is moved
    /// from there to the output folder under a free name.
    /// </summary>
    public static async Task<DownloadResult> DownloadAsync(
        DownloadRequest request,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        EnsureTools();
        Directory.CreateDirectory(request.OutputFolder);
        var staging = Path.Combine(TempDir, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(staging);

        var saving = new object();
        var closed = false;
        try
        {
            return await DownloadToAsync(staging, request, progress, save =>
            {
                lock (saving)
                {
                    if (!closed)
                        save();
                }
            }, cancellationToken);
        }
        finally
        {
            // Waits for a file that is being moved right now, and lets no other one start.
            await Task.Run(() =>
            {
                lock (saving)
                    closed = true;
                DeleteFolder(staging);
            }, CancellationToken.None);
        }
    }

    private static async Task<DownloadResult> DownloadToAsync(
        string staging,
        DownloadRequest request,
        IProgress<DownloadProgress>? progress,
        Action<Action> whileOpen,
        CancellationToken cancellationToken)
    {
        // The cover is replaced once yt-dlp ends, so that file is moved after that.
        var cover = request is { Kind: MediaKind.Audio, AudioFormat: AudioFormat.Mp3 or AudioFormat.M4a, WholePlaylist: false,
                                 CoverStream: not null, CoverSeconds: not null };
        var finished = new List<(string Path, string Name)>();
        string? lastPath = null;
        string? title = null;
        string? counter = null;
        var files = 0;
        // Entries of each playlist (a channel has several), to know how many failed.
        var entries = new Dictionary<string, int>();
        var listItems = 0;
        var isList = false;
        var stream = 0;
        var lastPercent = 0d;
        var errors = new List<string>();
        var isAudio = request.Kind == MediaKind.Audio;

        void AddError(string error)
        {
            lock (errors)
                errors.Add(error);
        }

        void Save(string path, string name)
        {
            try
            {
                lastPath = FileNames.MoveToFreeName(path, request.OutputFolder, name);
                files++;
            }
            catch (Exception ex)
            {
                AddError(ex.Message);
            }
        }

        void OnLine(string line)
        {
            if (line.StartsWith(ProgressTag, StringComparison.Ordinal))
            {
                var p = ParseProgress(line[ProgressTag.Length..]);
                // Video downloads fetch video then audio: a drop in percent means the second stream started.
                if (p.percent.HasValue && p.percent < lastPercent - 50)
                    stream++;
                if (p.percent.HasValue)
                    lastPercent = p.percent.Value;
                var stage = !isAudio && stream > 0 ? "Downloading audio" : "Downloading";
                progress?.Report(new DownloadProgress(counter + stage, p.percent, p.detail, title));
            }
            else if (ParseTagged(line, TitleTag) is { } start)
            {
                title = GetString(start, "title");
                var index = GetInt(start, "playlist_index");
                var count = GetInt(start, "n_entries");
                counter = index.HasValue && count.HasValue ? $"{index}/{count} · " : null;
                if (count.HasValue)
                    entries[GetString(start, "playlist_id") ?? ""] = count.Value;
                stream = 0;
                lastPercent = 0;
                progress?.Report(new DownloadProgress(counter + "Downloading", 0, null, title));
            }
            else if (ParseTagged(line, FileTag) is { } file)
            {
                var path = GetString(file, "filepath");
                // Only files yt-dlp has just written in this download's own folder.
                if (path == null || !IsInside(path, staging) || !File.Exists(path))
                    return;
                var name = FileNames.For(request, GetString(file, "title"),
                    GetString(file, "playlist_title") ?? GetString(file, "playlist_id"), GetInt(file, "playlist_index"));
                if (cover)
                    finished.Add((path, name));
                else
                    whileOpen(() => Save(path, name));
            }
            else if (ParseTagged(line, ListTag) is { } list)
            {
                isList = true;
                listItems = Math.Max(listItems, GetInt(list, "playlist_count") ?? 0);
            }
            else if (line.StartsWith("[Merger]") || line.StartsWith("[ExtractAudio]") ||
                     line.StartsWith("[VideoRemuxer]") || line.StartsWith("[EmbedThumbnail]"))
            {
                var stage = isAudio ? $"Converting to {request.AudioFormat.ToString().ToUpperInvariant()}" : "Merging video and audio";
                progress?.Report(new DownloadProgress(counter + stage, null, null, title));
            }
        }

        void OnError(string line)
        {
            if (line.StartsWith("ERROR:", StringComparison.Ordinal))
                AddError(line["ERROR:".Length..].Trim());
        }

        var exitCode = await RunAsync(BuildDownloadArgs(request, staging), OnLine, OnError, cancellationToken);

        if (finished.Count > 0)
        {
            progress?.Report(new DownloadProgress(counter + "Adding the cover", null, null, title));
            await TrySetCoverAsync(finished[^1].Path, staging, request.CoverStream!, request.CoverSeconds!.Value, cancellationToken);
            await Task.Run(() => whileOpen(() => finished.ForEach(f => Save(f.Path, f.Name))), CancellationToken.None);
        }

        // With --ignore-errors a playlist may finish with some failed entries; the result says how many.
        if (lastPath == null)
        {
            var message = errors.Count > 0 ? errors[0]
                : isList && !request.WholePlaylist ? NeedsPlaylistOption
                : $"yt-dlp exited with code {exitCode}.";
            throw new InvalidOperationException(message);
        }

        var total = Math.Max(files, entries.Values.Sum());
        if (!request.WholePlaylist && listItems > MaxPostItems)
        {
            // Only the start of a long list was downloaded.
            total = Math.Max(total, listItems);
            errors.Insert(0, NeedsPlaylistOption);
        }
        return new DownloadResult(lastPath, files, total, errors);
    }

    private static JsonElement? ParseTagged(string line, string tag)
    {
        if (!line.StartsWith(tag, StringComparison.Ordinal))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(RepairText(line[tag.Length..]));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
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
            return Path.GetFullPath(path).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static void DeleteFolder(string folder)
    {
        // A program that was just stopped can hold its files for a moment.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
        // CleanTemp tries again when the queue ends.
    }

    /// <summary>The yt-dlp command line for one queued download.</summary>
    internal static List<string> BuildDownloadArgs(DownloadRequest request, string staging)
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
            "--progress-template",
            "download:" + ProgressTag + "%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s",
            // As JSON: a line break in a title can't start a line of its own.
            "--print", "before_dl:" + TitleTag + "%(.{title,playlist_id,playlist_index,n_entries})j",
            "--print", "after_move:" + FileTag + "%(.{filepath,title,playlist_title,playlist_id,playlist_index})j",
            "--print", "playlist:" + ListTag + "%(.{playlist_count})j",
            "--embed-metadata",
        };

        // Without the playlist option, entries that are links to other videos are left alone: a playlist
        // or channel downloads nothing (and Mura says why), while a post still gives all its videos.
        if (!request.WholePlaylist)
            args.AddRange(new[] { "--flat-playlist", "--playlist-end", MaxPostItems.ToString(CultureInfo.InvariantCulture) });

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

    private static async Task<int> RunFfmpegAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)!;
        _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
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

        using var doc = JsonDocument.Parse(RepairText(json.ToString()));
        return doc.RootElement.Clone();
    }

    private static string? GetString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? GetDouble(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static int? GetInt(JsonElement e, string name) =>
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
