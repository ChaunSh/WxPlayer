using System.Collections.Specialized;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class DownloadManagerPage : Page
{
    private bool _refreshPending;

    public DownloadManagerPage()
    {
        InitializeComponent();
        Loaded += DownloadManagerPage_Loaded;
        Unloaded += DownloadManagerPage_Unloaded;
    }

    private void DownloadManagerPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Download.Tasks.CollectionChanged += Tasks_CollectionChanged;
        AppServices.Download.ActiveCountChanged += OnActiveCountChanged;
        RefreshFilteredList();
    }

    private void DownloadManagerPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServices.Download.Tasks.CollectionChanged -= Tasks_CollectionChanged;
        AppServices.Download.ActiveCountChanged -= OnActiveCountChanged;
        DownloadsListView.ItemsSource = null;
    }

    private void Tasks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleRefresh();

    private void OnActiveCountChanged(int _) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (_refreshPending) return;
        _refreshPending = DispatcherQueue.TryEnqueue(() =>
        {
            _refreshPending = false;
            if (IsLoaded) RefreshFilteredList();
        });
    }

    private void FilterTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) RefreshFilteredList();
    }

    private void RefreshFilteredList()
    {
        var all = AppServices.Download.Tasks;
        int active = 0, done = 0, skipped = 0;
        foreach (var task in all)
        {
            if (task.IsActive) active++;
            else if (task.Status == DownloadTaskStatus.Completed) done++;
            else if (task.Status == DownloadTaskStatus.Skipped) skipped++;
        }

        SummaryText.Text = all.Count == 0
            ? string.Empty
            : $"进行中 {active} · 已完成 {done}" + (skipped > 0 ? $" · 已跳过 {skipped}" : string.Empty);
        CancelAllBtn.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (FilterTabs.SelectedItem == TabAll)
        {
            // Bind directly to ObservableCollection so live updates never recreate containers
            if (!ReferenceEquals(DownloadsListView.ItemsSource, AppServices.Download.Tasks))
                DownloadsListView.ItemsSource = AppServices.Download.Tasks;
            EmptyStatePanel.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        List<DownloadTaskItem> filtered;
        if (FilterTabs.SelectedItem == TabActive)
            filtered = all.Where(t => t.IsActive).ToList();
        else if (FilterTabs.SelectedItem == TabCompleted)
            filtered = all.Where(t => t.Status == DownloadTaskStatus.Completed).ToList();
        else
            filtered = all.Where(t => t.Status is DownloadTaskStatus.Skipped or DownloadTaskStatus.Failed or DownloadTaskStatus.Canceled).ToList();

        DownloadsListView.ItemsSource = filtered;
        EmptyStatePanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var dir = AppServices.Download.GetResolvedDownloadFolder();
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
        catch { }
    }

    private void DownloadSettingsBtn_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToSettings("download");

    private void CancelAllBtn_Click(object sender, RoutedEventArgs e) =>
        AppServices.Download.CancelAllActive();

    private void ClearFinishedBtn_Click(object sender, RoutedEventArgs e) =>
        AppServices.Download.ClearFinishedTasks();

    private void CancelTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
            AppServices.Download.CancelTask(item);
    }

    private void RetryTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
            AppServices.Download.RetryTask(item);
    }

    private void LocateFileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item } && !string.IsNullOrWhiteSpace(item.FilePath))
        {
            if (File.Exists(item.FilePath))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true }); }
                catch { }
            }
            else
            {
                App.MainWindowInstance?.ShowToast("文件不存在或已被移动。", InfoBarSeverity.Warning);
            }
        }
    }

    private void RemoveTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DownloadTaskItem item })
            AppServices.Download.RemoveTask(item);
    }
}
