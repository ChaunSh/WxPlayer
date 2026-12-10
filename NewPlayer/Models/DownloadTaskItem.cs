using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;

namespace NewPlayer.Models;

public enum DownloadTaskStatus
{
    Queued = 0,
    Downloading = 1,
    Tagging = 2,
    Completed = 3,
    Skipped = 4,
    Failed = 5,
    Canceled = 6
}

public sealed class DownloadTaskItem : INotifyPropertyChanged
{
    private DownloadTaskStatus _status = DownloadTaskStatus.Queued;
    private double _progressPercent;
    private long _bytesReceived;
    private long _totalBytes;
    private string _qualityLabel = string.Empty;
    private string _statusDetail = "等待下载...";
    private string _filePath = string.Empty;

    public string TaskId { get; set; } = Guid.NewGuid().ToString("N");
    public TrackItem Track { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore] public string Title => Track.Name;
    [JsonIgnore] public string Subtitle => Track.Subtitle;
    [JsonIgnore] public string CoverThumb => Track.CoverThumb;

    public DownloadTaskStatus Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(ActiveVisibility));
            OnPropertyChanged(nameof(ProgressBarVisibility));
            OnPropertyChanged(nameof(LocateVisibility));
            OnPropertyChanged(nameof(RetryVisibility));
            OnPropertyChanged(nameof(StatusBadgeText));
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            if (Math.Abs(_progressPercent - value) < 0.05) return;
            _progressPercent = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressText));
        }
    }

    public long BytesReceived
    {
        get => _bytesReceived;
        set
        {
            if (_bytesReceived == value) return;
            _bytesReceived = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressText));
        }
    }

    public long TotalBytes
    {
        get => _totalBytes;
        set
        {
            if (_totalBytes == value) return;
            _totalBytes = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProgressText));
        }
    }

    public string QualityLabel
    {
        get => _qualityLabel;
        set
        {
            if (_qualityLabel == value) return;
            _qualityLabel = value;
            OnPropertyChanged();
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        set
        {
            if (_statusDetail == value) return;
            _statusDetail = value;
            OnPropertyChanged();
        }
    }

    public string FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath == value) return;
            _filePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LocateVisibility));
        }
    }

    [JsonIgnore]
    public bool IsActive => Status is DownloadTaskStatus.Queued or DownloadTaskStatus.Downloading or DownloadTaskStatus.Tagging;

    [JsonIgnore]
    public Visibility ActiveVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility ProgressBarVisibility => Status is DownloadTaskStatus.Downloading or DownloadTaskStatus.Tagging
        ? Visibility.Visible
        : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility LocateVisibility => !string.IsNullOrWhiteSpace(FilePath) && Status is DownloadTaskStatus.Completed or DownloadTaskStatus.Skipped
        ? Visibility.Visible
        : Visibility.Collapsed;

    [JsonIgnore]
    public Visibility RetryVisibility => Status is DownloadTaskStatus.Failed or DownloadTaskStatus.Canceled
        ? Visibility.Visible
        : Visibility.Collapsed;

    [JsonIgnore]
    public string StatusBadgeText => Status switch
    {
        DownloadTaskStatus.Queued => "等待中",
        DownloadTaskStatus.Downloading => "下载中",
        DownloadTaskStatus.Tagging => "写入标签",
        DownloadTaskStatus.Completed => "已完成",
        DownloadTaskStatus.Skipped => "已跳过",
        DownloadTaskStatus.Failed => "失败",
        DownloadTaskStatus.Canceled => "已取消",
        _ => string.Empty
    };

    [JsonIgnore]
    public string ProgressText
    {
        get
        {
            if (TotalBytes > 0)
                return $"{ProgressPercent:F0}% · {FormatSize(BytesReceived)} / {FormatSize(TotalBytes)}";
            if (BytesReceived > 0)
                return FormatSize(BytesReceived);
            return string.Empty;
        }
    }

    [JsonIgnore]
    internal CancellationTokenSource? Cts { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
