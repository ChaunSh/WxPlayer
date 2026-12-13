using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Controls;

/// <summary>
/// Per-ListView multi-selection controller supporting number-click entry, Shift range selection,
/// Ctrl toggle selection, and batch playlist operations.
/// </summary>
internal sealed class TrackSelectionController
{
    private static readonly ConditionalWeakTable<ListView, TrackSelectionController> Controllers = new();

    private readonly HashSet<TrackItem> _selected = [];
    private int _anchorIndex = -1;

    public string? OwnedPlaylistId { get; set; }
    public Func<Task>? OnTracksRemoved { get; set; }
    public Func<TrackItem, Task>? OnCloudTrackDelete { get; set; }
    public Func<PlaybackSourceInfo?>? SourceProvider { get; set; }

    public event Action? SelectionChanged;

    public bool IsSelecting => _selected.Count > 0;
    public int SelectedCount => _selected.Count;

    public static TrackSelectionController GetOrCreate(ListView list) =>
        Controllers.GetValue(list, _ => new TrackSelectionController());

    public static TrackSelectionController? TryGet(ListView? list) =>
        list is not null && Controllers.TryGetValue(list, out var ctrl) ? ctrl : null;

    public bool IsSelected(TrackItem? track) => track is not null && _selected.Contains(track);

    public List<TrackItem> GetSelectedInOrder(IList<TrackItem> allTracks) =>
        allTracks.Where(t => _selected.Contains(t)).ToList();

    public void Clear()
    {
        if (_selected.Count == 0) return;
        _selected.Clear();
        _anchorIndex = -1;
        SelectionChanged?.Invoke();
    }

    public void SelectAll(IList<TrackItem> allTracks)
    {
        _selected.Clear();
        foreach (var t in allTracks) _selected.Add(t);
        _anchorIndex = allTracks.Count > 0 ? 0 : -1;
        SelectionChanged?.Invoke();
    }

    public void HandleClick(TrackItem track, IList<TrackItem> allTracks, bool isShift, bool isCtrl)
    {
        int idx = allTracks.IndexOf(track);
        if (idx < 0) return;

        if (isShift && _anchorIndex >= 0 && _anchorIndex < allTracks.Count)
        {
            if (!isCtrl) _selected.Clear();
            int start = Math.Min(_anchorIndex, idx);
            int end = Math.Max(_anchorIndex, idx);
            for (int i = start; i <= end; i++)
                _selected.Add(allTracks[i]);
        }
        else if (isCtrl || _selected.Count > 0)
        {
            if (!_selected.Add(track))
                _selected.Remove(track);
            _anchorIndex = _selected.Count > 0 ? idx : -1;
        }
        else
        {
            _selected.Add(track);
            _anchorIndex = idx;
        }

        SelectionChanged?.Invoke();
    }

    public static async Task ShowBulkAddToPlaylistDialogAsync(
        XamlRoot xamlRoot,
        IReadOnlyList<TrackItem> tracks,
        string sourceTitle,
        bool requireSecondConfirm)
    {
        if (!AppServices.Netease.IsLoggedIn)
        {
            App.MainWindowInstance?.ShowToast("请先登录网易云账号后再操作歌单。", InfoBarSeverity.Warning);
            return;
        }

        var validIds = tracks.Where(t => !string.IsNullOrWhiteSpace(t.Id)).Select(t => t.Id).Distinct().ToList();
        if (validIds.Count == 0)
        {
            App.MainWindowInstance?.ShowToast("当前列表没有可添加的歌曲。", InfoBarSeverity.Warning);
            return;
        }

        var ownedPlaylists = (await AppServices.Netease.GetUserPlaylistsAsync())
            .Where(p => p.IsOwned)
            .ToList();

        var rbExisting = new RadioButton { Content = "添加到现有歌单", IsChecked = ownedPlaylists.Count > 0, IsEnabled = ownedPlaylists.Count > 0 };
        var existingCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "选择目标歌单",
            ItemsSource = ownedPlaylists,
            DisplayMemberPath = nameof(PlaylistSummary.Name),
            SelectedIndex = ownedPlaylists.Count > 0 ? 0 : -1,
            IsEnabled = ownedPlaylists.Count > 0
        };

        var rbNew = new RadioButton { Content = "新建歌单并加入", IsChecked = ownedPlaylists.Count == 0, Margin = new Thickness(0, 8, 0, 0) };
        var newNameBox = new TextBox
        {
            PlaceholderText = "输入新歌单名称",
            Text = sourceTitle,
            IsEnabled = ownedPlaylists.Count == 0
        };
        var privateCheck = new CheckBox
        {
            Content = "设为私密歌单（不勾选则为公开歌单）",
            IsChecked = false,
            IsEnabled = ownedPlaylists.Count == 0
        };

