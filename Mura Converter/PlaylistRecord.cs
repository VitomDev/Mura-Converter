using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mura_Converter;

/// <summary>
/// The place of a saved file in a playlist: which list, which entry of it (its site, id and link) and
/// at what position. A show that could not be joined has several parts.
/// </summary>
internal sealed record PlaylistItem(string List, string Site, string Id, string Url, int Index, int Part = 1, int Parts = 1);

/// <summary>
/// What Mura already saved for one playlist link, with one set of options, in one folder, so that
/// repeating it only brings what is new. An entry is only skipped if its list, id and link are the
/// same and the very files Mura saved for it are still there with the same size. When in doubt it is
/// downloaded again.
/// </summary>
internal static class PlaylistRecord
{
    // One line per file, as JSON. The newest are at the end.
    private const int MaxItems = 10_000;
    private const int MaxRecords = 200;
    private const long MaxBytes = 8 * 1024 * 1024;

    internal static string Dir = Path.Combine(AppSettings.SettingsDir, "playlists");
    private static readonly object Lock = new();

    /// <summary>A saved file or, without Item, an entry that turned out to be another list.</summary>
    private sealed record Line(PlaylistItem? Item, long Size, string Path, string? ListUrl = null);

    /// <summary>The record of a download, by everything that changes its files.</summary>
    public static string PathFor(DownloadRequest r)
    {
        // Another way to write the same link just downloads again.
        var key = string.Join('\n', r.Url.Trim(), r.Kind, r.Kind == MediaKind.Audio ? r.AudioFormat : r.VideoFormat, r.Quality,
            r is { Kind: MediaKind.Video, Subtitles: true } ? YtDlpService.SubtitleLanguages(CultureInfo.CurrentUICulture) : "",
            r.TrimStart?.Ticks, r.TrimEnd?.Ticks, Path.GetFullPath(r.OutputFolder).ToUpperInvariant());
        return Path.Combine(Dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32] + ".txt");
    }

    /// <summary>True for the paths that <see cref="PathFor"/> gives.</summary>
    public static bool IsRecordPath(string path) =>
        Path.GetFileName(path) is { Length: 36 } name && name.EndsWith(".txt", StringComparison.Ordinal) &&
        name[..32].All(char.IsAsciiHexDigitUpper) && path == Path.Combine(Dir, name);

    /// <summary>
    /// Null for what can't be recognized later: yt-dlp's generic extractor uses the file name of the
    /// link as id, so different videos share it.
    /// </summary>
    public static PlaylistItem? ItemFor(string? list, string? site, string? id, string? url, int? index) =>
        string.IsNullOrEmpty(list) || string.IsNullOrEmpty(site) || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(url) || index is not > 0 ||
        site.Equals("Generic", StringComparison.OrdinalIgnoreCase) || id.Contains('\uFFFD') || url.Contains('\uFFFD')
            ? null
            : new PlaylistItem(list, site, id, url, index.Value);

    public static void Add(string record, PlaylistItem item, string path) =>
        Append(record, () => new Line(item, new FileInfo(path).Length, path));

    /// <summary>Notes that an entry is a list, whose own entries have to be looked at.</summary>
    public static void AddList(string record, string url) => Append(record, () => new Line(null, 0, "", url));

    private static void Append(string record, Func<Line> line)
    {
        try
        {
            lock (Lock)
            {
                // The break goes first: a line that was cut short only spoils itself.
                var text = "\n" + JsonSerializer.Serialize(line());
                Directory.CreateDirectory(Path.GetDirectoryName(record)!);
                var file = new FileInfo(record);
                if (file is { Exists: true, Length: > MaxBytes })
                {
                    // Written aside and swapped: never half a record.
                    File.WriteAllLines(record + ".tmp", File.ReadLines(record).TakeLast(MaxItems));
                    File.Move(record + ".tmp", record, overwrite: true);
                }
                File.AppendAllText(record, text);
                if (!file.Exists)
                    DeleteOldest(Path.GetDirectoryName(record)!);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only costs downloading it again.
        }
    }

    /// <summary>What the record says that is still true. Damaged lines are left out.</summary>
    public static SavedItems Read(string record, string folder)
    {
        var saved = new SavedItems();
        try
        {
            lock (Lock)
            {
                if (!File.Exists(record))
                    return saved;
                foreach (var text in File.ReadLines(record).Where(l => l.Length > 0))
                {
                    if (Parse(text) is not { } line)
                        continue;
                    if (line.Item == null)
                        saved.AddList(line.ListUrl);
                    else if (YtDlpService.IsInside(line.Path, folder) && new FileInfo(line.Path) is { Exists: true } file && file.Length == line.Size)
                        saved.Add(line.Item, line.Path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // What could be read is still good.
        }
        return saved;
    }

    private static Line? Parse(string text)
    {
        try
        {
            var line = JsonSerializer.Deserialize<Line>(text);
            return line is { Path: not null } && (line.Item == null || IsValid(line.Item)) ? line : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsValid(PlaylistItem item) =>
        item is { List: not null, Site: not null, Id: not null, Url: not null, Part: > 0 } && item.Part <= item.Parts;

    private static void DeleteOldest(string dir)
    {
        foreach (var old in new DirectoryInfo(dir).GetFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaxRecords))
            old.Delete();
    }
}

/// <summary>The entries of a playlist whose files are still there.</summary>
internal sealed class SavedItems
{
    private readonly Dictionary<(string List, string Url), Dictionary<int, (PlaylistItem Item, Dictionary<int, string> Files)>> entries = new();
    private readonly HashSet<string> lists = new();

    public void AddList(string? url)
    {
        if (!string.IsNullOrEmpty(url))
            lists.Add(url);
    }

    public void Add(PlaylistItem item, string path)
    {
        if (!entries.TryGetValue((item.List, item.Url), out var places))
            entries[(item.List, item.Url)] = places = new();
        // The last download of a position is the one that counts.
        if (!places.TryGetValue(item.Index, out var place) || place.Item with { Part = item.Part } != item)
            places[item.Index] = place = (item, new());
        place.Files[item.Part] = path;
    }

    public bool IsList(string? url) => url != null && lists.Contains(url);

    /// <summary>
    /// The file of an entry that is complete, or null. An entry that appears several times in its list
    /// (<paramref name="times"/>) needs all its copies.
    /// </summary>
    public string? Find(string? list, string? url, string? id, int times)
    {
        if (list == null || url == null || !entries.TryGetValue((list, url), out var places))
            return null;
        var complete = places.Values.Where(p => p.Files.Count == p.Item.Parts && (id == null || id == p.Item.Id)).ToList();
        return complete.Count >= times ? complete[^1].Files.Values.First() : null;
    }
}
