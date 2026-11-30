// Tests for Mura's logic: no network, no yt-dlp, no window. Run with:
//   dotnet run --project tests\MuraTests.csproj
using Mura_Converter;

var tests = new List<(string Name, Action Body)>();
void Test(string name, Action body) => tests.Add((name, body));

static void Check(bool condition, string what)
{
    if (!condition)
        throw new Exception(what);
}

static void Equal<T>(T expected, T actual, string what)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{what}: expected <{expected}>, got <{actual}>");
}

static DownloadRequest Request(
    MediaKind kind = MediaKind.Video,
    AudioFormat audio = AudioFormat.Mp3,
    VideoFormat video = VideoFormat.Mp4,
    int quality = 1080,
    bool playlist = false,
    TimeSpan? start = null,
    TimeSpan? end = null) =>
    new("https://www.youtube.com/watch?v=abc", kind, audio, video, quality, playlist, start, end, @"C:\Downloads\Mura");

static string? After(List<string> args, string option)
{
    var i = args.IndexOf(option);
    return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
}

// ---------- Times ----------

Test("TryParseTime reads seconds, m:ss and h:mm:ss", () =>
{
    Check(YtDlpService.TryParseTime("90", out var a) && a == TimeSpan.FromSeconds(90), "90");
    Check(YtDlpService.TryParseTime("1:30", out var b) && b == TimeSpan.FromSeconds(90), "1:30");
    Check(YtDlpService.TryParseTime("1:02:03", out var c) && c == new TimeSpan(1, 2, 3), "1:02:03");
    Check(YtDlpService.TryParseTime(" 0:05,5 ", out var d) && d == TimeSpan.FromSeconds(5.5), "decimal comma");
});

Test("TryParseTime treats empty as no value and rejects garbage", () =>
{
    Check(YtDlpService.TryParseTime("", out var empty) && empty == null, "empty");
    Check(YtDlpService.TryParseTime(null, out var none) && none == null, "null");
    Check(!YtDlpService.TryParseTime("abc", out _), "letters");
    Check(!YtDlpService.TryParseTime("1:-5", out _), "negative");
});

Test("FormatDuration switches to hours past one hour", () =>
{
    Equal("0:00", YtDlpService.FormatDuration(TimeSpan.Zero), "zero");
    Equal("2:45", YtDlpService.FormatDuration(TimeSpan.FromSeconds(165)), "minutes");
    Equal("1:02:03", YtDlpService.FormatDuration(new TimeSpan(1, 2, 3)), "hours");
});

// ---------- Links ----------

Test("LooksLikeUrl accepts only http and https", () =>
{
    Check(YtDlpService.LooksLikeUrl("https://vimeo.com/1"), "https");
    Check(YtDlpService.LooksLikeUrl(" http://example.com "), "http with spaces");
    Check(!YtDlpService.LooksLikeUrl("ftp://example.com"), "ftp");
    Check(!YtDlpService.LooksLikeUrl("not a link"), "text");
    Check(!YtDlpService.LooksLikeUrl(null), "null");
});

Test("IsKnownSiteUrl matches known hosts and their subdomains only", () =>
{
    Check(YtDlpService.IsKnownSiteUrl("https://www.youtube.com/watch?v=x"), "www.youtube.com");
    Check(YtDlpService.IsKnownSiteUrl("https://youtu.be/x"), "youtu.be");
    Check(YtDlpService.IsKnownSiteUrl("https://M.TikTok.com/@a/video/1"), "case");
    Check(!YtDlpService.IsKnownSiteUrl("https://notyoutube.com/x"), "lookalike host");
    Check(!YtDlpService.IsKnownSiteUrl("https://example.com/youtube.com"), "host in path");
});

Test("HasPlaylist spots YouTube lists and SoundCloud sets", () =>
{
    Check(YtDlpService.HasPlaylist("https://www.youtube.com/watch?v=x&list=PL1"), "list=");
    Check(YtDlpService.HasPlaylist("https://www.youtube.com/playlist?list=PL1"), "/playlist");
    Check(YtDlpService.HasPlaylist("https://soundcloud.com/a/sets/b"), "/sets/");
    Check(!YtDlpService.HasPlaylist("https://www.youtube.com/watch?v=x"), "single video");
});

