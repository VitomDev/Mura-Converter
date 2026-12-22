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

static List<string> Args(DownloadRequest request) => YtDlpService.BuildDownloadArgs(request, @"C:\Temp\job", "mura#1#");

// A folder of its own for the tests that write files, deleted at the end.
var scratch = Path.Combine(Path.GetTempPath(), "MuraTests-" + Guid.NewGuid().ToString("N"));
string NewFile(string folder, string name, string text)
{
    var path = Path.Combine(scratch, folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
    return path;
}

PlaylistRecord.Dir = Path.Combine(scratch, "records");
ErrorLog.LogPath = Path.Combine(scratch, "error.log");

static string Move(string source, string folder, string name) =>
    FileNames.MoveToFreeName(source, folder, name, "mura-test.part", CancellationToken.None);

// A download in its own folders, told what yt-dlp would write down. Its parts are joined as text.
(DownloadSession Session, string Staging, string Output) NewSession(DownloadRequest request, bool wholeShow = false,
    PlaylistPlan? plan = null, Func<IReadOnlyList<string>, string, CancellationToken, Task<bool>>? join = null)
{
    var root = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
    var staging = Directory.CreateDirectory(Path.Combine(root, "job")).FullName;
    var output = Path.Combine(root, "out");
    return (new DownloadSession(staging, request with { OutputFolder = output }, null, CancellationToken.None, plan)
    {
        WholeShow = wholeShow,
        JoinParts = join ?? (async (parts, file, cancel) =>
        {
            await File.WriteAllTextAsync(file, string.Join('+', parts.Select(File.ReadAllText)), cancel);
            return true;
        }),
    }, staging, output);
}

static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);

static void Log(string staging, string mark, object value, string more = "") =>
    File.AppendAllText(Path.Combine(staging, DownloadSession.LogName), mark + Json(value) + more + "\r\n");

static void Started(string staging, string file, string title, int? index, string? list) =>
    Log(staging, DownloadSession.StartMark, new { filename = Path.Combine(staging, file), title, playlist_title = list, playlist_id = list, playlist_index = index });

static void WriteFile(string staging, string file, string title, int? index, string? list, string? url = null, string? listUrl = null)
{
    Started(staging, file, title, index, list);
    var path = Path.Combine(staging, file);
    File.WriteAllText(path, title);
    Log(staging, DownloadSession.FileMark, new { filepath = path, id = title, extractor_key = "Site", title, original_url = url, playlist_title = list, playlist_id = list, playlist_index = index, playlist_webpage_url = listUrl });
}

static void WriteList(string staging, string type, string title, int count, string types = "[]", string? url = null) =>
    Log(staging, DownloadSession.ListMark, new { _type = type, id = title, extractor_key = "Site", title, original_url = url, playlist_count = count }, "\t" + types);

static void Finished(DownloadSession session, string staging, string file, string title, int? index = null, int? count = null, string? list = "Mix", string? url = null)
{
    session.OnLine(session.Tag + "S" + Json(new { title, playlist_autonumber = index, n_entries = count }));
    WriteFile(staging, file, title, index, list, url);
    session.OnLine(session.Tag + "E");
}

static void ListEnd(DownloadSession _, string staging, string type, string title, int count, string types = "[]", string? url = null) =>
    WriteList(staging, type, title, count, types, url);

static PlaylistPlan Plan(string list, SavedItems? saved = null, params (string Url, string List)[] others) =>
    PlaylistPlan.CreateAsync("", saved ?? new SavedItems(), url => Task.FromResult(
        System.Text.Json.Nodes.JsonNode.Parse(url == "" ? list : others.FirstOrDefault(o => o.Url == url).List ?? "null") as System.Text.Json.Nodes.JsonObject)).Result!;

string[] Files(string folder) => Directory.Exists(folder)
    ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal).ToArray()
    : Array.Empty<string>();

static MediaInfo Info(string? video, string? playlist)
{
    static System.Text.Json.JsonElement? Read(string? json) =>
        json == null ? null : System.Text.Json.JsonDocument.Parse(json).RootElement;
    return YtDlpService.ReadInfo(Read(video), Read(playlist));
}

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
    foreach (var text in new[] { "NaN", "Infinity", "1:NaN", "1e999", "1e300", "99999999999999999999", "99999999:00:00" })
        Check(!YtDlpService.TryParseTime(text, out var value) && value == null, text);
});

Test("FormatDuration switches to hours past one hour", () =>
{
    Equal("0:00", YtDlpService.FormatDuration(TimeSpan.Zero), "zero");
    Equal("2:45", YtDlpService.FormatDuration(TimeSpan.FromSeconds(165)), "minutes");
    Equal("1:02:03", YtDlpService.FormatDuration(new TimeSpan(1, 2, 3)), "hours");
    foreach (var time in new[] { new TimeSpan(1, 1, 2, 3), new TimeSpan(5, 0, 0, 0), new TimeSpan(100, 23, 59, 59) })
        Check(YtDlpService.TryParseTime(YtDlpService.FormatDuration(time), out var back) && back == time, $"{time} there and back");
    Equal("25:02:03", YtDlpService.FormatDuration(new TimeSpan(1, 1, 2, 3)), "more than a day");
});

// ---------- Links ----------

Test("Only a link that says so is called a playlist", () =>
{
    Equal("Download the whole playlist (12 items)", YtDlpService.AllOption("https://www.youtube.com/playlist?list=PL1", 12), "playlist");
    Equal("Download all its videos (2)", YtDlpService.AllOption("https://example.com/news", 2), "page");
    Equal("Download all its videos", YtDlpService.AllOption("https://www.youtube.com/@someone", null), "channel");
});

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

Test("LaunchArgs makes --dir a full path", () =>
{
    var current = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
    Equal(Path.Combine(current, "Music"), LaunchArgs.Parse(new[] { "--dir", "Music" }).Folder, "relative");
    Equal(Path.GetFullPath(current[..2]), LaunchArgs.Parse(new[] { "--dir", current[..2] }).Folder, "drive letter: its current folder");
    Equal(@"C:\", LaunchArgs.Parse(new[] { "--clipboard", "--dir", "C:\"" }).Folder, "Explorer on the root of a drive");
    Equal((string?)null, LaunchArgs.Parse(new[] { "--dir", "" }).Folder, "empty");

    var forwarded = LaunchArgs.WithFullFolder(new[] { "mp3", "https://youtu.be/x", "--dir", "Music" });
    Check(forwarded.SequenceEqual(new[] { "mp3", "https://youtu.be/x", "--dir", Path.Combine(current, "Music") }), "forwarded");
    Check(LaunchArgs.WithFullFolder(new[] { "--dir" }).SequenceEqual(new[] { "--dir" }), "nothing after --dir");
});

Test("LaunchArgs knows the uninstaller's --quit", () =>
{
    Check(LaunchArgs.IsQuit(new[] { "--quit" }), "quit");
    Check(!LaunchArgs.IsQuit(new[] { "--quit", "mp3" }) && !LaunchArgs.IsQuit(Array.Empty<string>()), "anything else");
});

// ---------- Settings ----------

Test("Settings are saved whole and read back", () =>
{
    var path = Path.Combine(scratch, "settings", "settings.json");
    var settings = AppSettings.Load(path);
    settings.OutputFolder = @"D:\Music";
    settings.Save();
    Equal(@"D:\Music", AppSettings.Load(path).OutputFolder, "folder");
    Equal(1, Directory.GetFiles(Path.GetDirectoryName(path)!).Length, "no temporary file left");

    NewFile("settings", "settings.json", """{"OutputFolder":"D:\\Old","Kind":1,"AudioBitrate":192}""");
    var old = AppSettings.Load(path);
    Check(old.OutputFolder == @"D:\Old" && old.Kind == MediaKind.Audio && old.AudioBitrate == 192, "settings of earlier versions");
});

Test("Settings that can't be opened are not replaced with defaults", () =>
{
    var path = NewFile("locked", "settings.json", """{"OutputFolder":"D:\\Mine"}""");
    AppSettings settings;
    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        settings = AppSettings.Load(path);
    settings.Save();
    Equal(@"D:\Mine", AppSettings.Load(path).OutputFolder, "still there");
});

