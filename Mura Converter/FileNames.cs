using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Mura_Converter;

/// <summary>
/// Names of the downloaded files. yt-dlp saves each download in a private folder; Mura names it
/// and moves it from there, so that a file that already exists is never touched.
/// </summary>
internal static class FileNames
{
    /// <summary>
    /// The path without extension, relative to the output folder: "title", "title (trim 1m20s-2m45s)"
    /// or, for playlists, "playlist\001 - title".
    /// </summary>
    public static string For(DownloadRequest request, string? title, string? playlist, int? index)
    {
        var trimmed = request.TrimStart.HasValue || request.TrimEnd.HasValue;
        var name = Truncate(title, trimmed ? 140 : 150);
        if (trimmed)
            name += $" (trim {TrimTime(request.TrimStart ?? TimeSpan.Zero)}-{(request.TrimEnd is { } end ? TrimTime(end) : "end")})";
        if (!request.WholePlaylist)
            return Sanitize(name);

        if (index is { } i)
            name = i.ToString("000", CultureInfo.InvariantCulture) + " - " + name;
        var folder = Sanitize(Truncate(playlist, 80));
        // Windows drops a final dot or space from folder names.
        if (folder[^1] is '.' or ' ')
            folder = folder[..^1] + "#";
        return Path.Combine(folder, Sanitize(name));
    }

    /// <summary>True for a name as <see cref="For"/> gives it: a file, or a file in one folder.</summary>
    internal static bool IsName(string name) =>
        name.Split(Path.DirectorySeparatorChar) is { Length: 1 or 2 } parts && parts.All(p => p == Sanitize(p));

    /// <summary>
    /// Moves a file to <paramref name="folder"/> as name.ext, or as "name (2).ext", "name (3).ext"…
    /// when that is taken. Returns the final path.
    /// <para>
    /// The final name only ever appears with the whole file behind it, and never replaces another:
    /// it comes from a rename that fails if the name was taken meanwhile. For another drive the file
    /// is first copied there as <paramref name="provisional"/>; closing Mura stops that copy, and
    /// the original stays where it was.
    /// </para>
    /// </summary>
    public static string MoveToFreeName(string source, string folder, string name, string provisional, CancellationToken closing)
    {
        var target = TargetPath(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var extension = Path.GetExtension(source);
        var ready = source;
        try
        {
            for (var copy = 1; ; copy++)
            {
                var path = target + (copy == 1 ? "" : $" ({copy})") + extension;
                if (Path.Exists(path))
                    continue;

                var error = Rename(ready, path);
                if (error == ERROR_NOT_SAME_DEVICE && ready == source)
                {
                    ready = ProvisionalPath(folder, name, provisional);
                    CopyWhole(source, ready, closing);
                    error = Rename(ready, path);
                }
                if (error == 0)
                {
                    if (ready != source)
                        DeleteQuietly(source);
                    return path;
                }
                // Taken between the check and the rename: try the next name.
                if (error is not (ERROR_FILE_EXISTS or ERROR_ALREADY_EXISTS))
                    throw ToException(error);
            }
        }
        catch
        {
            if (ready != source)
                DeleteQuietly(ready);
            throw;
        }
    }

    internal static string ProvisionalPath(string folder, string name, string provisional) =>
        Path.Combine(Path.GetDirectoryName(TargetPath(folder, name))!, provisional);

    private static string TargetPath(string folder, string name)
    {
        var root = Path.GetFullPath(folder);
        var target = Path.GetFullPath(Path.Combine(root, name));
        var inside = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return target.StartsWith(inside, StringComparison.OrdinalIgnoreCase)
            ? target
            : throw new IOException("The file name leads outside the download folder.");
    }

    /// <summary>Copies a file and makes sure that all of it is on the other drive.</summary>
    internal static void CopyWhole(string source, string copy, CancellationToken closing)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using (var output = new FileStream(copy, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[1 << 20];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                closing.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
            output.Flush(flushToDisk: true);
        }
        closing.ThrowIfCancellationRequested();
        if (new FileInfo(copy).Length != input.Length)
            throw new IOException("The copy in the download folder is not complete.");
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); } catch { /* deleted with the private folder, or by the next session */ }
    }

    internal static bool IsDiskFull(Exception ex) => (ex.HResult & 0xFFFF) is ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL;

    private const int ERROR_FILE_NOT_FOUND = 2, ERROR_PATH_NOT_FOUND = 3, ERROR_ACCESS_DENIED = 5, ERROR_NOT_SAME_DEVICE = 17,
        ERROR_SHARING_VIOLATION = 32, ERROR_HANDLE_DISK_FULL = 39, ERROR_FILE_EXISTS = 80, ERROR_DISK_FULL = 112, ERROR_ALREADY_EXISTS = 183;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool MoveFileExW(string from, string to, int flags);

    /// <summary>File.Move would copy to another drive under the final name; this only renames. Returns the Windows error.</summary>
    private static int Rename(string from, string to) =>
        MoveFileExW(LongPath(from), LongPath(to), 0) ? 0 : Marshal.GetLastPInvokeError();

    private static string LongPath(string path)
    {
        path = Path.GetFullPath(path);
        return path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\") ? path
            : path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    private static IOException ToException(int error) => new(error switch
    {
        ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND => "The file or folder was not found.",
        ERROR_ACCESS_DENIED => "Access is denied.",
        ERROR_SHARING_VIOLATION => "The file is open in another program.",
        ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL => "There is not enough space on the disk.",
        _ => new Win32Exception(error).Message,
    }, unchecked((int)0x80070000) | error);

    /// <summary>Same replacements as yt-dlp's --windows-filenames: look-alike characters for the forbidden ones.</summary>
    internal static string Sanitize(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (var c in name.ReplaceLineEndings(" "))
        {
            if (c == '/')
                result.Append('\u29F8');
            else if (c == '\\')
                result.Append('\u29F9');
            else if ("\"*:<>?|".Contains(c))
                result.Append((char)(c + 0xFEE0));
            else if (!char.IsControl(c))
                result.Append(c);
        }

        var text = result.ToString().Trim();
        if (text.Length == 0)
            return "_";
        // "..", and device names such as "NUL", which older Windows reserves with any extension.
        var stem = text.Split('.')[0].TrimEnd().ToUpperInvariant();
        var reserved = stem is "" or "CON" or "PRN" or "AUX" or "NUL" ||
                       stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]);
        return reserved ? "_" + text : text;
    }

    /// <summary>At most this many UTF-8 bytes, without cutting a character in half.</summary>
    private static string Truncate(string? text, int maxBytes)
    {
        text = string.IsNullOrWhiteSpace(text) ? "Untitled" : text;
        var bytes = 0;
        var result = new StringBuilder();
        // Half an emoji becomes U+FFFD.
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
                break;
            result.Append(rune);
        }
        return result.ToString();
    }

    /// <summary>"45s", "1m20s", "1h02m03.5s": a colon can't go in a file name.</summary>
    private static string TrimTime(TimeSpan t)
    {
        var hours = (long)t.TotalHours;
        var seconds = (t.Seconds + t.Milliseconds / 1000d).ToString(t.TotalMinutes >= 1 ? "00.###" : "0.###", CultureInfo.InvariantCulture) + "s";
        return hours > 0 ? $"{hours}h{t.Minutes:00}m{seconds}"
            : t.Minutes > 0 ? $"{t.Minutes}m{seconds}"
            : seconds;
    }
}
