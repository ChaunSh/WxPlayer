using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class UserDetailPage : Page
{
    public bool IsSelf { get; private set; }

    public UserDetailPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var id = e.Parameter as string ?? AppServices.Netease.CurrentUser?.UserId;
        IsSelf = id == AppServices.Netease.CurrentUser?.UserId;
        LogoutButton.Visibility = IsSelf ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(id)) _ = LoadProfileAsync(id);
    }

    private async Task LoadProfileAsync(string id)
    {
        LoadingRing.IsActive = true;
        try
        {
            var detailTask = AppServices.Netease.GetUserDetailAsync(id);
            var plTask = AppServices.Netease.GetPlaylistsForUserAsync(id);
            await Task.WhenAll(detailTask, plTask);
            var detail = detailTask.Result;
            if (detail is null)
            {
                NicknameText.Text = "无法加载此用户";
                return;
            }
            NicknameText.Text = detail.Nickname;
            if (!string.IsNullOrWhiteSpace(detail.AvatarUrl))
                UserAvatar.ProfilePicture = new BitmapImage(new Uri(ImageUrlHelper.Resize(detail.AvatarUrl, 180)));
            var sig = string.IsNullOrWhiteSpace(detail.Signature) ? string.Empty : $" · {detail.Signature}";
            StatsText.Text = detail.ListenSongs > 0
                ? $"累计听歌 {detail.ListenSongs} 首{sig}"
                : (string.IsNullOrWhiteSpace(detail.Signature) ? "" : detail.Signature);

            var playlists = plTask.Result;
            OwnedPlaylistsRepeater.ItemsSource = playlists.Where(p => p.IsOwned).ToList();
            SubscribedPlaylistsRepeater.ItemsSource = playlists.Where(p => !p.IsOwned).ToList();
        }
        finally
        {
            LoadingRing.IsActive = false;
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
