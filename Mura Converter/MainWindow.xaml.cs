using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Mura_Converter;

public partial class MainWindow : Window
{
    private static readonly QualityOption[] VideoQualities =
    {
        new(0, "Best available"),
        new(2160, "4K (2160p)"),
        new(1440, "1440p"),
        new(1080, "1080p"),
        new(720, "720p"),
        new(480, "480p"),
        new(360, "360p"),
    };

    private static readonly QualityOption[] AudioQualities =
    {
        new(320, "320 kbps"),
        new(256, "256 kbps"),
        new(192, "192 kbps"),
        new(128, "128 kbps"),
    };

    private static readonly QualityOption[] LosslessQuality = { new(0, "Lossless") };

    private static readonly AudioFormat[] AudioFormats = Enum.GetValues<AudioFormat>();
    private static readonly VideoFormat[] VideoFormats = Enum.GetValues<VideoFormat>();

    private readonly AppSettings settings = AppSettings.Load();
    private readonly ObservableCollection<QueueItem> queue = new();
    // Created on the first notification: it is the only user of WinForms,
    // which would otherwise be loaded (~17 MB) for every session.
    private Notifier? notifierInstance;
    private Notifier notifier => notifierInstance ??= new Notifier(RestoreWindow);
    private Task? updateTask;
    private Task? cleanupTask;
    private Task? recoveryTask;
    private Task<List<Recovered>>? recoveryWork;
    private Task? runningDownload;
    // Stops moving files when Mura closes; the next session goes on with them.
    private readonly CancellationTokenSource closing = new();
    private bool processing;
    private bool quietMode;
    private bool endingSession;
    private bool loadingUi = true;
    private string? lastClipboardUrl;
    private CancellationTokenSource? previewCts;
    private (string Url, MediaInfo Info)? preview;

    internal MainWindow(LaunchArgs launch)
    {
        InitializeComponent();
        Theme.Apply(Resources);
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(ThemeHook);

        QueueList.ItemsSource = queue;
        VideoOption.IsChecked = settings.Kind == MediaKind.Video;
        AudioOption.IsChecked = settings.Kind == MediaKind.Audio;
        SubtitlesOption.IsChecked = settings.Subtitles;
        SubtitlesOption.ToolTip = SubtitlesTooltip();
        loadingUi = false;
        RefreshOptions();
        RefreshFolderLabel();
        RefreshQueuePanel();

        // Context-menu / command-line downloads run minimized and close by themselves when done.
        if (launch.IsQuickDownload)
        {
            quietMode = true;
            ShowActivated = false;
            WindowState = WindowState.Minimized;
        }

        Loaded += (_, _) =>
        {
            if (!quietMode)
                UrlBox.Focus();
            HandleLaunch(launch, fromOtherInstance: false);
        };

        // Nothing is downloading yet: clear what an earlier session left half-downloaded.
        cleanupTask = Task.Run(YtDlpService.CleanTemp);
        recoveryTask = RecoverDeliveriesAsync();

        // yt-dlp must track YouTube's changes; refresh it at most once a day, silently in the background.
        if (DateTime.Now - settings.LastUpdateCheck > TimeSpan.FromDays(1))
        {
            updateTask = Task.Run(async () =>
            {
                if (await YtDlpService.TryUpdateAsync())
                    Dispatcher.Invoke(() => { settings.LastUpdateCheck = DateTime.Now; settings.Save(); });
            });
        }
    }

    private MediaKind SelectedKind => AudioOption.IsChecked == true ? MediaKind.Audio : MediaKind.Video;

    private AudioFormat SelectedAudioFormat => settings.AudioFormat;
    private VideoFormat SelectedVideoFormat => settings.VideoFormat;

    // ---------- Launch arguments (command line, Explorer context menu, second instance) ----------

    internal void HandleLaunch(LaunchArgs launch, bool fromOtherInstance)
    {
        var url = launch.Url ?? (launch.FromClipboard ? ReadClipboardUrl(anyUrl: true) : null);

        if (launch.IsQuickDownload)
        {
            if (url == null)
            {
                notifier.Show("Mura Converter", "There is no link on the clipboard.", isError: true);
                if (quietMode && !processing)
                    _ = CloseSoonAsync();
                return;
            }

            lastClipboardUrl = url;
            Enqueue(BuildRequest(url, launch.Folder ?? settings.OutputFolder, wholePlaylist: false, null, null, launch.Kind), url);
            if (fromOtherInstance && !quietMode)
                notifier.Show("Added to the queue", url);
            else if (quietMode)
                notifier.Show("Downloading with Mura…", url);
            return;
        }

        if (url != null)
        {
            lastClipboardUrl = url;
            UrlBox.Text = url;
        }

        if (fromOtherInstance)
            RestoreWindow();
    }

    /// <summary>The uninstaller asked Mura to close: no questions, downloads are canceled.</summary>
    internal void Quit()
    {
        quietMode = true;
        Close();
    }

