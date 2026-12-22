using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Mura_Converter;

/// <summary>
/// What Mura already saved for one playlist link, with one set of options, in one folder, so that
/// repeating it only brings what is new. An item is skipped only by its exact id, and while the very
/// file Mura saved is still there with the same size. Without a record everything is downloaded.
/// </summary>
internal static class PlaylistRecord
{
    // One line per item: id, size and path. The newest are at the end.
    private const int MaxItems = 10_000;
    private const int MaxRecords = 200;
    private const long MaxBytes = 8 * 1024 * 1024;

    internal static string Dir = Path.Combine(AppSettings.SettingsDir, "playlists");
    private static readonly object Lock = new();

    /// <summary>The record of a download, by everything that changes its files.</summary>
    public static string PathFor(DownloadRequest r)
    {
        // Another way to write the same link just downloads again.
        var key = string.Join('\n', r.Url.Trim(), r.Kind, r.Kind == MediaKind.Audio ? r.AudioFormat : r.VideoFormat, r.Quality,
            r is { Kind: MediaKind.Video, Subtitles: true } ? YtDlpService.SubtitleLanguages(CultureInfo.CurrentUICulture) : "",
            r.TrimStart?.Ticks, r.TrimEnd?.Ticks, Path.GetFullPath(r.OutputFolder).ToUpperInvariant());
        return Path.Combine(Dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32] + ".txt");
    }

    /// <summary>yt-dlp's archive id of a video: "youtube abc".</summary>
    public static string? IdOf(string? site, string? id) =>
        string.IsNullOrEmpty(site) || string.IsNullOrEmpty(id) || id.Any(c => char.IsControl(c) || c == '\uFFFD')
            ? null
            : $"{site.ToLowerInvariant()} {id}";

    /// <summary>The id and file of each item that is still there. Damaged lines are left out.</summary>
    public static Dictionary<string, string> Read(string record, string folder)
    {
        lock (Lock)
            return ReadLines(record, folder).ToDictionary(line => line.Id, line => line.Path);
    }

    /// <summary>Notes a saved file. A video made of several parts has several ids.</summary>
    public static void Add(string record, string folder, string[] ids, string path)
    {
        try
        {
            lock (Lock)
            {
                var size = new FileInfo(path).Length;
                var lines = ReadLines(record, folder, checkFiles: false);
                lines.RemoveAll(line => ids.Contains(line.Id));
                lines.AddRange(ids.Select(id => (id, size, path)));

                Directory.CreateDirectory(Path.GetDirectoryName(record)!);
                // Written aside and swapped: never half a record.
                File.WriteAllLines(record + ".tmp", lines.TakeLast(MaxItems).Select(line =>
                    string.Create(CultureInfo.InvariantCulture, $"{line.Id}\t{line.Size}\t{line.Path}")));
                var isNew = !File.Exists(record);
                File.Move(record + ".tmp", record, overwrite: true);
                if (isNew)
                    DeleteOldest(Path.GetDirectoryName(record)!);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only costs downloading it again.
        }
    }

    private static List<(string Id, long Size, string Path)> ReadLines(string record, string folder, bool checkFiles = true)
    {
        var result = new Dictionary<string, (string, long, string)>();
        try
        {
            if (new FileInfo(record) is { Exists: true, Length: <= MaxBytes })
            {
                foreach (var line in File.ReadLines(record))
                {
                    if (line.Split('\t') is [{ Length: > 0 } id, var number, var path] &&
                        long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var size) &&
                        YtDlpService.IsInside(path, folder) &&
                        (!checkFiles || new FileInfo(path) is { Exists: true } file && file.Length == size))
                        result[id] = (id, size, path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // What could be read is still good.
        }
        return result.Values.ToList();
    }

    private static void DeleteOldest(string dir)
    {
        foreach (var old in new DirectoryInfo(dir).GetFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaxRecords))
            old.Delete();
    }
}
