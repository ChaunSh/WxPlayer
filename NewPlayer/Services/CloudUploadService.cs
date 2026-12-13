using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace NewPlayer.Services;

public enum UploadState { Waiting, Transferring, Finalizing, Completed, Failed, Canceled }

public sealed class CloudUpload : ObservableObject
{
    private UploadState _state;
    private string _status = "等待上传";
    private double _percent;

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Status { get => _status; internal set => SetProperty(ref _status, value); }
    public double Percent { get => _percent; internal set => SetProperty(ref _percent, value); }
    public bool Active => State is UploadState.Waiting or UploadState.Transferring or UploadState.Finalizing;
    public Visibility CancelVisibility => State is UploadState.Waiting or UploadState.Transferring ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RetryVisibility => State is UploadState.Failed or UploadState.Canceled ? Visibility.Visible : Visibility.Collapsed;

    public UploadState State
    {
        get => _state;
        internal set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(CancelVisibility));
            OnPropertyChanged(nameof(RetryVisibility));
        }
    }

    public CloudUpload(string path) => Path = path;
}

/// <summary>A single session queue, owned by the UI dispatcher. Files are streamed serially.</summary>
public sealed class CloudUploadService
{
    private readonly NeteaseService _api;
    private CancellationTokenSource? _pending;
    private CloudUpload? _current;
    private string? _user;
    private bool _running;

    public ObservableCollection<CloudUpload> Tasks { get; } = [];
    public event Action? Changed;
    public event Action? CloudChanged;

    public CloudUploadService(NeteaseService api)
    {
        _api = api;
        _api.AuthStateChanged += CheckAccount;
        CheckAccount();
    }

    private void CheckAccount()
    {
        var next = _api.IsLoggedIn ? _api.CurrentUser?.UserId : null;
        if (_user == next) return;
        _user = next;
        _pending?.Cancel();
        Tasks.Clear();
        Changed?.Invoke();
    }

    public void Enqueue(IEnumerable<string> paths)
    {
        if (_user is null) return;
        var active = Tasks.Where(t => t.Active).Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
            if (!string.IsNullOrWhiteSpace(path) && active.Add(path))
                Tasks.Add(new CloudUpload(path));
        Changed?.Invoke();
        _ = RunAsync();
    }

    public void Cancel(CloudUpload item)
    {
        if (item.State is not (UploadState.Waiting or UploadState.Transferring)) return;
        item.State = UploadState.Canceled;
        item.Status = "已取消";
        if (_current == item) _pending?.Cancel();
        Changed?.Invoke();
    }

    public void Retry(CloudUpload item)
    {
        if (_user is null || item.Active || !Tasks.Contains(item)) return;
        if (Tasks.Any(t => t.Active && string.Equals(t.Path, item.Path, StringComparison.OrdinalIgnoreCase))) return;
        item.Percent = 0;
        item.Status = "等待上传";
        item.State = UploadState.Waiting;
        Changed?.Invoke();
        _ = RunAsync();
    }

    public void ClearFinished()
    {
        for (int i = Tasks.Count - 1; i >= 0; i--)
            if (!Tasks[i].Active) Tasks.RemoveAt(i);
        Changed?.Invoke();
    }

    public void Stop()
    {
        _user = null;
        _pending?.Cancel();
    }

    private async Task RunAsync()
    {
        if (_running) return;
        _running = true;
        try
        {
            while (_user is not null && Tasks.FirstOrDefault(t => t.State == UploadState.Waiting) is { } task)
            {
                using var cts = new CancellationTokenSource();
                _pending = cts;
                _current = task;
                task.State = UploadState.Transferring;
                var progress = new Progress<(long Sent, long Total)>(p =>
                {
                    if (cts.IsCancellationRequested || task.State != UploadState.Transferring) return;
                    task.Percent = 100d * p.Sent / Math.Max(1, p.Total);
                    task.Status = $"正在上传  {task.Percent:F0}%   ·   {p.Sent / 1048576d:F1} / {p.Total / 1048576d:F1} MB";
                });
                var result = await _api.UploadToCloudDiskAsync(task.Path, (status, finalizing) =>
                {
                    if (cts.IsCancellationRequested) return;
                    if (finalizing) task.State = UploadState.Finalizing;
                    task.Status = status;
                }, progress, cts.Token);
                if (cts.IsCancellationRequested) continue;
                task.State = result.Ok ? UploadState.Completed : UploadState.Failed;
                task.Status = result.Message;
                if (result.Ok) task.Percent = 100;
                Changed?.Invoke();
                if (result.Ok) CloudChanged?.Invoke();
            }
        }
        finally
        {
            _current = null;
            _pending = null;
            _running = false;
        }
    }
}
