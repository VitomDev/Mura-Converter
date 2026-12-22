using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Mura_Converter;

internal enum MediaKind
{
    Video,
    Audio
}

internal enum AudioFormat
{
    Mp3,
    M4a,
    Opus,
    Wav
}

internal enum VideoFormat
{
    Mp4,
    Mkv,
    Webm
}

internal sealed record QualityOption(int Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Everything needed to run one download, captured when it is queued.</summary>
internal sealed record DownloadRequest(
    string Url,
    MediaKind Kind,
    AudioFormat AudioFormat,
    VideoFormat VideoFormat,
    int Quality,
    bool WholePlaylist,
    TimeSpan? TrimStart,
    TimeSpan? TrimEnd,
    string OutputFolder,
    bool Subtitles = false,
    PreviewStream? CoverStream = null,
    double? CoverSeconds = null);

internal sealed record MediaInfo(
    string Title,
    string? Uploader,
    TimeSpan? Duration,
    string? ThumbnailUrl,
    bool IsPlaylist,
    int? PlaylistCount,
    string? PlaylistTitle,
    PreviewStream? Stream = null,
    PreviewStream? CoverStream = null,
    bool OnlyPlaylist = false);

/// <summary>What a download left: the last file, and for playlists how many items of the total were saved.</summary>
internal sealed record DownloadResult(string Path, int Saved, int Total, IReadOnlyList<string> Errors);

/// <summary>A low-resolution stream of a video, used to grab single frames for the trim preview.</summary>
internal sealed record PreviewStream(string Url, IReadOnlyDictionary<string, string> Headers);

internal sealed record DownloadProgress(string Stage, double? Percent, string? Detail, string? Title);

internal enum QueueState
{
    Pending,
    Running,
    Done,
    Failed,
    Canceled
}

internal sealed class QueueItem : INotifyPropertyChanged
{
    private string title;
    private string status = "Queued";
    private string? detail;
    private double percent;
    private bool isIndeterminate;
    private QueueState state = QueueState.Pending;
    private string? filePath;
    private string? error;

    public QueueItem(DownloadRequest request, string title)
    {
        Request = request;
        this.title = title;
    }

    public DownloadRequest Request { get; }
    public CancellationTokenSource Cancellation { get; private set; } = new();

    public string? TrimLabel => Request.TrimStart.HasValue || Request.TrimEnd.HasValue
        ? $"  ✂ {YtDlpService.FormatDuration(Request.TrimStart ?? TimeSpan.Zero)}–{(Request.TrimEnd is { } end ? YtDlpService.FormatDuration(end) : "end")}"
        : null;

    public string Title { get => title; set => Set(ref title, value); }
    public string Status { get => status; set => Set(ref status, value); }
    public string? Detail { get => detail; set => Set(ref detail, value); }
    public double Percent { get => percent; set => Set(ref percent, value); }
    public bool IsIndeterminate { get => isIndeterminate; set => Set(ref isIndeterminate, value); }
    /// <summary>The raw yt-dlp error, shown as a tooltip under the readable one.</summary>
    public string? Error { get => error; set => Set(ref error, value); }
    public string? FilePath { get => filePath; set { Set(ref filePath, value); OnChanged(nameof(CanShowFile)); } }

    public QueueState State
    {
        get => state;
        set
        {
            Set(ref state, value);
            OnChanged(nameof(IsActive));
            OnChanged(nameof(IsFinished));
            OnChanged(nameof(CanShowFile));
            OnChanged(nameof(CanRetry));
        }
    }

    /// <summary>Puts a failed or canceled download back in the queue, as it was when first added.</summary>
    public void Retry()
    {
        Cancellation.Dispose();
        Cancellation = new CancellationTokenSource();
        FilePath = null;
        Percent = 0;
        IsIndeterminate = false;
        Status = "Queued";
        Detail = null;
        Error = null;
        State = QueueState.Pending;
    }

    public bool IsActive => state is QueueState.Pending or QueueState.Running;
    public bool IsFinished => !IsActive;
    public bool CanShowFile => state == QueueState.Done && filePath != null;
    public bool CanRetry => state is QueueState.Failed or QueueState.Canceled;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        OnChanged(name);
    }

    private void OnChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
