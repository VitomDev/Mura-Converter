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

/// <summary>A finished file that could not be moved to the output folder, and why.</summary>
internal sealed record KeptFile(string Path, string Error, string Title)
{
    public string Detail => $"{YtDlpService.FriendlyError(Error)} The file is safe in {Path}. " +
        "Save it in another folder or discard it; if not, Mura will try again the next time it opens.";
}

/// <summary>
/// What a download left. Total does not count the items that were skipped because they were already there.
/// Note is something the user should know, such as what was left out.
/// </summary>
internal sealed record DownloadResult(string Path, int Saved, int Total, IReadOnlyList<string> Errors,
    int Skipped = 0, string? Note = null, IReadOnlyList<KeptFile>? KeptFiles = null, bool Canceled = false)
{
    public IReadOnlyList<KeptFile> Kept => KeptFiles ?? Array.Empty<KeptFile>();

    /// <summary>A single file that was saved is complete even if yt-dlp complained about something.</summary>
    public bool IsComplete(bool wholePlaylist) =>
        Saved >= Total && Note == null && Kept.Count == 0 && !Canceled && !(wholePlaylist && Errors.Count > 0);

    public string Status(bool wholePlaylist)
    {
        var status = Canceled ? Saved == 0 ? "Canceled" : $"Canceled · {Saved} already saved"
            : Kept.Count > 0 && Saved == 0 ? "Could not save it"
            : Saved < Total ? $"Saved {Saved} of {Total}"
            : !IsComplete(wholePlaylist) ? Saved == 0 ? "Some items failed" : $"Saved {Saved}, with errors"
            : Saved == 0 ? "✓ Nothing new"
            : "✓ Done";
        return Skipped > 0 ? $"{status} · {Skipped} already there" : status;
    }

    public string? Detail(bool wholePlaylist) =>
        Kept.Count > 0 ? Kept[^1].Detail
        : Note ?? (!IsComplete(wholePlaylist) && !Canceled ? Errors.Count > 0 ? YtDlpService.FriendlyError(Errors[0]) : null
        : wholePlaylist ? System.IO.Path.GetDirectoryName(Path)
        : System.IO.Path.GetFileName(Path));
}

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
    private string? keptPath;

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

    /// <summary>A finished file that is waiting for a folder where it can be saved.</summary>
    public string? KeptPath { get => keptPath; set { Set(ref keptPath, value); OnChanged(nameof(IsKept)); } }
    public bool IsKept => keptPath != null;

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
        KeptPath = null;
        Percent = 0;
        IsIndeterminate = false;
        Status = "Queued";
        Detail = null;
        Error = null;
        State = QueueState.Pending;
    }

    public void Fail(string detail, string error)
    {
        IsIndeterminate = false;
        Percent = 0;
        Status = "Error";
        Detail = detail;
        Error = error;
        State = QueueState.Failed;
    }

    public bool IsActive => state is QueueState.Pending or QueueState.Running;
    public bool IsFinished => !IsActive;
    public bool CanShowFile => IsFinished && filePath != null;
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
