using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class UserDetailPage : Page
{
    public UserDetailPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = LoadProfileAsync();
    }

    private async Task LoadProfileAsync()
    {
        var cur = AppServices.Netease.CurrentUser;
        if (cur is null || !AppServices.Netease.IsLoggedIn)
        {
            LoadingRing.IsActive = false;
            return;
        }

        NicknameText.Text = cur.Nickname;
        if (!string.IsNullOrWhiteSpace(cur.AvatarUrl))
            UserAvatar.ProfilePicture = new BitmapImage(new Uri(cur.AvatarUrl + "?param=180y180"));

        LoadingRing.IsActive = true;
        try
        {
            var detailTask = AppServices.Netease.GetUserDetailAsync(cur.UserId);
            var plTask = AppServices.Netease.GetUserPlaylistsAsync();
            await Task.WhenAll(detailTask, plTask);

            var detail = detailTask.Result ?? cur;
            var sig = string.IsNullOrWhiteSpace(detail.Signature) ? string.Empty : $" · {detail.Signature}";
            StatsText.Text = detail.ListenSongs > 0
                ? $"累计听歌 {detail.ListenSongs} 首{sig}"
                : (string.IsNullOrWhiteSpace(detail.Signature) ? "网易云音乐账号已连接" : detail.Signature);

            var playlists = plTask.Result;
            OwnedPlaylistsRepeater.ItemsSource = playlists.Where(p => p.IsOwned).ToList();
            SubscribedPlaylistsRepeater.ItemsSource = playlists.Where(p => !p.IsOwned).ToList();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void PlaylistCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlaylistSummary pl })
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "playlist",
                Id = pl.Id,
                Title = pl.Name,
                CoverUrl = pl.CoverUrl,
                Subtitle = pl.Description
            });
        }
    }

    private async void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title = "退出登录",
            Content = "确认要退出当前网易云音乐账号吗？",
            PrimaryButtonText = "退出登录",
            CloseButtonText = "取消",
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            AppServices.Netease.Logout();
            App.MainWindowInstance?.ShowToast("已退出当前账号。");
            if (Frame.CanGoBack) Frame.GoBack();
            else Frame.Navigate(typeof(RecommendPage));
        }
    }
}