// ---------- Command line ----------

Test("LaunchArgs reads the Explorer context menu command", () =>
{
    var a = LaunchArgs.Parse(new[] { "--clipboard", "--dir", @"C:\Music""" });
    Check(a.FromClipboard, "clipboard");
    Equal(@"C:\Music", a.Folder, "folder");
    Check(a.IsQuickDownload, "quick download");
});

Test("LaunchArgs: a link alone opens the window, with mp3/mp4 it downloads", () =>
{
    var open = LaunchArgs.Parse(new[] { "https://youtu.be/x" });
    Equal("https://youtu.be/x", open.Url, "url");
    Check(!open.IsQuickDownload, "link alone is not a quick download");

    var mp3 = LaunchArgs.Parse(new[] { "MP3", "https://youtu.be/x" });
    Equal(MediaKind.Audio, mp3.Kind, "mp3 kind");
    Check(mp3.IsQuickDownload, "mp3 + link is a quick download");

    Equal(MediaKind.Video, LaunchArgs.Parse(new[] { "mp4" }).Kind, "mp4 kind");
    Check(!LaunchArgs.Parse(Array.Empty<string>()).IsQuickDownload, "no args");
});

// ---------- yt-dlp arguments ----------

Test("Download args end with the link after --", () =>
{
    var args = YtDlpService.BuildDownloadArgs(Request() with { Url = "  https://youtu.be/-x  " });
    Equal("--", args[^2], "separator");
    Equal("https://youtu.be/-x", args[^1], "trimmed link");
    Equal("--no-playlist", args[0], "single video");
});

Test("MP4 prefers H.264 + AAC under the height cap", () =>
{
    var args = YtDlpService.BuildDownloadArgs(Request(quality: 720));
    Equal("res:720,vcodec:h264,acodec:aac", After(args, "--format-sort"), "sort");
    Equal("mp4", After(args, "--merge-output-format"), "container");
    Equal("mp4", After(args, "--remux-video"), "remux");
});

Test("WebM falls back to MKV and is never remuxed; best quality has no cap", () =>
{
    var args = YtDlpService.BuildDownloadArgs(Request(video: VideoFormat.Webm, quality: 0));
    Equal("vext:webm,aext:webm", After(args, "--format-sort"), "sort");
    Equal("webm/mkv", After(args, "--merge-output-format"), "container");
    Check(!args.Contains("--remux-video"), "no remux");
});

Test("Audio extracts with the chosen bitrate and embeds the cover", () =>
{
    var args = YtDlpService.BuildDownloadArgs(Request(MediaKind.Audio, AudioFormat.Opus, quality: 192));
    Check(args.Contains("--extract-audio"), "extract");
    Equal("opus", After(args, "--audio-format"), "codec");
    Equal("192K", After(args, "--audio-quality"), "bitrate");
    Check(args.Contains("--embed-thumbnail"), "cover");
    Check(!args.Contains("--merge-output-format"), "no video merge");
});

Test("WAV has no bitrate and no cover", () =>
{
    var args = YtDlpService.BuildDownloadArgs(Request(MediaKind.Audio, AudioFormat.Wav));
    Equal("wav", After(args, "--audio-format"), "codec");
    Check(!args.Contains("--audio-quality"), "no bitrate");
    Check(!args.Contains("--embed-thumbnail"), "no cover");
});

Test("Trim downloads only the section and marks the file name", () =>
{
    var video = YtDlpService.BuildDownloadArgs(Request(start: TimeSpan.FromSeconds(80), end: TimeSpan.FromSeconds(165.5)));
    Equal("*80-165.5", After(video, "--download-sections"), "section");
    Check(video.Contains("--force-keyframes-at-cuts"), "exact cuts for video");
    Check(After(video, "--output")!.Contains("(trim)"), "file name");

    var open = YtDlpService.BuildDownloadArgs(Request(MediaKind.Audio, start: TimeSpan.FromSeconds(30)));
    Equal("*30-inf", After(open, "--download-sections"), "open end");
    Check(!open.Contains("--force-keyframes-at-cuts"), "audio needs no keyframes");

    Check(!YtDlpService.BuildDownloadArgs(Request()).Contains("--download-sections"), "no trim");
});

