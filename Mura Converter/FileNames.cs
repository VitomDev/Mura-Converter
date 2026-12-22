using System.Globalization;
using System.IO;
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

    /// <summary>
    /// Moves a file to <paramref name="folder"/> as name.ext, or as "name (2).ext", "name (3).ext"…
    /// when that is taken. The move itself fails if the name was taken meanwhile, so two downloads
    /// ending at once cannot replace each other's file. Returns the final path.
    /// </summary>
    public static string MoveToFreeName(string source, string folder, string name)
    {
        var root = Path.GetFullPath(folder);
        var target = Path.GetFullPath(Path.Combine(root, name));
        if (!target.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !(Path.EndsInDirectorySeparator(root) && target.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The file name leads outside the download folder.");

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var extension = Path.GetExtension(source);
        for (var copy = 1; ; copy++)
        {
            var path = target + (copy == 1 ? "" : $" ({copy})") + extension;
            if (Path.Exists(path))
                continue;
            try
            {
                File.Move(source, path, overwrite: false);
                return path;
            }
            catch (IOException) when (Path.Exists(path) && File.Exists(source))
            {
                // Taken between the check and the move: try the next name.
            }
        }
    }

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
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
                break;
            length += rune.Utf16SequenceLength;
        }
        return text[..length];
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
