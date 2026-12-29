using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Controls;

internal static class SongHeart
{
    private static readonly SolidColorBrush Red = new(ColorHelper.FromArgb(255, 236, 65, 65));
    private static readonly SolidColorBrush White = new(Colors.White);

    public static void Update(Button button, FontIcon icon, TrackItem? track, bool onDarkBackground = false)
    {
        var api = AppServices.Netease;
        var id = LikedSongsState.SongId(track?.Id);
        bool unknown = id is not null && api.IsLoggedIn && api.LikedSongIds is null;
        bool liked = id is not null && api.LikedSongIds?.Contains(id) == true;
        bool pending = id is not null && api.IsLikePending(id);
        string key = liked ? "FluentFontIconHeart" : "FluentFontIconHeartRegular";
        string label = track is null ? "暂无歌曲" : id is null ? "此歌曲暂不支持红心收藏" :
            !api.IsLoggedIn ? "登录后收藏歌曲" :
            pending ? "正在更新红心状态" : unknown ? "红心状态未同步，点击重试" :
            liked ? "取消喜欢" : "喜欢";
        icon.Glyph = (string)Application.Current.Resources[key];
        icon.Opacity = unknown ? 0.45 : 1;
        icon.Foreground = liked ? Red : onDarkBackground ? White : button.Foreground;
        button.IsEnabled = id is not null && !pending;
        if (!Equals(ToolTipService.GetToolTip(button), label))
        {
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label);
        }
    }

    public static async Task<bool> ToggleAsync(TrackItem? track)
    {
        if (LikedSongsState.SongId(track?.Id) is not { } id) return false;
        var api = AppServices.Netease;
        var user = api.CurrentUser;
        if (!api.IsLoggedIn)
        {
            App.MainWindowInstance?.ShowToast("请先登录网易云账号后再收藏歌曲。", InfoBarSeverity.Warning);
            return false;
        }
        if (api.IsLikePending(id)) return false;
        if (api.LikedSongIds is null)
        {
            // Unknown is not the same as unliked. A retry must never change a favorite.
            if (!await api.RefreshLikedSongsAsync(force: true) && ReferenceEquals(api.CurrentUser, user))
                App.MainWindowInstance?.ShowToast("暂时无法同步红心状态，请稍后重试。", InfoBarSeverity.Warning);
            return false;
        }
        if (await api.ToggleLikeSongAsync(id)) return true;
        if (ReferenceEquals(api.CurrentUser, user))
            App.MainWindowInstance?.ShowToast("未能更新红心状态，请稍后重试。", InfoBarSeverity.Warning);
        return false;
    }
}