Test("Playlists go into their own numbered folder", () =>
{
    var args = YtDlpService.BuildDownloadArgs(Request(playlist: true));
    Equal("--yes-playlist", args[0], "playlist mode");
    Check(After(args, "--output")!.StartsWith("%(playlist_title,playlist_id).80B/%(playlist_index)03d - "), "folder and index");
});

Test("Subtitles are embedded in the display language and English, but not in trims or audio", () =>
{
    var previous = System.Globalization.CultureInfo.CurrentUICulture;
    System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("es-ES");
    try
    {
        var args = YtDlpService.BuildDownloadArgs(Request() with { Subtitles = true });
        Check(args.Contains("--write-auto-subs") && args.Contains("--embed-subs"), "flags");
        Check(!args.Contains("--write-subs"), "no loose .vtt files");
        Equal("es,es-ES,es-419,en,en-US,en-GB", After(args, "--sub-langs"), "languages");

        Check(!YtDlpService.BuildDownloadArgs(Request(start: TimeSpan.FromSeconds(5)) with { Subtitles = true }).Contains("--embed-subs"), "trim");
        Check(!YtDlpService.BuildDownloadArgs(Request(MediaKind.Audio) with { Subtitles = true }).Contains("--embed-subs"), "audio");
        Check(!YtDlpService.BuildDownloadArgs(Request()).Contains("--embed-subs"), "off by default");
    }
    finally
    {
        System.Globalization.CultureInfo.CurrentUICulture = previous;
    }

    static string Langs(string name) => YtDlpService.SubtitleLanguages(new System.Globalization.CultureInfo(name));
    Equal("en,en-US,en-GB", Langs("en-US"), "English only once");
    Equal("en,en-US,en-GB", Langs(""), "invariant culture");
    Equal("de,de-DE,en,en-US,en-GB", Langs("de-DE"), "German");
    Check(!Langs("fr-FR").Contains('*'), "no patterns that would match translations");
});

Test("IsYouTube knows YouTube hosts only", () =>
{
    Check(YtDlpService.IsYouTube("https://www.youtube.com/watch?v=x"), "www");
    Check(YtDlpService.IsYouTube("https://music.youtube.com/watch?v=x"), "music");
    Check(YtDlpService.IsYouTube("https://youtu.be/x"), "short");
    Check(!YtDlpService.IsYouTube("https://vimeo.com/1"), "vimeo");
    Check(!YtDlpService.IsYouTube("not a link"), "text");
});

// ---------- Trim frames ----------

Test("Frame args seek before the input and send the site's headers", () =>
{
    var stream = new PreviewStream("https://cdn.example/v.mp4", new Dictionary<string, string>
    {
        ["User-Agent"] = "Mozilla/5.0",
        ["Referer"] = "https://example.com/",
    });
    var args = YtDlpService.BuildFrameArgs(stream, 83.5);
    Equal("User-Agent: Mozilla/5.0\r\nReferer: https://example.com/\r\n", After(args, "-headers"), "headers");
    Equal("83.5", After(args, "-ss"), "position");
    Check(args.IndexOf("-ss") < args.IndexOf("-i"), "fast seek");
    Equal("https://cdn.example/v.mp4", After(args, "-i"), "input");
    Equal("1", After(args, "-frames:v"), "one frame");
    Equal("pipe:1", args[^1], "to stdout");

    var plain = YtDlpService.BuildFrameArgs(stream with { Headers = new Dictionary<string, string>() }, -3);
    Check(!plain.Contains("-headers"), "no headers");
    Equal("0", After(plain, "-ss"), "never negative");
});

