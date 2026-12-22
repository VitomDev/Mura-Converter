using System.IO;

namespace Mura_Converter;

/// <summary>Command line passed to Mura (also used by the Explorer context menu).</summary>
internal sealed record LaunchArgs(string? Url, MediaKind? Kind, bool FromClipboard, string? Folder)
{
    /// <summary>Sent by the uninstaller: closes the running Mura, and never opens one.</summary>
    public const string Quit = "--quit";

    public static bool IsQuit(IReadOnlyList<string> args) =>
        args.Count == 1 && args[0].Trim().Equals(Quit, StringComparison.OrdinalIgnoreCase);

    // Accepted: [mp3|mp4] [url] [--clipboard] [--dir <folder>]
    public static LaunchArgs Parse(IReadOnlyList<string> args)
    {
        string? url = null, folder = null;
        MediaKind? kind = null;
        var clipboard = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].Trim();
            if (arg.Equals("mp3", StringComparison.OrdinalIgnoreCase)) kind = MediaKind.Audio;
            else if (arg.Equals("mp4", StringComparison.OrdinalIgnoreCase)) kind = MediaKind.Video;
            else if (arg.Equals("--clipboard", StringComparison.OrdinalIgnoreCase)) clipboard = true;
            else if (arg.Equals("--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count) folder = FullFolder(args[++i]);
            else if (YtDlpService.LooksLikeUrl(arg)) url = arg;
        }

        return new LaunchArgs(url, kind, clipboard, folder);
    }

    /// <summary>
    /// The same arguments with a full --dir path. A relative one means the current folder of the
    /// process that received it, so this goes before handing them to a Mura that is already open.
    /// </summary>
    public static string[] WithFullFolder(IReadOnlyList<string> args)
    {
        var result = args.ToArray();
        for (var i = 0; i + 1 < result.Length; i++)
        {
            if (!result[i].Trim().Equals("--dir", StringComparison.OrdinalIgnoreCase))
                continue;
            i++;
            result[i] = FullFolder(result[i]) ?? "";
        }
        return result;
    }

    private static string? FullFolder(string folder)
    {
        folder = folder.Trim();
        // Explorer writes --dir "C:\", where \" is read as a quote: put the backslash back.
        if (folder.EndsWith('"'))
            folder = folder.TrimEnd('"') + '\\';
        if (folder.Length == 0)
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    public bool IsQuickDownload => FromClipboard || (Url != null && Kind != null);
}