        rbExisting.Checked += (_, _) =>
        {
            existingCombo.IsEnabled = true;
            newNameBox.IsEnabled = false;
            privateCheck.IsEnabled = false;
        };
        rbNew.Checked += (_, _) =>
        {
            existingCombo.IsEnabled = false;
            newNameBox.IsEnabled = true;
            privateCheck.IsEnabled = true;
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = $"共 {validIds.Count} 首歌曲（来自：{sourceTitle}）",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(rbExisting);
        panel.Children.Add(existingCombo);
        panel.Children.Add(rbNew);
        panel.Children.Add(newNameBox);
        panel.Children.Add(privateCheck);

        var dlg = new ContentDialog
        {
            Title = "添加到歌单",
            Content = panel,
            PrimaryButtonText = requireSecondConfirm ? "下一步" : "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        bool createNew = rbNew.IsChecked == true;
        string targetName;
        string? targetId = null;
        bool isPrivate = privateCheck.IsChecked == true;

        if (createNew)
        {
            targetName = newNameBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(targetName))
            {
                App.MainWindowInstance?.ShowToast("请输入新歌单名称。", InfoBarSeverity.Warning);
                return;
            }
        }
        else
        {
            if (existingCombo.SelectedItem is not PlaylistSummary chosen)
            {
                App.MainWindowInstance?.ShowToast("请选择目标歌单。", InfoBarSeverity.Warning);
                return;
            }
            targetId = chosen.Id;
            targetName = chosen.Name;
        }

        if (requireSecondConfirm)
        {
            string confirmMsg = createNew
                ? $"确认新建{(isPrivate ? "私密" : "公开")}歌单「{targetName}」，并将「{sourceTitle}」的全部 {validIds.Count} 首歌曲加入其中吗？"
                : $"确认将「{sourceTitle}」的全部 {validIds.Count} 首歌曲添加到现有歌单「{targetName}」吗？";
            var confirmDlg = new ContentDialog
            {
                Title = "二次确认",
                Content = confirmMsg,
                PrimaryButtonText = "确认执行",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot
            };
            if (await confirmDlg.ShowAsync() != ContentDialogResult.Primary) return;
        }

        if (createNew)
        {
            var (created, newId, err) = await AppServices.Netease.CreatePlaylistWithIdAsync(targetName, isPrivate);
            if (!created || string.IsNullOrWhiteSpace(newId))
            {
                App.MainWindowInstance?.ShowToast(err ?? "创建歌单失败。", InfoBarSeverity.Error);
                return;
            }
            targetId = newId;
        }

        var (ok, addErr) = await AppServices.Netease.EditPlaylistTracksAsync(targetId!, validIds, isAdd: true);
        App.MainWindowInstance?.ShowToast(
            ok ? $"已将 {validIds.Count} 首歌曲添加到歌单「{targetName}」。" : (addErr ?? "添加到歌单失败。"),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    public static async Task ShowCreatePlaylistAndAddAsync(
        XamlRoot xamlRoot,
        IReadOnlyList<TrackItem> tracks,
        string defaultTitle = "")
    {
        if (!AppServices.Netease.IsLoggedIn)
        {
            App.MainWindowInstance?.ShowToast("请先登录网易云账号。", InfoBarSeverity.Warning);
            return;
        }
        var validIds = tracks.Where(t => !string.IsNullOrWhiteSpace(t.Id)).Select(t => t.Id).Distinct().ToList();
        if (validIds.Count == 0) return;

        var nameBox = new TextBox { PlaceholderText = "输入新歌单标题...", Text = defaultTitle };
        var privateCheck = new CheckBox { Content = "设为私密歌单（不勾选则为公开歌单）", Margin = new Thickness(0, 8, 0, 0) };
        var panel = new StackPanel { Spacing = 6, MinWidth = 320 };
        panel.Children.Add(new TextBlock { Text = $"将选中的 {validIds.Count} 首歌曲添加到新歌单：" });
        panel.Children.Add(nameBox);
        panel.Children.Add(privateCheck);

        var dlg = new ContentDialog
        {
            Title = "添加到新建歌单",
            Content = panel,
            PrimaryButtonText = "创建并添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(nameBox.Text)) return;

        string name = nameBox.Text.Trim();
        var (created, pid, err) = await AppServices.Netease.CreatePlaylistWithIdAsync(name, privateCheck.IsChecked == true);
        if (!created || string.IsNullOrWhiteSpace(pid))
        {
            App.MainWindowInstance?.ShowToast(err ?? "新建歌单失败。", InfoBarSeverity.Error);
            return;
        }
        var (ok, addErr) = await AppServices.Netease.EditPlaylistTracksAsync(pid, validIds, isAdd: true);
        App.MainWindowInstance?.ShowToast(
            ok ? $"已新建歌单「{name}」并添加 {validIds.Count} 首歌曲。" : (addErr ?? "添加歌曲失败。"),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }
}