Test("PickPreviewStream takes a direct file up to 360p with its headers", () =>
{
    using var doc = System.Text.Json.JsonDocument.Parse("""
    {"formats": [
      {"url": "https://x/storyboard", "height": 90, "vcodec": "none", "protocol": "mhtml"},
      {"url": "https://x/audio", "vcodec": "none", "protocol": "https"},
      {"url": "https://x/240.m3u8", "height": 240, "vcodec": "avc1", "protocol": "m3u8_native"},
      {"url": "https://x/144", "height": 144, "vcodec": "avc1", "protocol": "https"},
      {"url": "https://x/360", "height": 360, "vcodec": "vp9", "protocol": "https", "http_headers": {"User-Agent": "UA"}},
      {"url": "https://x/1080", "height": 1080, "vcodec": "avc1", "protocol": "https"}
    ]}
    """);
    var stream = YtDlpService.PickPreviewStream(doc.RootElement);
    Equal("https://x/360", stream?.Url, "best small direct file");
    Equal("UA", stream?.Headers["User-Agent"], "headers");

    using var hls = System.Text.Json.JsonDocument.Parse("""{"formats": [{"url": "https://x/a.m3u8", "height": 720, "protocol": "m3u8_native"}]}""");
    Equal("https://x/a.m3u8", YtDlpService.PickPreviewStream(hls.RootElement)?.Url, "HLS when that is all there is");

    using var audio = System.Text.Json.JsonDocument.Parse("""{"formats": [{"url": "https://x/a", "vcodec": "none", "protocol": "https"}]}""");
    Equal((PreviewStream?)null, YtDlpService.PickPreviewStream(audio.RootElement), "audio only");
});

Test("The cover stream may be sharper than the preview one", () =>
{
    using var doc = System.Text.Json.JsonDocument.Parse("""
    {"formats": [
      {"url": "https://x/360", "height": 360, "protocol": "https"},
      {"url": "https://x/720", "height": 720, "protocol": "https"},
      {"url": "https://x/2160", "height": 2160, "protocol": "https"}
    ]}
    """);
    Equal("https://x/360", YtDlpService.PickPreviewStream(doc.RootElement)?.Url, "preview");
    Equal("https://x/720", YtDlpService.PickPreviewStream(doc.RootElement, maxHeight: 1080)?.Url, "cover");
});

Test("Cover args copy the audio, drop the old picture and mark the new one as cover", () =>
{
    var mp3 = YtDlpService.BuildCoverArgs(@"C:\M\song.mp3", @"C:\T\c.jpg", @"C:\T\o.mp3");
    Equal(@"C:\M\song.mp3", After(mp3, "-i"), "audio first");
    Check(mp3.Contains("0:a") && mp3.Contains("1:v"), "maps");
    Equal("copy", After(mp3, "-c"), "no re-encoding");
    Equal("3", After(mp3, "-id3v2_version"), "ID3v2.3 for MP3");
    Equal("attached_pic", After(mp3, "-disposition:v:0"), "cover");
    Equal(@"C:\T\o.mp3", mp3[^1], "output");

    var m4a = YtDlpService.BuildCoverArgs(@"C:\M\song.m4a", @"C:\T\c.jpg", @"C:\T\o.m4a");
    Check(!m4a.Contains("-id3v2_version"), "no ID3 in M4A");
});

Test("Frames for covers are bigger and sharper than preview frames", () =>
{
    var stream = new PreviewStream("https://x/v", new Dictionary<string, string>());
    Equal("scale=-2:'min(180,ih)'", After(YtDlpService.BuildFrameArgs(stream, 1), "-vf"), "preview");
    var cover = YtDlpService.BuildFrameArgs(stream, 1, height: 720, quality: 2);
    Equal("scale=-2:'min(720,ih)'", After(cover, "-vf"), "cover size");
    Equal("2", After(cover, "-q:v"), "cover quality");
});

// ---------- Errors ----------