    /// <summary>Windows is shutting down: it does not wait, so everything stops now and nothing is asked.</summary>
    internal void EndSession()
    {
        endingSession = true;
        StopEverything();
    }

    private void StopEverything()
    {
        closing.Cancel();
        previewCts?.Cancel();
        foreach (var item in queue.Where(i => i.IsActive).ToList())
            item.Cancellation.Cancel();
    }

    private void RestoreWindow()
    {
        quietMode = false;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Normal)
            quietMode = false;
        else if (WindowState == WindowState.Minimized && !processing)
            TrimMemory();
    }

    // ---------- Clipboard, drag & drop ----------

    private void Window_Activated(object? sender, EventArgs e)
    {
        var text = ReadClipboardUrl(anyUrl: false);
        if (text == null || text == lastClipboardUrl || text == UrlBox.Text.Trim())
            return;

        lastClipboardUrl = text;
        UrlBox.Text = text;
        UrlBox.CaretIndex = text.Length;
    }

    private static string? ReadClipboardUrl(bool anyUrl)
    {
        try
        {
            var text = Clipboard.GetText().Trim();
            return anyUrl ? (YtDlpService.LooksLikeUrl(text) ? text : null)
                          : (YtDlpService.IsKnownSiteUrl(text) ? text : null);
        }
        catch
        {
            return null;
        }
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        var text = ReadClipboardUrl(anyUrl: true);
        if (text == null)
        {
            SetHint("The clipboard does not contain a link.");
            return;
        }

        lastClipboardUrl = text;
        UrlBox.Text = text;
        UrlBox.CaretIndex = text.Length;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.Text) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.Text) is string text && YtDlpService.LooksLikeUrl(text))
            UrlBox.Text = text.Trim();
    }

    private void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            AddCurrentToQueue();
    }

    // ---------- Preview ----------

    private async void UrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        previewCts?.Cancel();
        previewCts = null;
        SetHint(null);

        var url = UrlBox.Text.Trim();
        if (!YtDlpService.LooksLikeUrl(url))
        {
            preview = null;
            ResetFrames();
            PreviewCard.Visibility = Visibility.Collapsed;
            SetTrimDuration(null);
            return;
        }

        if (preview?.Url == url)
            return;

        var cts = new CancellationTokenSource();
        previewCts = cts;
        preview = null;
        ResetFrames();
        DenoTip.Visibility = Visibility.Collapsed;
        PreviewCard.Visibility = Visibility.Visible;
        PreviewTitle.Text = "Loading info…";
        PreviewMeta.Text = "";
        PreviewImage.Source = null;
        PlaylistOption.Visibility = Visibility.Collapsed;
        PlaylistOption.IsChecked = false;
        SetTrimDuration(null);

        try
        {
            await Task.Delay(350, cts.Token);
            var info = await YtDlpService.GetInfoAsync(url, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            preview = (url, info);
            DenoTip.Visibility = !settings.HideDenoTip && YtDlpService.IsYouTube(url) && !YtDlpService.HasDeno()
                ? Visibility.Visible
                : Visibility.Collapsed;
            SetTrimDuration(info.Duration);
            PreviewTitle.Text = info.Title;
            PreviewMeta.ToolTip = null;
            PreviewMeta.Text = string.Join("  ·  ", new[]
            {
                info.Uploader,
                info.Duration.HasValue ? YtDlpService.FormatDuration(info.Duration.Value) : null,
            }.Where(s => !string.IsNullOrEmpty(s)));

            if (info.IsPlaylist)
            {
                PlaylistOption.Content = YtDlpService.AllOption(url, info.PlaylistCount);
                PlaylistOption.Visibility = Visibility.Visible;
            }

            ShowThumbnail(info.ThumbnailUrl);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested)
                return;
            PreviewTitle.Text = "Could not read the link";
            PreviewMeta.Text = YtDlpService.FriendlyError(ex.Message);
            PreviewMeta.ToolTip = FirstLine(ex.Message);
        }
    }

    private void ShowThumbnail(string? url)
    {
        // The site chooses this address: only the web, never a file or a network share.
        if (!YtDlpService.LooksLikeUrl(url))
            return;

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(url!);
            image.DecodePixelWidth = 192;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            PreviewImage.Source = image;
        }
        catch
        {
            // The link works without its thumbnail.
        }
    }

    // ---------- Options ----------

    private void Kind_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingUi)
            return;
        settings.Kind = SelectedKind;
        settings.Save();
        RefreshOptions();
    }

    private void Format_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loadingUi || FormatSelector.SelectedIndex < 0)
            return;
        if (SelectedKind == MediaKind.Audio)
            settings.AudioFormat = AudioFormats[FormatSelector.SelectedIndex];
        else
            settings.VideoFormat = VideoFormats[FormatSelector.SelectedIndex];
        settings.Save();
        RefreshOptions();
    }

    private void Subtitles_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingUi)
            return;
        settings.Subtitles = SubtitlesOption.IsChecked == true;
        settings.Save();
    }

    private static string SubtitlesTooltip()
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        var language = culture.TwoLetterISOLanguageName is "en" or "iv" or ""
            ? "English"
            : $"{culture.Parent.NativeName} and English";
        return $"Adds {language} subtitles into the video when it has them (auto-generated if needed). Not for trimmed clips.";
    }

    private void RefreshOptions()
    {
        var isAudio = SelectedKind == MediaKind.Audio;
        SubtitlesOption.Visibility = isAudio ? Visibility.Collapsed : Visibility.Visible;
        CoverOption.Visibility = CoverAvailable ? Visibility.Visible : Visibility.Collapsed;
        RefreshCover();
        // The same selector lists audio or video containers depending on the chosen kind.
        var wasLoading = loadingUi;
        loadingUi = true;
        FormatSelector.ItemsSource = isAudio
            ? AudioFormats.Select(f => f.ToString().ToUpperInvariant()).ToArray()
            : VideoFormats.Select(f => f == VideoFormat.Webm ? "WebM" : f.ToString().ToUpperInvariant()).ToArray();
        FormatSelector.SelectedIndex = isAudio
            ? Array.IndexOf(AudioFormats, settings.AudioFormat)
            : Array.IndexOf(VideoFormats, settings.VideoFormat);
        FormatSelector.ToolTip = isAudio ? null : settings.VideoFormat switch
        {
            VideoFormat.Mkv => "Best quality available, no re-encoding",
            VideoFormat.Webm => "YouTube's native format, no re-encoding",
            _ => "Most compatible (H.264 + AAC)",
        };
        loadingUi = wasLoading;

        QualityOption[] options;
        int current;
        if (!isAudio)
        {
            options = VideoQualities;
            current = settings.VideoHeight;
            QualityLabel.Text = "Quality (max)";
        }
        else if (SelectedAudioFormat == AudioFormat.Wav)
        {
            options = LosslessQuality;
            current = 0;
            QualityLabel.Text = "Quality";
        }
        else
        {
            options = AudioQualities;
            current = settings.AudioBitrate;
            QualityLabel.Text = "Quality";
        }

        loadingUi = true;
        QualitySelector.ItemsSource = options;
        QualitySelector.SelectedItem = options.FirstOrDefault(o => o.Value == current) ?? options[0];
        QualitySelector.IsEnabled = options.Length > 1;
        loadingUi = false;
    }

    private void Quality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loadingUi || QualitySelector.SelectedItem is not QualityOption option || option.Value == 0 && SelectedKind == MediaKind.Audio)
            return;

        if (SelectedKind == MediaKind.Audio)
            settings.AudioBitrate = option.Value;
        else
            settings.VideoHeight = option.Value;
        settings.Save();
    }

    private void Trim_Changed(object sender, RoutedEventArgs e)
    {
        TrimPanel.Visibility = TrimOption.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshFrames();
    }

    private TimeSpan? trimDuration;

    /// <summary>Sizes the trim bar to the media length; without a known length only manual times are possible.</summary>
    private void SetTrimDuration(TimeSpan? duration)
    {
        trimDuration = duration;
        TrimSlider.IsEnabled = duration.HasValue;
        TrimSlider.SetMaximum(duration?.TotalSeconds ?? 1);
        CoverOption.IsEnabled = duration.HasValue;
        CoverSlider.SetMaximum(duration?.TotalSeconds ?? 1);
        // A third in is more telling than the first frame, which is often black.
        CoverSlider.SetRange(0, (duration?.TotalSeconds ?? 0) / 3);
        if (duration.HasValue)
        {
            TrimStartBox.Text = YtDlpService.FormatDuration(TimeSpan.Zero);
            TrimEndBox.Text = YtDlpService.FormatDuration(duration.Value);
        }
        UpdateTrimLength();
        RefreshFrames();
        RefreshCover();
    }

    private void TrimSlider_RangeChanged(object? sender, EventArgs e)
    {
        TrimStartBox.Text = YtDlpService.FormatDuration(TimeSpan.FromSeconds(TrimSlider.Start));
        TrimEndBox.Text = YtDlpService.FormatDuration(TimeSpan.FromSeconds(TrimSlider.End));
        UpdateTrimLength();
        RequestFrame(0, TrimSlider.Start);
        RequestFrame(1, TrimSlider.End);
        Scrub(TrimSlider);
    }

    // ---------- Video frames: trim preview, the handle bubble and the audio cover ----------

    // A small stream of the current link; frames are read from it one by one, nothing is downloaded.
    private string? frameUrl;
    private Task<PreviewStream?>? frameStream;
    private CancellationTokenSource? frameStreamCts;
    private readonly Dictionary<int, Task<BitmapSource?>> frames = new();
    private readonly CancellationTokenSource?[] frameCts = new CancellationTokenSource?[2];
    private readonly int[] shownFrame = { -1, -1 };
    private RangeSlider? scrubSlider;
    private int scrubWanted = -1;
    private bool scrubbing;
    private int shownCover = -1;
    private CancellationTokenSource? coverCts;

    private void ResetFrames()
    {
        frameStreamCts?.Cancel();
        frameStreamCts = null;
        frameStream = null;
        frameUrl = null;
        frames.Clear();
        for (var side = 0; side < 2; side++)
        {
            frameCts[side]?.Cancel();
            frameCts[side] = null;
            shownFrame[side] = -1;
        }
        coverCts?.Cancel();
        coverCts = null;
        shownCover = -1;
        scrubWanted = -1;
        StartFrame.Source = null;
        EndFrame.Source = null;
        CoverFrame.Source = null;
        StartFrameText.Text = "";
        EndFrameText.Text = "";
        CoverFrameText.Text = "";
        TrimFrames.Visibility = Visibility.Collapsed;
    }

    /// <summary>Starts reading frames of the previewed link. False while there is no link of known length.</summary>
    private bool EnsureFrameStream()
    {
        if (preview is not { } current || trimDuration == null)
            return false;

        if (frameUrl != current.Url)
        {
            ResetFrames();
            frameUrl = current.Url;
            frameStreamCts = new CancellationTokenSource();
            // Usually known from the preview already; otherwise ask yt-dlp for it.
            frameStream = current.Info.Stream is { } known
                ? Task.FromResult<PreviewStream?>(known)
                : YtDlpService.GetPreviewStreamAsync(current.Url, frameStreamCts.Token);
            _ = PrefetchFramesAsync(frameStreamCts.Token);
        }
        return true;
    }

    /// <summary>The last whole second that still has a frame (the very end often has none).</summary>
    private int ClampSecond(double seconds) =>
        (int)Math.Round(Math.Clamp(seconds, 0, Math.Max((trimDuration?.TotalSeconds ?? 0) - 1, 0)));

    /// <summary>The frame at a second, loaded once and shared by everything that shows it.</summary>
    private Task<BitmapSource?> FrameAt(int second)
    {
        if (!frames.TryGetValue(second, out var task))
        {
            task = LoadFrameAsync(frameStream, second, frameStreamCts?.Token ?? CancellationToken.None);
            frames[second] = task;
        }
        return task;
    }

    private static async Task<BitmapSource?> LoadFrameAsync(Task<PreviewStream?>? source, int second, CancellationToken token)
    {
        try
        {
            if (source == null || await source is not { } stream)
                return null;
            var bytes = await YtDlpService.GrabFrameAsync(stream, second, token);
            if (bytes == null)
                return null;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(bytes);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> HasNoVideoAsync() => frameStream is { } source && await source == null;

    private BitmapSource? NearestFrame(int second) => frames
        .Where(f => f.Value.IsCompletedSuccessfully && f.Value.Result != null)
        .OrderBy(f => Math.Abs(f.Key - second))
        .Select(f => f.Value.Result)
        .FirstOrDefault();

    /// <summary>A dozen frames spread over the video, so a moving handle has a close one to show at once.</summary>
    private async Task PrefetchFramesAsync(CancellationToken token)
    {
        try
        {
            // The frames at the handles go first.
            await Task.Delay(1500, token);
            var length = trimDuration?.TotalSeconds ?? 0;
            for (var i = 1; i <= 12 && !token.IsCancellationRequested; i++)
                await FrameAt(ClampSecond(length * i / 13));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void ShowFrame(Image image, TextBlock text, BitmapSource? bitmap)
    {
        image.Source = bitmap;
        image.Opacity = 1;
        text.Text = bitmap == null ? "No preview" : "";
    }

    /// <summary>While trimming a link of known length, shows the frames at both handles.</summary>
    private void RefreshFrames()
    {
        if (TrimOption.IsChecked != true || !EnsureFrameStream())
        {
            TrimFrames.Visibility = Visibility.Collapsed;
            return;
        }

        TrimFrames.Visibility = Visibility.Visible;
        RequestFrame(0, TrimSlider.Start);
        RequestFrame(1, TrimSlider.End);
    }

    /// <summary>Loads the frame for one handle (0 = start, 1 = end) once it stops moving.</summary>
    private async void RequestFrame(int side, double seconds)
    {
        if (frameStream == null || TrimFrames.Visibility != Visibility.Visible)
            return;

        var second = ClampSecond(seconds);
        if (shownFrame[side] == second)
            return;
        shownFrame[side] = second;

        var image = side == 0 ? StartFrame : EndFrame;
        var text = side == 0 ? StartFrameText : EndFrameText;
        frameCts[side]?.Cancel();
        var cts = new CancellationTokenSource();
        frameCts[side] = cts;

        if (frames.TryGetValue(second, out var known) && known.IsCompleted)
        {
            ShowFrame(image, text, known.Result);
            return;
        }

        image.Opacity = 0.35;
        text.Text = "Loading frame…";
        try
        {
            // While a handle is dragged, only the place where it stops is worth fetching.
            await Task.Delay(250, cts.Token);
            var bitmap = await FrameAt(second);
            if (cts.IsCancellationRequested)
                return;
            if (await HasNoVideoAsync())
            {
                // Audio-only link: nothing to show.
                TrimFrames.Visibility = Visibility.Collapsed;
                return;
            }
            ShowFrame(image, text, bitmap);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (frameCts[side] == cts)
                image.Opacity = 1;
        }
    }

    /// <summary>
    /// Keeps the bubble of a moving handle showing the frame under it: the nearest frame already
    /// loaded at once, then the exact one. One frame loads at a time, always for the latest position.
    /// </summary>
    private async void Scrub(RangeSlider slider)
    {
        if (frameStream == null)
            return;

        var second = ClampSecond(slider.ActiveValue);
        scrubSlider = slider;
        scrubWanted = second;
        slider.ShowFrame(NearestFrame(second));
        if (scrubbing)
            return;

        scrubbing = true;
        try
        {
            while (scrubWanted >= 0)
            {
                var want = scrubWanted;
                var bitmap = await FrameAt(want);
                if (scrubWanted == want)
                {
                    scrubSlider?.ShowFrame(bitmap);
                    scrubWanted = -1;
                }
                else if (scrubWanted >= 0)
                {
                    scrubSlider?.ShowFrame(NearestFrame(scrubWanted));
                }
            }
        }
        finally
        {
            scrubbing = false;
        }
    }

    // ---------- Audio cover from a video frame ----------

    private bool CoverAvailable => SelectedKind == MediaKind.Audio && SelectedAudioFormat is AudioFormat.Mp3 or AudioFormat.M4a;

    private void Cover_Changed(object sender, RoutedEventArgs e) => RefreshCover();

    private void RefreshCover()
    {
        if (CoverOption.IsChecked != true || !CoverAvailable || !EnsureFrameStream())
        {
            CoverPanel.Visibility = Visibility.Collapsed;
            return;
        }

        CoverPanel.Visibility = Visibility.Visible;
        RequestCover();
    }

    private void CoverSlider_RangeChanged(object? sender, EventArgs e)
    {
        Scrub(CoverSlider);
        RequestCover();
    }

    private async void RequestCover()
    {
        if (frameStream == null || CoverPanel.Visibility != Visibility.Visible)
            return;

        var second = ClampSecond(CoverSlider.End);
        CoverTimeText.Text = "Frame at " + YtDlpService.FormatDuration(TimeSpan.FromSeconds(second));
        if (shownCover == second)
            return;
        shownCover = second;

        coverCts?.Cancel();
        var cts = new CancellationTokenSource();
        coverCts = cts;
        CoverFrame.Opacity = 0.35;
        CoverFrameText.Text = CoverFrame.Source == null ? "Loading frame…" : "";
        try
        {
            await Task.Delay(150, cts.Token);
            var bitmap = await FrameAt(second);
            if (cts.IsCancellationRequested)
                return;
            if (await HasNoVideoAsync())
            {
                CoverFrame.Source = null;
                CoverFrameText.Text = "This link has no video";
                return;
            }
            ShowFrame(CoverFrame, CoverFrameText, bitmap);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (coverCts == cts)
                CoverFrame.Opacity = 1;
        }
    }

    // ---------- Deno ----------

    private void DenoInstall_Click(object sender, RoutedEventArgs e)
    {
        DenoTip.Visibility = Visibility.Collapsed;
        try
        {
            // A visible console, so winget's progress and prompts are on screen. Mura reads the
            // updated PATH for every download, so Deno works without restarting it.
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/k winget install --id DenoLand.Deno --exact --source winget && echo. && echo Deno is installed: you can close this window.")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            Process.Start(new ProcessStartInfo("https://docs.deno.com/runtime/getting_started/installation/") { UseShellExecute = true });
        }
    }

    private void DenoHide_Click(object sender, RoutedEventArgs e)
    {
        settings.HideDenoTip = true;
        settings.Save();
        DenoTip.Visibility = Visibility.Collapsed;
    }

    private void TrimBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TrimBox_Commit(sender, e);
            e.Handled = true;
        }
    }

    private void TrimBox_Commit(object sender, RoutedEventArgs e)
    {
        if (!YtDlpService.TryParseTime(TrimStartBox.Text, out var start) || !YtDlpService.TryParseTime(TrimEndBox.Text, out var end))
        {
            SetHint("Invalid time. Use, for example, 1:20 or 1:02:30.");
            return;
        }
        SetHint(null);

        if (trimDuration.HasValue)
        {
            var max = trimDuration.Value.TotalSeconds;
            var s = Math.Min(start?.TotalSeconds ?? 0, max);
            var en = Math.Min(end?.TotalSeconds ?? max, max);
            // Keep the handle the user just typed in and push the other one if they cross.
            if (s > en)
            {
                if (sender == TrimStartBox) en = s;
                else s = en;
            }
            TrimSlider.SetRange(s, en);
            TrimSlider_RangeChanged(null, EventArgs.Empty);
        }
        else
        {
            UpdateTrimLength();
        }
    }

    private void UpdateTrimLength()
    {
        if (YtDlpService.TryParseTime(TrimStartBox.Text, out var start) && YtDlpService.TryParseTime(TrimEndBox.Text, out var end)
            && (end ?? trimDuration) is { } stop && stop > (start ?? TimeSpan.Zero))
            TrimLengthText.Text = "Length: " + YtDlpService.FormatDuration(stop - (start ?? TimeSpan.Zero));
        else
            TrimLengthText.Text = "";
    }

    // ---------- Queue ----------

    private void Download_Click(object sender, RoutedEventArgs e) => AddCurrentToQueue();

    private void AddCurrentToQueue()
    {
        var url = UrlBox.Text.Trim();
        if (!YtDlpService.LooksLikeUrl(url))
        {
            SetHint("Paste a valid link.");
            SystemSounds.Hand.Play();
            return;
        }

        TimeSpan? start = null, end = null;
        if (TrimOption.IsChecked == true)
        {
            if (!YtDlpService.TryParseTime(TrimStartBox.Text, out start) || !YtDlpService.TryParseTime(TrimEndBox.Text, out end))
            {
                SetHint("Invalid time. Use, for example, 1:20 or 1:02:30.");
                return;
            }
            if (start.HasValue && end.HasValue && end <= start)
            {
                SetHint("The end of the trim must be after the start.");
                return;
            }
            // A range covering the whole media is no trim at all.
            if (start == TimeSpan.Zero)
                start = null;
            if (trimDuration.HasValue && end >= trimDuration - TimeSpan.FromSeconds(1))
                end = null;
        }

        var info = preview?.Url == url ? preview.Value.Info : null;
        var wholePlaylist = PlaylistOption.Visibility == Visibility.Visible && PlaylistOption.IsChecked == true;
        if (info is { OnlyPlaylist: true } && !wholePlaylist)
        {
            SetHint($"This link {(YtDlpService.HasPlaylist(url) ? "is a playlist" : "has several videos")}. Tick “{YtDlpService.AllOption(url, null)}” to download them.");
            return;
        }
        var title = wholePlaylist ? info?.PlaylistTitle ?? info?.Title : info?.Title;

        var request = BuildRequest(url, settings.OutputFolder, wholePlaylist, start, end);
        if (CoverOption.IsChecked == true && CoverAvailable && !wholePlaylist)
        {
            // The cover is taken from a sharper stream than the 360p preview, when there is one.
            var coverStream = info?.CoverStream ?? (frameStream is { IsCompletedSuccessfully: true } f ? f.Result : null);
            if (coverStream != null)
                request = request with { CoverStream = coverStream, CoverSeconds = ClampSecond(CoverSlider.End) };
        }
        Enqueue(request, title ?? url);

        // Ready for the next link.
        lastClipboardUrl = url;
        UrlBox.Clear();
        TrimOption.IsChecked = false;
        CoverOption.IsChecked = false;
        TrimStartBox.Clear();
        TrimEndBox.Clear();
        UrlBox.Focus();
    }

    private DownloadRequest BuildRequest(
        string url, string folder, bool wholePlaylist, TimeSpan? start, TimeSpan? end, MediaKind? kindOverride = null)
    {
        // "mp3"/"mp4" on the command line only affect that download, not the saved choice.
        var kind = kindOverride ?? SelectedKind;
        var audioFormat = kindOverride == MediaKind.Audio ? AudioFormat.Mp3 : SelectedAudioFormat;
        var videoFormat = kindOverride == MediaKind.Video ? VideoFormat.Mp4 : SelectedVideoFormat;
        var quality = kind == MediaKind.Audio ? settings.AudioBitrate : settings.VideoHeight;
        return new DownloadRequest(url, kind, audioFormat, videoFormat, quality, wholePlaylist, start, end, folder, settings.Subtitles);
    }

    private void Enqueue(DownloadRequest request, string title)
    {
        queue.Add(new QueueItem(request, title));
        RefreshQueuePanel();
        _ = ProcessQueueAsync();
    }

    private async Task ProcessQueueAsync()
    {
        if (processing)
            return;
        processing = true;

        try
        {
            // Don't race the self-update replacing yt-dlp.exe. If it fails, the current one still works.
            if (updateTask is { IsCompleted: false })
            {
                SetHint("Updating the download engine…");
                await LogErrorsAsync(updateTask);
                SetHint(null);
            }

            if (cleanupTask != null)
                await LogErrorsAsync(cleanupTask);

            do
            {
                while (queue.FirstOrDefault(i => i.State == QueueState.Pending) is { } next)
                {
                    try
                    {
                        await RunItemAsync(next);
                    }
                    catch (Exception ex)
                    {
                        // One item must not stop the others.
                        ErrorLog.Write(ex);
                        if (next.IsActive)
                            next.Fail("Unexpected error: " + FirstLine(ex.Message), ex.Message);
                    }
                }

                // The queue is empty: partial files of canceled or failed downloads are no longer needed.
                await LogErrorsAsync(Task.Run(YtDlpService.CleanTemp));
            }
            // A link added while cleaning would otherwise wait for the next one.
            while (queue.Any(i => i.State == QueueState.Pending));
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            SetHint("The queue stopped: " + FirstLine(ex.Message) + " Use Retry, or add another link, to go on.");
        }
        finally
        {
            processing = false;
        }

        if (quietMode)
            _ = CloseSoonAsync();
    }

    private static async Task LogErrorsAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
        }
    }

    /// <summary>Downloads that were finished when Mura closed, or whose drive was missing.</summary>
    private async Task RecoverDeliveriesAsync()
    {
        try
        {
            recoveryWork = Task.Run(() => YtDlpService.RecoverDeliveries(closing.Token));
            foreach (var file in await recoveryWork)
            {
                if (file.Error != null)
                {
                    AddKept(new KeptFile(file.Path, file.Error, file.Title), file.Folder);
                    Announce("A download is still not saved", $"{file.Title}\n{YtDlpService.FriendlyError(file.Error)}", isError: true);
                    continue;
                }
                queue.Add(new QueueItem(RequestFor(file.Folder), file.Title)
                {
                    FilePath = file.Path,
                    State = QueueState.Done,
                    Status = "✓ Saved now, it was pending",
                    Detail = Path.GetFileName(file.Path),
                });
                RefreshQueuePanel();
                Announce("✓ A pending download was saved", file.Path);
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
        }
    }

    // For items of the list that are not a download.
    private static DownloadRequest RequestFor(string folder) => new("", MediaKind.Video, default, default, 0, false, null, null, folder);

    /// <summary>Shows a finished file that is still in the private folder. Without a folder it is a whole list that can't be read.</summary>
    private void AddKept(KeptFile file, string folder)
    {
        var item = new QueueItem(RequestFor(folder), file.Title) { State = QueueState.Done };
        if (folder.Length > 0)
        {
            ShowKept(item, file);
        }
        else
        {
            item.FilePath = file.Path;
            item.Status = "Still not saved";
            item.Detail = item.Error = $"{file.Error} Its files were not touched: they are in {file.Path}.";
        }
        queue.Add(item);
        RefreshQueuePanel();
    }

    private static void ShowKept(QueueItem item, KeptFile file)
    {
        item.FilePath = item.KeptPath = file.Path;
        item.Status = "Not saved yet";
        item.Detail = item.Error = file.Detail;
    }

    private async void QueueItemSave_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not QueueItem { KeptPath: { } path } item)
            return;
        var dialog = new OpenFolderDialog { Title = "Folder for this download" };
        if (dialog.ShowDialog(this) != true)
            return;

        // Its buttons are out of the way meanwhile.
        item.KeptPath = null;
        item.FilePath = null;
        item.Status = "Saving…";
        item.Detail = null;
        try
        {
            var saved = await Task.Run(() => Deliveries.SendTo(path, dialog.FolderName, closing.Token));
            item.FilePath = saved;
            item.Status = "✓ Saved";
            item.Detail = Path.GetFileName(saved);
            item.Error = null;
        }
        catch (OperationCanceledException)
        {
            // Mura is closing.
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            ShowKept(item, new KeptFile(path, ex.Message, item.Title));
        }
    }

    private async void QueueItemDiscard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not QueueItem { KeptPath: { } path } item ||
            MessageBox.Show(this, $"Delete “{item.Title}”? It is only in Mura's private folder, and it can't be recovered.",
                "Mura Converter", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            await Task.Run(() => Deliveries.Discard(path));
            queue.Remove(item);
            RefreshQueuePanel();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            SetHint("Could not discard it: " + FirstLine(ex.Message));
        }
    }

    /// <summary>Tells the end of a download. Failing at that does not change how the download went.</summary>
    private void Announce(string heading, string text, bool isError = false)
    {
        try
        {
            if (!IsActive)
                notifier.Show(heading, text, isError);
            (isError ? SystemSounds.Hand : SystemSounds.Asterisk).Play();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
        }
    }

    private async Task RunItemAsync(QueueItem item)
    {
        item.State = QueueState.Running;
        item.Status = "Preparing…";
        item.IsIndeterminate = true;

        var progress = new Progress<DownloadProgress>(p =>
        {
            if (item.State != QueueState.Running)
                return;
            if (!string.IsNullOrEmpty(p.Title) && !item.Request.WholePlaylist)
                item.Title = p.Title;
            item.IsIndeterminate = p.Percent == null;
            if (p.Percent.HasValue)
                item.Percent = p.Percent.Value;
            item.Status = p.Percent.HasValue ? $"{p.Stage}  {p.Percent.Value:0}%" : p.Stage + "…";
            item.Detail = item.Request.WholePlaylist ? p.Title : p.Detail;
        });

        try
        {
            var download = YtDlpService.DownloadAsync(item.Request, progress, item.Cancellation.Token, closing.Token);
            runningDownload = download;
            var result = await download;
            var whole = item.Request.WholePlaylist;
            var complete = result.IsComplete(whole);
            item.FilePath = result.Path;
            item.State = result.Canceled ? QueueState.Canceled : QueueState.Done;
            item.IsIndeterminate = false;
            item.Percent = 100;
            item.Status = result.Status(whole);
            item.Detail = result.Detail(whole);
            // The whole text is in the tooltip, as the line may be cut.
            item.Error = complete ? null
                : string.Join('\n', new[] { item.Detail }.Concat(result.Errors.Take(10).Select(FirstLine)).Where(t => !string.IsNullOrEmpty(t)).Distinct());
            // The files that could not be saved get their own buttons.
            if (result.Kept.Count == 1 && result.Saved == 0)
                item.KeptPath = result.Kept[0].Path;
            else
                foreach (var file in result.Kept)
                    AddKept(file, item.Request.OutputFolder);

            if (result.Canceled)
                return;
            if (complete)
                Announce("✓ Download complete", whole ? $"{item.Title}\n{item.Status}" : Path.GetFileName(result.Path));
            else
                Announce("Download incomplete", $"{item.Title}\n{item.Status}. {item.Detail}", isError: true);
        }
        catch (OperationCanceledException)
        {
            item.State = QueueState.Canceled;
            item.IsIndeterminate = false;
            item.Percent = 0;
            item.Status = "Canceled";
            item.Detail = null;
        }
        catch (Exception ex)
        {
            // yt-dlp's own errors are expected; anything else is worth a trace.
            if (ex is not InvalidOperationException)
                ErrorLog.Write(ex);
            item.Fail(YtDlpService.FriendlyError(ex.Message), FirstLine(ex.Message));
            Announce("Download failed", $"{item.Title}\n{item.Detail}", isError: true);
        }
    }

    private void QueueItemAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not QueueItem item)
            return;

        if (item.State == QueueState.Running)
        {
            item.Cancellation.Cancel();
        }
        else if (item.State == QueueState.Pending)
        {
            item.State = QueueState.Canceled;
            queue.Remove(item);
        }
        else
        {
            queue.Remove(item);
        }

        RefreshQueuePanel();
    }

    private void QueueItemRetry_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not QueueItem { CanRetry: true } item)
            return;

        item.Retry();
        _ = ProcessQueueAsync();
    }

    private void QueueItemShow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not QueueItem { FilePath: { } path } || !Path.Exists(path))
            return;
        try
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex)
        {
            SetHint("Could not open the folder: " + FirstLine(ex.Message));
        }
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in queue.Where(i => i.IsFinished).ToList())
            queue.Remove(item);
        RefreshQueuePanel();
    }

    private void RefreshQueuePanel()
    {
        QueuePanel.Visibility = queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Visibility = queue.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task CloseSoonAsync()
    {
        // Leave time for the last notification, unless the user opened the window meanwhile.
        await Task.Delay(TimeSpan.FromSeconds(6));
        if (recoveryTask != null)
            await recoveryTask;
        if (quietMode && !processing && WindowState == WindowState.Minimized)
            Close();
    }

    // ---------- Output folder ----------

    private void RefreshFolderLabel()
    {
        FolderText.Text = settings.OutputFolder;
        FolderText.ToolTip = settings.OutputFolder;
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Download folder",
            InitialDirectory = Directory.Exists(settings.OutputFolder) ? settings.OutputFolder : null,
        };

        if (dialog.ShowDialog(this) == true)
        {
            settings.OutputFolder = dialog.FolderName;
            settings.Save();
            RefreshFolderLabel();
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(settings.OutputFolder);
            Process.Start("explorer.exe", $"\"{settings.OutputFolder}\"");
        }
        catch (Exception ex)
        {
            // E.g. a folder on a drive that is not connected.
            SetHint("Could not open the folder: " + FirstLine(ex.Message));
        }
    }

    // ---------- Window chrome ----------

    private const int WM_SETTINGCHANGE = 0x001A;

    // Light/dark mode can change while Mura is open.
    private IntPtr ThemeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SETTINGCHANGE && System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
            Theme.Apply(Resources);
        return IntPtr.Zero;
    }

    private void SetHint(string? text)
    {
        HintText.Text = text ?? "";
        HintText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? text;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var active = queue.Count(i => i.IsActive);
        if (active > 0 && !quietMode && !endingSession &&
            MessageBox.Show(this, $"{active} download(s) in progress or queued. Close and cancel them?",
                "Mura Converter", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        StopEverything();
        // A moment to stop yt-dlp and leave no half copies. If it takes longer nothing is lost: a file
        // only gets its final name when it is whole, and the next session delivers what is pending.
        try
        {
            Task.WaitAll(new[] { runningDownload, recoveryWork }.OfType<Task>().ToArray(), endingSession ? 1500 : 3000);
        }
        catch (AggregateException)
        {
            // Canceled, as asked.
        }
        notifierInstance?.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

    // Minimized and idle: give memory back to Windows, which reloads pages on demand.
    private void TrimMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);
    }
}