Test("Corrupt settings are kept aside and new ones can be saved", () =>
{
    var path = NewFile("corrupt", "settings.json", "{\"OutputFolder\":\"D:");
    var settings = AppSettings.Load(path);
    settings.AudioBitrate = 128;
    settings.Save();
    Equal(128, AppSettings.Load(path).AudioBitrate, "saved");
    Equal("{\"OutputFolder\":\"D:", File.ReadAllText(path + ".bad"), "copy");
});

Test("The error log grows and starts over when too big", () =>
{
    var path = Path.Combine(scratch, "log", "error.log");
    Equal(path, ErrorLog.Write("first", path), "path");
    ErrorLog.Write("second", path);
    Check(File.ReadAllText(path) is var text && text.Contains("first") && text.Contains("second"), "both");
    File.WriteAllText(path, new string('x', 300 * 1024));
    ErrorLog.Write("third", path);
    Check(new FileInfo(path).Length < 1024, "started over");
});

// ---------- yt-dlp arguments ----------

Test("Download args end with the link after --", () =>
{
    var args = Args(Request() with { Url = "  https://youtu.be/-x  " });
    Equal("--", args[^2], "separator");
    Equal("https://youtu.be/-x", args[^1], "trimmed link");
    Equal("--no-playlist", args[0], "single video");
});

Test("MP4 prefers H.264 + AAC under the height cap", () =>
{
    var args = Args(Request(quality: 720));
    Equal("res:720,vcodec:h264,acodec:aac", After(args, "--format-sort"), "sort");
    Equal("mp4", After(args, "--merge-output-format"), "container");
    Equal("mp4", After(args, "--remux-video"), "remux");
});

Test("WebM falls back to MKV and is never remuxed; best quality has no cap", () =>
{
    var args = Args(Request(video: VideoFormat.Webm, quality: 0));
    Equal("vext:webm,aext:webm", After(args, "--format-sort"), "sort");
    Equal("webm/mkv", After(args, "--merge-output-format"), "container");
    Check(!args.Contains("--remux-video"), "no remux");
});

Test("Audio extracts with the chosen bitrate and embeds the cover", () =>
{
    var args = Args(Request(MediaKind.Audio, AudioFormat.Opus, quality: 192));
    Check(args.Contains("--extract-audio"), "extract");
    Equal("opus", After(args, "--audio-format"), "codec");
    Equal("192K", After(args, "--audio-quality"), "bitrate");
    Check(args.Contains("--embed-thumbnail"), "cover");
    Check(!args.Contains("--merge-output-format"), "no video merge");
});

Test("WAV has no bitrate and no cover", () =>
{
    var args = Args(Request(MediaKind.Audio, AudioFormat.Wav));
    Equal("wav", After(args, "--audio-format"), "codec");
    Check(!args.Contains("--audio-quality"), "no bitrate");
    Check(!args.Contains("--embed-thumbnail"), "no cover");
});

Test("Trim downloads only the section and marks the file name", () =>
{
    var video = Args(Request(start: TimeSpan.FromSeconds(80), end: TimeSpan.FromSeconds(165.5)));
    Equal("*80-165.5", After(video, "--download-sections"), "section");
    Check(video.Contains("--force-keyframes-at-cuts"), "exact cuts for video");

    var open = Args(Request(MediaKind.Audio, start: TimeSpan.FromSeconds(30)));
    Equal("*30-inf", After(open, "--download-sections"), "open end");
    Check(!open.Contains("--force-keyframes-at-cuts"), "audio needs no keyframes");

    Check(!Args(Request()).Contains("--download-sections"), "no trim");
});

Test("Playlists go into their own numbered folder", () =>
{
    var args = Args(Request(playlist: true));
    Equal("--yes-playlist", args[0], "playlist mode");
    Check(!args.Contains("--flat-playlist") && !args.Contains("--playlist-end"), "every item");
    Equal(@"Mix\007 - Song", FileNames.For(Request(playlist: true), "Song", "Mix", 7), "folder and index");
});

Test("Without the playlist option, linked entries are not followed", () =>
{
    var args = Args(Request());
    Check(args.Contains("--flat-playlist"), "flat");
    Equal("20", After(args, "--playlist-end"), "a post's videos at most");
});

Test("Downloads stay in their private folder and never force an overwrite", () =>
{
    var args = Args(Request());
    Equal(@"C:\Temp\job", After(args, "--paths"), "private folder");
    Check(!args.Contains("--force-overwrites") && !args.Contains(@"C:\Downloads\Mura"), "output folder untouched");
});

// ---------- File names ----------

Test("Trimmed names carry the range, so two cuts differ", () =>
{
    string Name(TimeSpan? start, TimeSpan? end) => FileNames.For(Request(start: start, end: end), "Song", null, null);
    Equal("Song", Name(null, null), "whole");
    Equal("Song (trim 1m20s-2m45.5s)", Name(TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(165.5)), "minutes");
    Equal("Song (trim 0s-45s)", Name(null, TimeSpan.FromSeconds(45)), "from the start");
    Equal("Song (trim 26h00m05s-end)", Name(new TimeSpan(1, 2, 0, 5), null), "to the end");
});

Test("Names are safe on Windows and can't leave the folder", () =>
{
    Equal("A： ＂B＂ ⧸ C？ ñ", FileNames.Sanitize("A: \"B\" / C? ñ"), "forbidden characters");
    Equal("one two", FileNames.Sanitize("one\ntwo\u0007"), "line break and control character");
    Equal("_..", FileNames.Sanitize(".."), "parent folder");
    Equal("_nul.x", FileNames.Sanitize("nul.x"), "device");
    Equal("_COM1", FileNames.Sanitize("COM1"), "port");
    Equal("Concert", FileNames.Sanitize("Concert"), "not a device");
    Equal("_", FileNames.Sanitize("  "), "blank");
    Equal(@"_.#\001 - ⧹⧹server⧹x", FileNames.For(Request(playlist: true), @"\\server\x", "..", 1), "playlist");
    var longName = FileNames.For(Request(), new string('ñ', 200), null, null);
    Equal(75, longName.Length, "150 bytes, whole characters");
    Equal("Untitled", FileNames.For(Request(), null, null, null), "no title");
});