Test("FriendlyError explains the usual yt-dlp errors", () =>
{
    Equal("This video is private.", YtDlpService.FriendlyError("ERROR: [youtube] abc: Private video. Sign in if you've been granted access"), "private");
    Equal("This video is age-restricted: it needs a signed-in account.",
        YtDlpService.FriendlyError("[youtube] abc: Sign in to confirm your age. This video may be inappropriate for some users."), "age");
    Equal("YouTube wants to check you are not a bot. Try again in a while.",
        YtDlpService.FriendlyError("[youtube] abc: Sign in to confirm you're not a bot. Use --cookies-from-browser or --cookies"), "bot");
    Equal("This video is unavailable or was removed.", YtDlpService.FriendlyError("[youtube] abc: Video unavailable"), "unavailable");
    Equal("This site or link is not supported.", YtDlpService.FriendlyError("Unsupported URL: https://example.com/"), "unsupported");
    Equal("Nothing was found at this link (error 404).",
        YtDlpService.FriendlyError("[generic] not-a-video: Unable to download webpage: HTTP Error 404: Not Found"), "404");
    Equal("The site is limiting downloads right now. Try again in a while.",
        YtDlpService.FriendlyError("Unable to download video subtitles: HTTP Error 429: Too Many Requests"), "429");
    Equal("Could not connect. Check your internet connection.",
        YtDlpService.FriendlyError("Unable to download webpage: <urlopen error [Errno 11001] getaddrinfo failed>"), "offline");
    Equal("This content needs a signed-in account.",
        YtDlpService.FriendlyError("[Instagram] abc: Requested content is not available, rate-limit reached or login required"), "instagram");
});

Test("FriendlyError keeps unknown errors, without the site prefix", () =>
{
    Equal("Something odd happened", YtDlpService.FriendlyError("ERROR: [vimeo] 12345: Something odd happened\nmore details"), "prefix removed");
    Equal("The download failed.", YtDlpService.FriendlyError(""), "empty");
    Equal("The download failed.", YtDlpService.FriendlyError(null), "null");
});

// ---------- Progress ----------

Test("ParseProgress computes percent and a readable detail", () =>
{
    var (percent, detail) = YtDlpService.ParseProgress("5242880|10485760|NA|1048576|5");
    Equal(50d, percent, "percent");
    Equal("5.0 MB / 10.0 MB  ·  1.0 MB/s  ·  0:05", detail, "detail");
});

Test("ParseProgress uses the estimate when the total is unknown", () =>
{
    var (percent, _) = YtDlpService.ParseProgress("250|NA|1000|NA|NA");
    Equal(25d, percent, "percent from estimate");
    Equal(((double?)null, (string?)null), YtDlpService.ParseProgress("garbage"), "short line");
    Equal((double?)null, YtDlpService.ParseProgress("100|NA|NA|NA|NA").percent, "no total");
});

Test("FormatBytes picks the unit", () =>
{
    Equal("512 B", YtDlpService.FormatBytes(512), "bytes");
    Equal("1.5 KB", YtDlpService.FormatBytes(1536), "kilobytes");
    Equal("2.0 GB", YtDlpService.FormatBytes(2d * 1024 * 1024 * 1024), "gigabytes");
});

// ---------- Queue ----------

Test("Retry puts a failed item back in the queue with a fresh cancellation", () =>
{
    var item = new QueueItem(Request(), "Video");
    item.Cancellation.Cancel();
    item.State = QueueState.Canceled;
    Check(item.CanRetry, "canceled can retry");

    item.Retry();
    Equal(QueueState.Pending, item.State, "state");
    Check(!item.Cancellation.IsCancellationRequested, "new token");
    Check(!item.CanRetry, "pending cannot retry");

    item.State = QueueState.Done;
    Check(!item.CanRetry, "done cannot retry");
});

// ---------- Runner ----------

var failed = 0;
foreach (var (name, body) in tests)
{
    try
    {
        body();
        Console.WriteLine($"  ok    {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  FAIL  {name}: {ex.Message}");
    }
}

Console.WriteLine(failed == 0 ? $"All {tests.Count} tests passed." : $"{failed} of {tests.Count} tests failed.");
return failed == 0 ? 0 : 1;
