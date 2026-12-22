using System.IO;
using System.Text.Json;

namespace Mura_Converter;

internal sealed class AppSettings
{
    internal static readonly string SettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuraConverter");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    // Where this was read from and will be saved.
    private string path = SettingsPath;
    // The file is there but could not be opened: saving would replace it with defaults.
    private bool unreadable;

    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Mura");

    public MediaKind Kind { get; set; } = MediaKind.Video;
    public AudioFormat AudioFormat { get; set; } = AudioFormat.Mp3;
    public VideoFormat VideoFormat { get; set; } = VideoFormat.Mp4;
    public int VideoHeight { get; set; } = 1080;
    public int AudioBitrate { get; set; } = 320;
    public bool Subtitles { get; set; }
    public bool HideDenoTip { get; set; }
    public DateTime LastUpdateCheck { get; set; } = DateTime.MinValue;

    public static AppSettings Load() => Load(SettingsPath);

    internal static AppSettings Load(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var settings = File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) : null;
                settings ??= new AppSettings();
                settings.path = path;
                return settings;
            }
            catch (JsonException)
            {
                // Corrupt or old-format settings: fall back to defaults, but keep a copy of them.
                return new AppSettings { path = path, unreadable = !TryKeepCopy(path) };
            }
            catch when (attempt < 4)
            {
                // Another program (an antivirus, a backup) may have it open for a moment.
                Thread.Sleep(50);
            }
            catch
            {
                return new AppSettings { path = path, unreadable = true };
            }
        }
    }

    private static bool TryKeepCopy(string path)
    {
        try
        {
            File.Copy(path, path + ".bad", overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Save()
    {
        if (unreadable)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Written aside and then swapped, so an interrupted save can't leave half a file.
            var temporary = path + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            // Settings are a convenience; never crash over them.
        }
    }
}
