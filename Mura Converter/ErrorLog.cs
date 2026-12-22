using System.IO;

namespace Mura_Converter;

/// <summary>Unexpected errors, written next to the settings.</summary>
internal static class ErrorLog
{
    private const long MaxSize = 256 * 1024;

    private static readonly string LogPath = Path.Combine(AppSettings.SettingsDir, "error.log");

    /// <summary>Returns the path of the log, or null if it could not be written.</summary>
    public static string? Write(object error) => Write(error, LogPath);

    internal static string? Write(object error, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (new FileInfo(path) is { Exists: true, Length: > MaxSize })
                File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {error}{Environment.NewLine}{Environment.NewLine}");
            return path;
        }
        catch
        {
            return null;
        }
    }
}