Test("A taken name gets a number and the existing file is not touched", () =>
{
    var output = Path.Combine(scratch, "out");
    var old = NewFile("out", "Song.mp3", "old");
    NewFile("out", "Other.mp4", "old");
    Equal(Path.Combine(output, "Song (2).mp3"), Move(NewFile("job", "1.mp3", "a"), output, "Song"), "second");
    Equal(Path.Combine(output, "Song (3).mp3"), Move(NewFile("job", "2.mp3", "b"), output, "Song"), "third");
    Equal(Path.Combine(output, "Other.mp3"), Move(NewFile("job", "3.mp3", "c"), output, "Other"), "other extension is free");
    Equal("old", File.ReadAllText(old), "first file");
    Equal(Path.Combine(output, "Mr. X vol. 2.mp3"), Move(NewFile("job", "4.mp3", "d"), output, "Mr. X vol. 2"), "dots in the title");
    Equal(Path.Combine(output, "Mix", "001 - A.mp3"), Move(NewFile("job", "5.mp3", "e"), output + @"\", @"Mix\001 - A"), "playlist folder");
});

Test("Downloads that end at once keep one file each", () =>
{
    var output = Path.Combine(scratch, "parallel");
    var sources = Enumerable.Range(0, 40).Select(i => NewFile("jobs", i + ".mp4", "file " + i)).ToArray();
    var saved = new System.Collections.Concurrent.ConcurrentBag<string>();
    Parallel.ForEach(sources, new ParallelOptions { MaxDegreeOfParallelism = 16 }, s => saved.Add(Move(s, output, "Same")));
    Equal(40, saved.Distinct().Count(), "different names");
    Equal(40, Directory.GetFiles(output).Select(File.ReadAllText).Distinct().Count(), "nothing lost");
});

Test("A name that leads outside the folder is refused", () =>
{
    var source = NewFile("job", "6.mp3", "x");
    try
    {
        Move(source, Path.Combine(scratch, "out"), @"..\escaped");
    }
    catch (IOException)
    {
        Check(File.Exists(source), "source kept");
        return;
    }
    throw new Exception("not refused");
});

Test("Only paths inside the private folder are accepted from yt-dlp", () =>
{
    Check(YtDlpService.IsInside(@"C:\T\job\00001.mp4", @"C:\T\job"), "inside");
    Check(!YtDlpService.IsInside(@"C:\T\job\..\x.mp4", @"C:\T\job"), "parent");
    Check(!YtDlpService.IsInside(@"C:\T\job2\x.mp4", @"C:\T\job"), "similar name");
    Check(!YtDlpService.IsInside(@"C:\Windows\win.ini", @"C:\T\job"), "elsewhere");
    Check(!YtDlpService.IsInside("", @"C:\T\job"), "empty");
    Check(YtDlpService.IsInside(@"D:\Mix\x.mp4", @"D:\"), "root of a drive");
});

Test("A copy is whole, or it is not there", () =>
{
    var source = NewFile("copy", "a.mp4", new string('x', 3_000_000));
    var copy = Path.Combine(scratch, "copy", "b.part");
    FileNames.CopyWhole(source, copy, CancellationToken.None);
    Equal(3_000_000L, new FileInfo(copy).Length, "size");
    using var closing = new CancellationTokenSource();
    closing.Cancel();
    try
    {
        FileNames.CopyWhole(source, copy, closing.Token);
        throw new Exception("not stopped");
    }
    catch (OperationCanceledException)
    {
        Check(File.Exists(source), "source kept");
    }
});

Test("Half an emoji is replaced and whole ones stay", () =>
{
    Equal("""{"a":"x\ufffd y"}""", YtDlpService.RepairText("""{"a":"x\ud83d y"}"""), "first half");
    Equal("""{"a":"\ufffd"}""", YtDlpService.RepairText("""{"a":"\udc4d"}"""), "second half");
    Equal("""{"a":"\ud83d\udc4d"}""", YtDlpService.RepairText("""{"a":"\ud83d\udc4d"}"""), "whole");
    Equal("""{"a":"\ufffd\ud83d\udc4d"}""", YtDlpService.RepairText("""{"a":"\ud83d\ud83d\udc4d"}"""), "half and whole");
    Equal("""{"a":"\\ud83d"}""", YtDlpService.RepairText("""{"a":"\\ud83d"}"""), "a written backslash");
    Equal("x\uFFFD y", YtDlpService.GetString(YtDlpService.ParseObject("""{"title":"x\ud83d y"}""")!.Value, "title"), "read");
    Equal("x\uFFFD", FileNames.For(Request(), "x\ud83d", null, null), "file name");
});

Test("An exception while reading yt-dlp's output is an error of the download, not the end of Mura", () =>
{
    var errors = new List<string>();
    YtDlpService.Guard(_ => throw new InvalidOperationException("broken"), "line", errors.Add);
    Equal("ERROR: broken", errors.Single(), "reported");
    YtDlpService.Guard(_ => throw new InvalidOperationException("broken"), "line", _ => throw new Exception("worse"));
    YtDlpService.Guard(_ => throw new Exception("not called"), null, null);
    Check(File.ReadAllText(ErrorLog.LogPath).Contains("broken"), "logged");
});

// ---------- Downloads, from what yt-dlp writes down ----------

Test("A single video is delivered at once", () =>
{
    var (session, staging, output) = NewSession(Request());
    Finished(session, staging, "00001.mp4", "Clip", list: null);
    Equal("Clip.mp4", string.Join('|', Files(output)), "at once");
    session.Close();
    Check(session.Result(0) is { Saved: 1, Total: 1 } result && result.IsComplete(false), "complete");
});

Test("A post delivers each of its videos", () =>
{
    var (session, staging, output) = NewSession(Request());
    Finished(session, staging, "00001.mp4", "Clip", 1, 2);
    Finished(session, staging, "00002.mp4", "Clip", 2, 2);
    ListEnd(session, staging, "playlist", "Mix", 2);
    session.Close();
    var result = session.Result(0);
    Equal("Clip (2).mp4|Clip.mp4", string.Join('|', Files(output)), "files");
    Check(result is { Saved: 2, Total: 2 } && result.IsComplete(false), "complete");
    session.Clean();
    Check(!Directory.Exists(staging), "private folder deleted");
});

Test("A post with a video and a linked show leaves everything to the second pass", () =>
{
    var (session, staging, output) = NewSession(Request());
    Finished(session, staging, "00001.mp4", "Own", 1, 2, "Post");
    ListEnd(session, staging, "multi_video", "Show", 2, """[{"_type": "url"}, {"_type": "url"}]""");
    ListEnd(session, staging, "playlist", "Post", 2, """[{"_type": "video"}, {"_type": "multi_video"}]""");
    session.ReadToEnd();
    Check(session.NeedsWholeShow, "second pass");
    session.Clean();
    Check(Files(output).Length == 0 && !Directory.Exists(staging), "nothing saved in the first one, nothing left for later");
});

Test("What yt-dlp writes down is delivered even if Mura reads it at the end", () =>
{
    var (session, staging, output) = NewSession(Request());
    WriteFile(staging, "00001.mp4", "Part 1", 1, "Show");
    WriteFile(staging, "00002.mp4", "Part 2", 2, "Show");
    WriteList(staging, "multi_video", "Show", 2);
    session.Close();
    Equal("Show.mp4", string.Join('|', Files(output)), "joined");
    Equal("Part 1+Part 2", File.ReadAllText(Path.Combine(output, "Show.mp4")), "whole");

    var (canceled, folder, saved) = NewSession(Request());
    WriteFile(folder, "00001.mp4", "Part 1", 1, "Show");
    WriteFile(folder, "00002.mp4", "Part 2", 2, "Show");
    File.AppendAllText(Path.Combine(folder, DownloadSession.LogName), "file {\"filepath\": \"half a li");
    canceled.Clean();
    Equal("Part 1.mp4|Part 2.mp4", string.Join('|', Files(saved)), "not known what they are: saved as they are");
    Check(!Directory.Exists(folder), "then deleted");
});

Test("Titles that imitate yt-dlp or Mura change nothing", () =>
{
    var (session, staging, output) = NewSession(Request());
    var evil = "x\n[download] Downloading multi_video: y\nlist {\"_type\":\"multi_video\"}\t[]\nmura#0#E";
    foreach (var line in evil.Split('\n'))
        session.OnLine(line);
    Finished(session, staging, "00001.mp4", evil, 1, 2, evil);
    Finished(session, staging, "00002.mp4", "b", 2, 2, evil);
    ListEnd(session, staging, "playlist", evil, 2);
    session.Close();
    Check(Files(output).Length == 2 && !session.NeedsWholeShow && session.Result(0).IsComplete(false), "both saved");

    var (other, _, _) = NewSession(Request());
    Check(session.Tag != other.Tag, "a tag for each download");
    foreach (var arg in YtDlpService.BuildDownloadArgs(Request(), "job", other.Tag).Where(a => a.Contains("before_dl:mura") || a.Contains("after_video:")))
        Check(arg.Contains(other.Tag), arg);
});

Test("A file outside the private folder is not taken", () =>
{
    var (session, staging, output) = NewSession(Request());
    var mine = NewFile("mine", "00001.mp4", "mine");
    File.AppendAllText(Path.Combine(staging, DownloadSession.LogName), "file " + Json(new { filepath = mine, title = "x" }) + "\n");
    session.Close();
    Check(File.Exists(mine) && Files(output).Length == 0, "untouched");
    try { session.Result(0); throw new Exception("no error"); }
    catch (InvalidOperationException ex) { Check(ex.Message.Contains("outside"), "told"); }
});

Test("Two shows in a row keep their own names, even if one can't be delivered", () =>
{
    var (session, staging, output) = NewSession(Request(playlist: true), plan: Plan("""
        {"_type": "playlist", "id": "Season", "title": "Season", "entries": [
          {"_type": "url", "url": "https://x/A"}, {"_type": "url", "url": "https://x/B"}]}
        """));
    WriteFile(staging, "00001.mp4", "a1", 1, "A");
    WriteFile(staging, "00002.mp4", "a2", 2, "A");
    WriteList(staging, "multi_video", "A", 2, url: "https://x/A");
    // Something in the way of its folder.
    Directory.CreateDirectory(output);
    File.WriteAllText(Path.Combine(output, "Season"), "");
    session.OnLine(session.Tag + "E");
    File.Delete(Path.Combine(output, "Season"));
    WriteFile(staging, "00003.mp4", "b1", 1, "B");
    WriteFile(staging, "00004.mp4", "b2", 2, "B");
    WriteList(staging, "multi_video", "B", 2, url: "https://x/B");
    WriteList(staging, "playlist", "Season", 2, """[{"_type":"multi_video"},{"_type":"multi_video"}]""");
    session.Close();
    Equal(@"Season\002 - B.mp4", string.Join('|', Files(output)), "the second one");
    Equal("b1+b2", File.ReadAllText(Path.Combine(output, "Season", "002 - B.mp4")), "with its own parts");
    var result = session.Result(0);
    Check(result is { Saved: 1, Total: 2, Kept: [{ Title: "001 - A" } kept] } && File.ReadAllText(kept.Path) == "a1+a2", "the first one is kept");
    session.Clean();
    Check(File.Exists(result.Kept[0].Path), "and stays");
    Deliveries.Discard(result.Kept[0].Path);
    Check(!Directory.Exists(staging), "until it is discarded");
});

Test("Parts that can't be joined are kept, and it says so", () =>
{
    var (session, staging, output) = NewSession(Request(), join: (_, output, _) =>
    {
        File.WriteAllText(output, "half");
        return Task.FromResult(false);
    });
    Finished(session, staging, "00001.mp4", "Part 1", 1, 2, "Show");
    Finished(session, staging, "00002.mp4", "Part 2", 2, 2, "Show");
    ListEnd(session, staging, "multi_video", "Show", 2);
    session.Close();
    Equal(@"Show\001 - Part 1.mp4|Show\002 - Part 2.mp4", string.Join('|', Files(output)), "parts");
    var result = session.Result(1);
    Check(result is { Saved: 1, Total: 1 } && !result.IsComplete(false) && result.Detail(false)!.Contains("could not be joined"), "told");

    var (missing, folder, saved) = NewSession(Request(), join: (_, _, _) => throw new Exception("must not be tried"));
    Finished(missing, folder, "00001.mp4", "Part 1", 1, 3, "Show");
    Finished(missing, folder, "00003.mp4", "Part 3", 3, 3, "Show");
    ListEnd(missing, folder, "multi_video", "Show", 3);
    missing.Close();
    Equal(@"Show\001 - Part 1.mp4|Show\003 - Part 3.mp4", string.Join('|', Files(saved)), "one part failed");
});

Test("A show whose parts are links, or are many, needs a pass of its own", () =>
{
    var (links, a, _) = NewSession(Request());
    ListEnd(links, a, "multi_video", "Show", 3, """[{"_type":"url"},{"_type":"url"},{"_type":"url"}]""");
    links.ReadToEnd();
    Check(links.NeedsWholeShow, "links");

    var (many, b, _) = NewSession(Request());
    ListEnd(many, b, "multi_video", "Show", 30);
    many.ReadToEnd();
    Check(many.NeedsWholeShow, "more than a post");

    var (second, c, _) = NewSession(Request(), wholeShow: true);
    ListEnd(second, c, "multi_video", "Show", 30);
    second.ReadToEnd();
    Check(!second.NeedsWholeShow, "only once");
    Check(!YtDlpService.BuildDownloadArgs(Request(), "job", "tag", wholeShow: true).Contains("--flat-playlist"), "its links are followed");
});

Test("What is left out is counted, and says how to get it", () =>
{
    var (post, staging, _) = NewSession(Request() with { Url = "https://example.com/post" });
    Finished(post, staging, "00001.mp4", "Clip", 1, 2);
    ListEnd(post, staging, "playlist", "Mix", 2, """[{"id":"a"},{"_type":"url_transparent"}]""");
    post.Close();
    var result = post.Result(0);
    Equal("Saved 1 of 2", result.Status(false), "status");
    Equal("1 more video from this link was left out. Paste the link in Mura and tick “Download all its videos”.", result.Detail(false), "detail");

    var (page, folder, _) = NewSession(Request() with { Url = "https://example.com/news" });
    ListEnd(page, folder, "playlist", "News", 3, """[{"_type":"url"},{"_type":"url"},{"_type":"url"}]""");
    page.Close();
    try
    {
        page.Result(0);
        throw new Exception("nothing was saved");
    }
    catch (InvalidOperationException ex)
    {
        Equal("This link has several videos. Paste the link in Mura and tick “Download all its videos”.", YtDlpService.FriendlyError(ex.Message), "page");
    }
    Check(YtDlpService.LeftOut("https://www.youtube.com/playlist?list=PL1", 9, nothingSaved: true).StartsWith("This link is a playlist. "), "playlist");
});

Test("Canceling keeps what was finished, and says so", () =>
{
    var stream = new PreviewStream("https://x/v", new Dictionary<string, string>());
    var (session, staging, output) = NewSession(Request(MediaKind.Audio) with { CoverStream = stream, CoverSeconds = 1 });
    Finished(session, staging, "00001.mp3", "Song", list: null);
    Check(session.CoverTarget == Path.Combine(staging, "00001.mp3") && Files(output).Length == 0, "waits for its cover");
    session.Close(stopped: true);
    Equal("Song.mp3", string.Join('|', Files(output)), "delivered");
    var result = session.Result(0, canceled: true);
    Equal("Canceled · 1 already saved | Song.mp3", $"{result.Status(false)} | {result.Detail(false)}", "told");
    Check(!result.IsComplete(false), "not complete");
});

Test("If the last step fails, the download is saved as it came", () =>
{
    var (failed, folder, _) = NewSession(Request(MediaKind.Audio));
    Finished(failed, folder, "00001.webm", "Song", list: null);
    failed.Close();
    Check(failed.Result(0) is var told && told.Status(false) == "Saved 1, with errors" && told.Detail(false)!.Contains("as it was downloaded"), "not just done");

    var (session, staging, output) = NewSession(Request(MediaKind.Audio));
    Started(staging, "00001.webm", "Song", null, null);
    File.WriteAllText(Path.Combine(staging, "00001.webm"), "whole");
    File.WriteAllText(Path.Combine(staging, "00001.mp3"), "ha");
    File.WriteAllText(Path.Combine(staging, "00001.jpg"), "picture");
    Started(staging, "00002.webm", "Other", null, null);
    File.WriteAllText(Path.Combine(staging, "00002.webm.part"), "half");
    session.OnError("ERROR: Postprocessing: audio conversion failed");
    session.Close();
    Equal("Song.webm", string.Join('|', Files(output)), "the original, and no half download");
    Check(session.Result(1).Detail(false)!.Contains("as it was downloaded"), "told");
});

Test("A download that can't be delivered stays, is told, and is delivered by the next session", () =>
{
    var temp = Path.Combine(scratch, "temp");
    var staging = Directory.CreateDirectory(Path.Combine(temp, "job")).FullName;
    var blocked = NewFile("blocked", "out", "a file where the folder should be");
    var session = new DownloadSession(staging, Request() with { OutputFolder = blocked }, null, CancellationToken.None);
    Finished(session, staging, "00001.mp4", "Clip", list: null);
    File.WriteAllText(Path.Combine(staging, "junk.part"), "x");
    session.Close();
    var result = session.Result(0);
    var kept = Path.Combine(staging, "00001.mp4");
    Equal("Could not save it", result.Status(false), "status");
    Check(result.Kept.Single().Path == kept && result.Path == kept && result.Detail(false)!.Contains(kept), "where it is");
    Check(Deliveries.StuckBytes >= 4, "its size counts");
    session.Clean();
    Equal("00001.mp4|" + Deliveries.JournalName, string.Join('|', Files(staging)), "only what matters");
    Check(Deliveries.HasPending(staging), "protected from the cleanup");

    // The next session: the folder is back.
    var next = Directory.CreateDirectory(Path.Combine(scratch, "temp2")).FullName;
    Directory.Move(staging, Path.Combine(next, "job"));
    Check(Deliveries.HasPending(Path.Combine(next, "job")), "protected in the next session");
    Equal(1, Deliveries.Recover(next, CancellationToken.None).Count(r => r.Error != null), "still blocked");
    Directory.Move(Path.Combine(next, "job"), Path.Combine(next, "job2"));
    File.Delete(blocked);
    var recovered = Deliveries.Recover(next, CancellationToken.None).Single();
    Check(recovered.Error == null && recovered.Path == Path.Combine(blocked, "Clip.mp4") && File.Exists(recovered.Path), "delivered");
    Check(!Directory.Exists(Path.Combine(next, "job2")), "then deleted");
});

Test("A pending download can go to another folder or be discarded", () =>
{
    string Kept(string name)
    {
        var blocked = NewFile(name, "out", "x");
        var staging = Directory.CreateDirectory(Path.Combine(scratch, name, "job")).FullName;
        var session = new DownloadSession(staging, Request() with { OutputFolder = blocked }, null, CancellationToken.None);
        Finished(session, staging, "00001.mp4", "Clip", list: null);
        session.Clean();
        return session.Result(0).Kept.Single().Path;
    }

    var before = Deliveries.StuckBytes;
    var first = Kept("send");
    var other = NewFile("send/other", "Clip.mp4", "mine");
    Equal(before + 4, Deliveries.StuckBytes, "counted");
    try { Deliveries.SendTo(first, other, CancellationToken.None); throw new Exception("a file is no folder"); }
    catch (IOException) { }
    Check(File.Exists(first) && Deliveries.HasPending(Path.GetDirectoryName(first)!), "still there after failing");
    Equal(Path.Combine(scratch, "send", "other", "Clip (2).mp4"), Deliveries.SendTo(first, Path.GetDirectoryName(other)!, CancellationToken.None), "sent");
    Equal("mine", File.ReadAllText(other), "nothing replaced");
    Check(!Directory.Exists(Path.GetDirectoryName(first)), "private folder deleted");

    var second = Kept("discard");
    Deliveries.Discard(second);
    Check(!Directory.Exists(Path.GetDirectoryName(second)), "discarded");
    Equal(before, Deliveries.StuckBytes, "not counted any more");
});

// What the next session does with a private folder, as it is when Mura is killed.
(Recovered[] Result, string Temp) Killed(string staging)
{
    var temp = Path.Combine(scratch, "killed-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temp);
    // Another path: this session does not touch its own folders. yt-dlp's list has the old one.
    var next = Path.Combine(temp, "job");
    Directory.Move(staging, next);
    var log = Path.Combine(next, DownloadSession.LogName);
    File.WriteAllText(log, File.ReadAllText(log).Replace(Json(staging)[1..^1], Json(next)[1..^1]));
    Check(Deliveries.HasPending(next), "not a leftover");
    return (Deliveries.Recover(temp, CancellationToken.None).ToArray(), temp);
}

Test("Killed while a list goes on, the next session saves what was finished, once", () =>
{
    foreach (var playlist in new[] { false, true })
    {
        var (session, staging, output) = NewSession(Request(playlist: playlist));
        session.WriteTarget();
        Finished(session, staging, "00001.mp4", "One", 1, 3);
        Finished(session, staging, "00002.mp4", "Two", 2, 3);
        // Finished, but Mura did not get to read it.
        WriteFile(staging, "00003.mp4", "Three", 3, "Mix");
        Started(staging, "00004.mp4", "Four", 4, "Mix");
        File.WriteAllText(Path.Combine(staging, "00004.mp4.part"), "half");
        File.WriteAllText(Path.Combine(staging, "00005.f137.mp4"), "half");
        Equal(0, Files(output).Length, "nothing yet");

        var (result, temp) = Killed(staging);
        Equal(playlist ? @"Mix\001 - One.mp4|Mix\002 - Two.mp4|Mix\003 - Three.mp4" : "One.mp4|Three.mp4|Two.mp4", string.Join('|', Files(output)), "files");
        Check(result.Length == 3 && result.All(r => r.Error == null) && Directory.GetDirectories(temp).Length == 0, "all saved, folder deleted");
        Equal(0, Deliveries.Recover(temp, CancellationToken.None).Count, "only once");
    }
});

Test("Killed when the list of pending files could not be written, nothing is lost", () =>
{
    var (session, staging, output) = NewSession(Request());
    session.WriteTarget();
    Finished(session, staging, "00001.mp4", "One", 1, 3);
    // As an antivirus or a backup would have it.
    using (new FileStream(Path.Combine(staging, "undelivered.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        Finished(session, staging, "00002.mp4", "Two", 2, 3);
    var (result, temp) = Killed(staging);
    Equal("One.mp4|Two.mp4", string.Join('|', Files(output)), "files");
    Check(result.Length == 2 && Directory.GetDirectories(temp).Length == 0, "once");
});

Test("Killed after joining a show, its parts are not saved too", () =>
{
    var (session, staging, _) = NewSession(Request());
    var output = NewFile("joinkill", "out", "in the way");
    session = new DownloadSession(staging, Request() with { OutputFolder = output }, null, CancellationToken.None)
    {
        JoinParts = (parts, file, _) => { File.WriteAllText(file, "whole"); return Task.FromResult(true); },
    };
    session.WriteTarget();
    Finished(session, staging, "00001.mp4", "One", 1, 2, "Show");
    Finished(session, staging, "00002.mp4", "Two", 2, 2, "Show");
    ListEnd(session, staging, "multi_video", "Show", 2);
    session.ReadToEnd();
    Check(File.Exists(Path.Combine(staging, "00001.mp4")), "the parts are still there");
    File.Delete(output);
    var (result, _) = Killed(staging);
    Check(result.Single().Error == null, "one file");
    Equal("Show.mp4", string.Join('|', Files(output)), "the show");
});

Test("yt-dlp's list is checked as strictly as Mura's", () =>
{
    var output = Path.Combine(scratch, "strict");
    string To(string folder) => "to " + Json(new { Folder = folder, WholePlaylist = false }) + "\n";
    var bad = new (string Name, Func<string, string> Log)[]
    {
        ("no folder", job => File("00001.mp4", job)),
        ("relative folder", job => To("strict") + File("00001.mp4", job)),
        ("folder with ..", job => To(output + @"\..\x") + File("00001.mp4", job)),
        ("file elsewhere", job => To(output) + File("00001.mp4", @"C:\Elsewhere")),
        ("partial", job => To(output) + File("00001.part", job)),
        ("other name", job => To(output) + File("notes.mp4", job)),
    };
    static string File(string name, string folder) => "file " + Json(new { filepath = Path.Combine(folder, name), title = "x" }) + "\r\n";
    var temp = Path.Combine(scratch, "stricttemp");
    foreach (var (name, log) in bad)
    {
        var job = Path.Combine(temp, name.Replace("..", "dots"));
        foreach (var file in new[] { "00001.mp4", "00001.part", "notes.mp4" })
            NewFile(job, file, "whole");
        NewFile(job, DownloadSession.LogName, log(job));
    }
    var result = Deliveries.Recover(temp, CancellationToken.None);
    Check(result.Count == bad.Length && result.All(r => r.Folder == ""), "each one is told");
    Check(Files(temp).Length == bad.Length * 4 && Files(output).Length == 0, "nothing touched");
});

Test("Recovery deletes half copies, ignores what arrived and never touches a damaged list", () =>
{
    var output = Directory.CreateDirectory(Path.Combine(scratch, "recovered")).FullName;
    string Half(char c) => "mura-" + new string(c, 32) + ".part";
    Delivery Good(string file, char c = 'a') => new(file, output, "Clip", Half(c));
    NewFile("temp3/a", "00001.mp4", "whole");
    NewFile("temp3/a", Deliveries.JournalName, Json(new[] { Good("00001.mp4") }));
    File.WriteAllText(Path.Combine(output, Half('a')), "wh");
    NewFile("temp3/b", Deliveries.JournalName, Json(new[] { Good("00002.mp4", 'b') }));
    NewFile("temp3/d", "00004.mp4", "unfinished");

    var record = Path.Combine(PlaylistRecord.Dir, new string('A', 32) + ".txt");
    Check(Deliveries.IsValid(Good("joined-00001.mp4") with { Name = @"Mix\001 - Clip", Record = record }), "a good one");
    // One bad line spoils the list, even next to a good one.
    var victim = NewFile("victim", "mura-x.part", "mine");
    var bad = new Dictionary<string, string>
    {
        ["not json"] = "[{",
        ["empty"] = "[]",
        ["null"] = "null",
        ["nothing in it"] = "[null]",
        ["twice"] = Json(new[] { Good("00001.mp4"), Good("00001.mp4", 'b') }),
        ["file elsewhere"] = Json(new[] { Good("00001.mp4"), Good(@"..\d\00004.mp4", 'c') }),
        ["the list itself"] = Json(new[] { Good(Deliveries.JournalName) }),
        ["short provisional"] = Json(new[] { Good("00001.mp4") with { Provisional = "mura-x.part" } }),
        ["provisional elsewhere"] = Json(new[] { Good("00001.mp4") with { Provisional = @"..\victim\mura-x.part" } }),
        ["relative folder"] = Json(new[] { Good("00001.mp4") with { Folder = "recovered" } }),
        ["drive folder"] = Json(new[] { Good("00001.mp4") with { Folder = @"\recovered" } }),
        ["folder with .."] = Json(new[] { Good("00001.mp4") with { Folder = output + @"\..\victim" } }),
        ["name with .."] = Json(new[] { Good("00001.mp4") with { Name = @"..\victim\Clip" } }),
        ["absolute name"] = Json(new[] { Good("00001.mp4") with { Name = @"C:\Clip" } }),
        ["record elsewhere"] = Json(new[] { Good("00001.mp4") with { Record = victim } }),
        ["record with .."] = Json(new[] { Good("00001.mp4") with { Record = Path.Combine(PlaylistRecord.Dir, "..", new string('A', 32) + ".txt") } }),
        ["bad item"] = Json(new[] { Good("00001.mp4") with { Item = new PlaylistItem("a", "b", "c", "d", 1, 3, 2) } }),
    };
    foreach (var (name, journal) in bad)
    {
        NewFile("temp3/bad " + name.Replace(".", "x"), "00001.mp4", "whole");
        NewFile("temp3/bad " + name.Replace(".", "x"), Deliveries.JournalName, journal);
    }

    var result = Deliveries.Recover(Path.Combine(scratch, "temp3"), CancellationToken.None);
    Equal("Clip.mp4", string.Join('|', Files(output)), "one whole file and no half copies");
    Equal(1, result.Count(r => r.Error == null), "delivered");
    Equal(bad.Count, result.Count(r => r is { Error: not null, Folder: "" }), "each damaged list is told");
    foreach (var (name, journal) in bad)
    {
        var folder = Path.Combine(scratch, "temp3", "bad " + name.Replace(".", "x"));
        Check(File.Exists(Path.Combine(folder, "00001.mp4")) && File.ReadAllText(Path.Combine(folder, Deliveries.JournalName)) == journal, name);
    }
    Equal("mine", File.ReadAllText(victim), "other files");
    Check(!Directory.Exists(Path.Combine(scratch, "temp3", "b")), "nothing pending");
    Check(File.Exists(Path.Combine(scratch, "temp3", "d", "00004.mp4")), "no list: not its business");
});

Test("After several failed deliveries, or too much waiting, the playlist stops", () =>
{
    DownloadSession Blocked(string name, out string staging)
    {
        staging = NewSession(Request()).Staging;
        return new DownloadSession(staging, Request() with { OutputFolder = NewFile(name, "out", "x") }, null, CancellationToken.None);
    }

    var session = Blocked("blocked2", out var staging);
    for (var i = 1; i <= 3; i++)
    {
        Check(!session.GivenUp.IsCancellationRequested, "not yet");
        Finished(session, staging, $"0000{i}.mp4", "Song " + i, list: null);
    }
    Check(session.GivenUp.IsCancellationRequested, "given up");
    Equal(3, Files(staging).Count(f => f.EndsWith(".mp4")), "all kept");

    var limit = DownloadSession.MaxStuckBytes;
    DownloadSession.MaxStuckBytes = Deliveries.StuckBytes + 3;
    try
    {
        var full = Blocked("blocked3", out var folder);
        Finished(full, folder, "00001.mp4", "Long", list: null);
        Check(full.GivenUp.IsCancellationRequested, "too much");
    }
    finally
    {
        DownloadSession.MaxStuckBytes = limit;
    }
});

// ---------- What a playlist already has ----------

Test("Repeating a playlist only skips the same entry of the same list while its file is there", () =>
{
    var output = Path.Combine(scratch, "again");
    var record = PlaylistRecord.PathFor(Request(playlist: true) with { OutputFolder = output });
    var a = NewFile("again/Mix", "001 - a.mp4", "aaa");
    var b = NewFile("again/Mix", "002 - b.mp4", "bbb");
    PlaylistRecord.Add(record, PlaylistRecord.ItemFor("L", "Site", "a", "https://x/a", 1)!, a);
    PlaylistRecord.Add(record, PlaylistRecord.ItemFor("L", "Site", "b", "https://x/b", 2)!, b);
    var saved = PlaylistRecord.Read(record, output);
    Equal(a, saved.Find("L", "https://x/a", "a", 1), "there");
    Equal(a, saved.Find("L", "https://x/a", null, 1), "the list gives no id");
    Check(saved.Find("Other", "https://x/a", "a", 1) == null, "another list");
    Check(saved.Find("L", "https://x/a2", "a", 1) == null, "same id, another link");
    Check(saved.Find("L", "https://x/a", "a2", 1) == null, "same link, another id");
    Check(saved.Find("L", "https://x/a", "a", 2) == null, "twice in the list and only one file");

    File.AppendAllText(a, "changed");
    File.Delete(b);
    saved = PlaylistRecord.Read(record, output);
    Check(saved.Find("L", "https://x/a", "a", 1) == null && saved.Find("L", "https://x/b", "b", 1) == null, "changed or deleted");

    Check(PlaylistRecord.ItemFor("L", "Generic", "audio", "https://x/1/audio.mp3", 1) == null, "generic ids are not ids");
    Check(PlaylistRecord.ItemFor("L", "Site", "a", null, 1) == null && PlaylistRecord.ItemFor(null, "Site", "a", "u", 1) == null &&
          PlaylistRecord.ItemFor("L", "Site", "", "u", 1) == null && PlaylistRecord.ItemFor("L", "Site", "a", "u", null) == null, "something missing");
});

Test("A show saved in parts is there only if all its parts are", () =>
{
    var output = Path.Combine(scratch, "parts");
    var record = PlaylistRecord.PathFor(Request(playlist: true) with { OutputFolder = output });
    var item = PlaylistRecord.ItemFor("L", "Site", "s", "https://x/s", 3)! with { Parts = 2 };
    PlaylistRecord.Add(record, item, NewFile("parts", "1.mp4", "1"));
    Check(PlaylistRecord.Read(record, output).Find("L", "https://x/s", null, 1) == null, "one of two");
    var second = NewFile("parts", "2.mp4", "2");
    PlaylistRecord.Add(record, item with { Part = 2 }, second);
    Check(PlaylistRecord.Read(record, output).Find("L", "https://x/s", null, 1) != null, "both");
    File.Delete(second);
    Check(PlaylistRecord.Read(record, output).Find("L", "https://x/s", null, 1) == null, "one deleted");
});

Test("The plan of a playlist leaves empty places, and looks inside its lists", () =>
{
    const string top = """
        {"_type": "playlist", "id": "T", "title": "Top", "entries": [
          {"_type": "url", "url": "https://x/a", "id": "a"},
          {"_type": "url", "url": "https://x/b", "id": "b"},
          {"_type": "url", "url": "https://x/a", "id": "a"},
          {"_type": "url", "url": "https://x/list"},
          {"_type": "url", "url": "https://x/done", "ie_key": "YoutubeTab"}]}
        """;
    const string list = """{"_type": "playlist", "id": "I", "title": "Inner", "entries": [{"_type": "url", "url": "https://x/a", "id": "a"}, {"_type": "url", "url": "https://x/c"}]}""";
    const string done = """{"_type": "playlist", "id": "D", "title": "Done", "entries": [{"_type": "url", "url": "https://x/d"}, {"_type": "url", "url": "https://x/e"}]}""";
    var saved = new SavedItems();
    void Save(string from, string id, int index) => saved.Add(new PlaylistItem(from, "Site", id, "https://x/" + id, index), id + ".mp4");
    Save("T", "b", 2);
    Save("T", "a", 1);
    Save("D", "d", 1);
    Save("D", "e", 2);
    saved.AddList("https://x/list");

    var plan = Plan(top, saved, ("https://x/list", list), ("https://x/done", done));
    var entries = plan.List!["entries"]!.AsArray();
    Check(entries[0] != null && entries[1] == null && entries[2] != null, "b is there; a should be twice");
    Check(entries[3]!["entries"]!.AsArray().Count == 2, "a is in another list");
    Check(entries[4] == null, "a whole list");
    Check(plan is { Skipped: 3, Removed: 2, IsDone: false, Title: "Top" }, "count");
    Check(plan.IsPlaylist("T", "Top") && plan.IsPlaylist("I", "Inner") && !plan.IsPlaylist("X", "Show"), "known lists");
    Equal(("I", "Inner", 2), plan.Find("https://x/c")!.Value, "place");

    Save("T", "a", 3);
    Check(Plan(top.Replace("https://x/list", "https://x/b").Replace("https://x/done", "https://x/a"), saved) is { IsDone: false }, "more times than files");
    var all = Plan("""{"_type": "playlist", "id": "D", "title": "Done", "entries": [{"_type": "url", "url": "https://x/d"}, {"_type": "url", "url": "https://x/e"}]}""", saved);
    Check(all is { IsDone: true, Skipped: 2 } && all.SavedFile == "d.mp4", "nothing new");
});

Test("After canceling inside a list of a list, what was saved is recognized", () =>
{
    const string top = """{"_type": "playlist", "id": "Top", "title": "Top", "entries": [{"_type": "url", "url": "https://x/in"}]}""";
    const string inner = """{"_type": "playlist", "id": "In", "title": "In", "entries": [{"_type": "url", "url": "https://x/a", "id": "A"}, {"_type": "url", "url": "https://x/b", "id": "B"}]}""";
    foreach (var (listUrl, known) in new[] { ("https://x/in", true), ("https://x/other", false), (null, false) })
    {
        var (session, staging, output) = NewSession(Request(playlist: true), plan: Plan(top));
        WriteFile(staging, "00001.mp4", "A", 1, "In", "https://x/a", listUrl);
        session.Clean();
        Equal(@"In\001 - A.mp4", string.Join('|', Files(output)), "saved");
        var saved = PlaylistRecord.Read(PlaylistRecord.PathFor(Request(playlist: true) with { OutputFolder = output }), output);
        Equal(known, saved.IsList("https://x/in"), "noted");
        var again = Plan(top, saved, ("https://x/in", inner));
        Check(again.Skipped == (known ? 1 : 0) && !again.IsDone, "only what is there is skipped");
        if (known)
            Check(again.List!["entries"]![0]!["entries"] is System.Text.Json.Nodes.JsonArray { Count: 2 } left && left[0] == null && left[1] != null, "the rest is downloaded");
    }
});

Test("Many lists inside a list are read a few at once: all the saved ones, and new ones up to a limit", () =>
{
    static string Lists(string id, string kind, int count) =>
        Json(new { _type = "playlist", id, title = id, entries = Enumerable.Range(0, count).Select(i => new { _type = "url", url = $"https://x/{id}/{i}", ie_key = kind }) });
    static (PlaylistPlan Plan, int Count, int Most) Read(string top, SavedItems saved, Func<string, string> inner)
    {
        var (now, most, count) = (0, 0, 0);
        var sync = new object();
        var plan = PlaylistPlan.CreateAsync("", saved, async url =>
        {
            if (url != "")
            {
                lock (sync)
                {
                    count++;
                    most = Math.Max(most, ++now);
                }
                await Task.Delay(5);
                lock (sync)
                    now--;
            }
            return (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(url == "" ? top : inner(url))!;
        }).Result!;
        return (plan, count, most);
    }

    var saved = new SavedItems();
    var file = NewFile("manylists", "a.mp4", "a");
    for (var i = 0; i < 100; i++)
    {
        saved.AddList("https://x/T/" + i);
        saved.Add(PlaylistRecord.ItemFor("L" + i, "Site", "a", "https://x/a", 1)!, file);
    }
    var again = Read(Lists("T", "Site", 100), saved,
        url => Json(new { _type = "playlist", id = "L" + url.Split('/')[^1], title = "L", entries = new[] { new { _type = "url", url = "https://x/a", id = "a" } } }));
    Check(again.Count == 100 && again.Most is > 1 and <= 4, $"{again.Count} read, {again.Most} at once");
    Check(again.Plan is { IsDone: true, Skipped: 100 }, "nothing is downloaded again");

    var tabs = Read(Lists("T", "YoutubeTab", 10), new SavedItems(), url => Lists("N" + url.Split('/')[^1], "YoutubeTab", 10));
    Equal(40, tabs.Count, "new ones");
    var last = tabs.Plan.List!["entries"]!.AsArray()[9]!["entries"]!.AsArray();
    Check(last.Count == 10 && last.All(e => e!["url"] != null), "the others are left to yt-dlp");
});

Test("Lists that bring their videos inside, videos and shows are left to yt-dlp", () =>
{
    var post = Plan("""{"_type": "playlist", "id": "P", "title": "Post", "entries": [{"id": "a", "formats": []}, {"_type": "url", "url": "https://x/b"}]}""");
    Check(post is { List: null, IsDone: false } && post.IsPlaylist("P", "Post"), "post");
    Check(Plan("""{"_type": "multi_video", "id": "S", "title": "Show", "entries": [{"_type": "url", "url": "https://x/b"}]}""") is { List: null, Title: null } show &&
          !show.IsPlaylist("S", "Show"), "show");
    Check(Plan("""{"id": "v", "title": "Video"}""") is { List: null, Title: null }, "video");
});

Test("Other options, folder or link have their own record", () =>
{
    var request = Request(playlist: true);
    var records = new[]
    {
        request,
        request with { Url = request.Url + "&x" },
        request with { Quality = 720 },
        request with { VideoFormat = VideoFormat.Mkv },
        request with { Kind = MediaKind.Audio },
        request with { Subtitles = true },
        request with { TrimEnd = TimeSpan.FromSeconds(5) },
        request with { OutputFolder = @"C:\Downloads\Other" },
    }.Select(PlaylistRecord.PathFor).ToArray();
    Equal(records.Length, records.Distinct().Count(), "different");
    Equal(records[0], PlaylistRecord.PathFor(request with { OutputFolder = @"c:\downloads\mura" }), "same folder in Windows");
    Check(records.All(PlaylistRecord.IsRecordPath), "recognized");
});

Test("A damaged record only means downloading again, and its size has a limit", () =>
{
    var output = Path.Combine(scratch, "damaged");
    var good = NewFile("damaged", "a.mp4", "aaa");
    var outside = NewFile("elsewhere", "b.mp4", "bbb");
    PlaylistItem Item(string id) => new("L", "Site", id, id, 1);
    string Line(string id, long size, string? path) => Json(new { Item = Item(id), Size = size, Path = path });
    var record = NewFile("records", "damaged.txt", string.Join('\n', "\0\0garbage", "site a\t3\t" + good, "null", "[]", "{}",
        Json(new { Item = new { List = "L" }, Size = 3, Path = good }), Line("w", 3, null), Line("z", -3, good), Line("o", 3, outside), Line("a", 3, good), Line("c", 3, good)[..^5]));
    PlaylistRecord.Add(record, Item("n"), good);
    var saved = PlaylistRecord.Read(record, output);
    Equal("a|n", string.Join('|', new[] { "a", "c", "n", "o", "w", "z" }.Where(id => saved.Find("L", id, id, 1) != null)), "the good lines, and it goes on");

    File.WriteAllLines(record, Enumerable.Range(0, 60_000).Select(i => Line(i.ToString(), 3, good)));
    PlaylistRecord.Add(record, Item("new"), good);
    var lines = File.ReadAllLines(record).Where(l => l.Length > 0).ToArray();
    Check(lines.Length == 10_001 && lines[^1].Contains("\"new\""), "the newest stay");
    for (var i = 0; i < 210; i++)
        PlaylistRecord.Add(Path.Combine(scratch, "many", i + ".txt"), Item("a"), good);
    Equal(200, Directory.GetFiles(Path.Combine(scratch, "many")).Length, "records");
});

Test("The result tells how many were skipped", () =>
{
    var saved = new SavedItems();
    saved.Add(new PlaylistItem("Mix", "Site", "a", "https://x/a", 1), @"C:\Mix\a.mp4");
    saved.Add(new PlaylistItem("Mix", "Site", "c", "https://x/c", 3), @"C:\Mix\c.mp4");
    var plan = Plan("""
        {"_type": "playlist", "id": "Mix", "title": "Mix", "entries": [
          {"_type": "url", "url": "https://x/a"}, {"_type": "url", "url": "https://x/b"}, {"_type": "url", "url": "https://x/c"}]}
        """, saved);
    var (session, staging, output) = NewSession(Request(playlist: true), plan: plan);
    Finished(session, staging, "00001.mp4", "b", 2, 3, url: "https://x/b");
    Equal(@"Mix\002 - b.mp4", string.Join('|', Files(output)), "at once: it is known to be a playlist");
    ListEnd(session, staging, "playlist", "Mix", 3, """[{"id":"b"}]""");
    session.Close();
    var result = session.Result(0);
    Check(result is { Saved: 1, Total: 1, Skipped: 2 } && result.IsComplete(true), "count");
    Equal("✓ Done · 2 already there", result.Status(true), "status");
    var written = PlaylistRecord.Read(PlaylistRecord.PathFor(Request(playlist: true) with { OutputFolder = output }), output);
    Equal(Path.Combine(output, "Mix", "002 - b.mp4"), written.Find("Mix", "https://x/b", "b", 1), "written down");

    var (all, _, _) = NewSession(Request(playlist: true), plan: Plan("""{"_type": "playlist", "id": "Mix", "title": "Mix", "entries": [{"_type": "url", "url": "https://x/a"}]}""", saved));
    var nothing = all.Result(0);
    Equal("✓ Nothing new · 1 already there", nothing.Status(true), "nothing new");
    Equal(@"C:\Mix\a.mp4", nothing.Path, "something to show");
});

Test("A playlist with failures says how many were saved", () =>
{
    var (session, staging, _) = NewSession(Request(playlist: true));
    Finished(session, staging, "00001.mp4", "a", 1, 3);
    session.OnError("ERROR: [site] b: Video unavailable");
    session.OnError("ERROR: [site] c: Private video");
    ListEnd(session, staging, "playlist", "Mix", 3, """[{"id":"a"}]""");
    session.Close();
    var result = session.Result(1);
    Equal("Saved 1 of 3", result.Status(true), "status");
    Equal("This video is unavailable or was removed.", result.Detail(true), "why");
});

// ---------- Preview ----------

Test("Playlists, channels and user pages are lists whatever their address", () =>
{
    var list = Info("""{"_type": "playlist", "title": "Mix", "playlist_count": 12, "entries": [{"_type": "url", "ie_key": "Youtube"}]}""", null);
    Check(list.IsPlaylist && list.OnlyPlaylist, "playlist");
    Equal(12, list.PlaylistCount, "size");

    var channel = Info("""{"_type": "playlist", "title": "Someone", "playlist_count": 3, "entries": [{"_type": "url", "ie_key": "YoutubeTab"}]}""", null);
    Check(channel.IsPlaylist && channel.OnlyPlaylist, "channel");
    Equal((int?)null, channel.PlaylistCount, "tabs are not videos");

    var one = Info("""{"_type": "playlist", "title": "Mix", "playlist_count": 1, "entries": [{"_type": "url_transparent"}]}""", null);
    Check(one.IsPlaylist, "a list of one still shows the option");
});

Test("A video inside a playlist offers both; a post with several videos is no list", () =>
{
    var both = Info("""{"_type": "video", "title": "Song", "duration": 60}""", """{"_type": "playlist", "title": "Mix", "playlist_count": 5}""");
    Check(both.IsPlaylist && !both.OnlyPlaylist, "both");
    Equal("Song", both.Title, "title");

    var post = Info("""{"_type": "playlist", "title": "Post", "playlist_count": 2, "entries": [{"title": "a", "formats": []}]}""", null);
    Check(!post.IsPlaylist && !post.OnlyPlaylist, "post");

    var mixed = Info("""{"_type": "playlist", "title": "Post", "playlist_count": 2, "entries": [{"title": "a", "formats": []}, {"_type": "url"}]}""", null);
    Check(mixed.IsPlaylist && !mixed.OnlyPlaylist && mixed.PlaylistCount == 2, "a post that links to another video offers both");

    var show = Info("""{"_type": "multi_video", "title": "Show", "playlist_count": 3, "entries": [{"_type": "url"}]}""", null);
    Check(!show.IsPlaylist && !show.OnlyPlaylist && show.Title == "Show", "a show in parts is one video");

    var gone = Info(null, """{"_type": "playlist", "title": "Mix", "playlist_count": 5}""");
    Check(gone.IsPlaylist && gone.OnlyPlaylist, "the video is gone, the list is not");
});

Test("An absurd duration does not make a valid link fail", () =>
{
    Equal((TimeSpan?)null, Info("""{"title": "x", "duration": 1e300}""", null).Duration, "huge");
    Equal(TimeSpan.FromHours(30), Info("""{"title": "x", "duration": 108000}""", null).Duration, "30 hours");
    Equal("0 B / 10 B", YtDlpService.ParseProgress("0|10|NA|NA|1e300").detail, "time left");
});

Test("Subtitles are embedded in the display language and English, but not in trims or audio", () =>
{
    var previous = System.Globalization.CultureInfo.CurrentUICulture;
    System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("es-ES");
    try
    {
        var args = Args(Request() with { Subtitles = true });
        Check(args.Contains("--write-auto-subs") && args.Contains("--embed-subs"), "flags");
        Check(args.Contains("--write-subs"), "the site's own subtitles too");
        Equal("es,es-ES,es-419,en,en-US,en-GB", After(args, "--sub-langs"), "languages");

        Check(!Args(Request(start: TimeSpan.FromSeconds(5)) with { Subtitles = true }).Contains("--embed-subs"), "trim");
        Check(!Args(Request(MediaKind.Audio) with { Subtitles = true }).Contains("--embed-subs"), "audio");
        Check(!Args(Request()).Contains("--embed-subs"), "off by default");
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

if (Directory.Exists(scratch))
    Directory.Delete(scratch, recursive: true);

Console.WriteLine(failed == 0 ? $"All {tests.Count} tests passed." : $"{failed} of {tests.Count} tests failed.");
return failed == 0 ? 0 : 1;
