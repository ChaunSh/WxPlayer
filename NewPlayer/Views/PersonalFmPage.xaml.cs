using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class PersonalFmPage : Page
{
    public PersonalFmPage()
    {
        InitializeComponent();
        Loaded += (_, _) => AppServices.Playback.CurrentTrackChanged += OnTrackChanged;
        Unloaded += (_, _) => AppServices.Playback.CurrentTrackChanged -= OnTrackChanged;
        RefreshFmUi(AppServices.Playback.CurrentTrack);
    }

    private void OnTrackChanged(TrackItem? track) => DispatcherQueue.TryEnqueue(() => RefreshFmUi(track));

    private void RefreshFmUi(TrackItem? track)
    {
        if (track is null || !AppServices.Playback.IsPersonalFmMode) return;
        FmTitle.Text = track.Name;
        FmArtist.Text = track.Subtitle;
        if (!string.IsNullOrWhiteSpace(track.CoverUrl))
            FmCover.Source = new BitmapImage(new Uri(track.CoverUrl + "?param=400y400"));
    }

    private string SelectedMode => (FmModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "DEFAULT";

    private async void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AppServices.Playback.IsPersonalFmMode && AppServices.Playback.CurrentTrack is not null)
            AppServices.Playback.TogglePlayPause();
        else
            await AppServices.Playback.StartPersonalFmAsync(SelectedMode);
    }

    private void FmModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AppServices.Playback.IsPersonalFmMode)
            _ = AppServices.Playback.StartPersonalFmAsync(SelectedMode);
    }

    private void TrashBtn_Click(object sender, RoutedEventArgs e) => _ = AppServices.Playback.TrashCurrentFmTrackAsync();
    private void NextBtn_Click(object sender, RoutedEventArgs e) => _ = AppServices.Playback.NextAsync();

    private async void LikeBtn_Click(object sender, RoutedEventArgs e)
    {
        var cur = AppServices.Playback.CurrentTrack;
        if (cur is null) return;
        if (await AppServices.Netease.ToggleLikeSongAsync(cur.Id))
            App.MainWindowInstance?.ShowToast("已更新红心状态。", InfoBarSeverity.Success);
    }
}
