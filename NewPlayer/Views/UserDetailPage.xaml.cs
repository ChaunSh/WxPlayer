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
    private bool _signatureExpanded;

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
            if (!string.IsNullOrEmpty(detail.VipLabel))
            {
                VipBadgeText.Text = detail.VipLabel;
                VipBadge.Visibility = Visibility.Visible;
            }
            else
            {
                VipBadge.Visibility = Visibility.Collapsed;
            }
            if (!string.IsNullOrWhiteSpace(detail.AvatarUrl))
                UserAvatar.ProfilePicture = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 180, UriSource = new Uri(ImageUrlHelper.Resize(detail.AvatarUrl, 180)) };
            StatsText.Text = detail.ListenSongs > 0 ? $"累计听歌 {detail.ListenSongs} 首" : "";
            SignatureText.Text = detail.Signature ?? string.Empty;
            _signatureExpanded = false;
            SignatureText.MaxLines = 2;
            SignatureToggleBtn.Content = "展开";
            UpdateSignatureVisibility();

            var playlists = plTask.Result;
            OwnedPlaylistsRepeater.ItemsSource = playlists.Where(p => p.IsOwned).ToList();
            SubscribedPlaylistsRepeater.ItemsSource = playlists.Where(p => !p.IsOwned).ToList();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void UpdateSignatureVisibility()
    {
        bool hasSig = !string.IsNullOrWhiteSpace(SignatureText.Text);
        SignaturePanel.Visibility = hasSig ? Visibility.Visible : Visibility.Collapsed;
        SignatureToggleBtn.Visibility = hasSig && (_signatureExpanded || SignatureText.IsTextTrimmed)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SignatureText_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) =>
        UpdateSignatureVisibility();

    private void SignatureToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _signatureExpanded = !_signatureExpanded;
        SignatureText.MaxLines = _signatureExpanded ? 0 : 2;
        SignatureToggleBtn.Content = _signatureExpanded ? "收起" : "展开";
        UpdateSignatureVisibility();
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
