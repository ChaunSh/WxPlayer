using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NewPlayer.Controls;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class PersonalFmPage : Page
{
    private bool _syncingMode;
    private bool _sendingFeedback;
    private int _request;

    public PersonalFmPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            AppServices.Playback.CurrentTrackChanged += OnTrackChanged;
            AppServices.Playback.PlaybackRequestChanged += UpdatePlayButton;
            AppServices.Netease.LikedSongsChanged += RefreshHeart;
            SyncMode();
            RefreshFmUi();
        };
        Unloaded += (_, _) =>
        {
            AppServices.Playback.CurrentTrackChanged -= OnTrackChanged;
            AppServices.Playback.PlaybackRequestChanged -= UpdatePlayButton;
            AppServices.Netease.LikedSongsChanged -= RefreshHeart;
        };
    }

    private void SyncMode()
    {
        _syncingMode = true;
        try
        {
            FmModeCombo.SelectedItem = FmModeCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => (string?)item.Tag == AppServices.Playback.PersonalFmMode);
        }
        finally { _syncingMode = false; }
    }

    private void OnTrackChanged(TrackItem? track) => RefreshFmUi();

    private void UpdatePlayButton()
    {
        var playback = AppServices.Playback;
        bool pause = playback.IsPersonalFmMode && playback.PlayRequested;
        FmPlayIcon.Glyph = (string)Application.Current.Resources[pause ? "FluentFontIconPause" : "FluentFontIconPlayFilled"];
        FmPlayLabel.Text = !playback.IsPersonalFmMode ? "开启 FM" : pause ? "暂停" : "播放";
    }

    private void RefreshFmUi()
    {
        UpdatePlayButton();
        var playback = AppServices.Playback;
        var track = playback.CurrentFmTrack;
        TrashBtn.IsEnabled = track is not null && !_sendingFeedback;
        RefreshHeart();
        NextBtn.IsEnabled = playback.IsPersonalFmMode;
        FmTitle.Text = track?.Name ?? "点击下方开启私人 FM";
        FmArtist.Track = track;
        ImageLoader.Load(FmCover, ImageUrlHelper.Resize(track?.CoverUrl, 400), 400);
    }

    private string SelectedMode => (FmModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "DEFAULT";

    private async void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AppServices.Playback.IsPersonalFmMode && AppServices.Playback.CurrentTrack is not null)
            AppServices.Playback.TogglePlayPause();
        else
            await StartFmAsync();
    }

    private async Task StartFmAsync()
    {
        int request = ++_request;
        FmStartBtn.IsEnabled = false;
        try { await AppServices.Playback.StartPersonalFmAsync(SelectedMode); }
        finally
        {
            if (request == _request)
            {
                FmStartBtn.IsEnabled = true;
                if (IsLoaded && AppServices.Playback.IsPersonalFmMode) SyncMode();
            }
        }
    }

    private void FmModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncingMode || FmModeCombo.SelectedIndex < 0) return;
        if (AppServices.Playback.IsPersonalFmMode || !FmStartBtn.IsEnabled)
            _ = StartFmAsync();
    }

    private async void TrashBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_sendingFeedback) return;
        _sendingFeedback = true;
        TrashBtn.IsEnabled = false;
        try { await AppServices.Playback.TrashCurrentFmTrackAsync(); }
        finally
        {
            _sendingFeedback = false;
            if (IsLoaded) RefreshFmUi();
        }
    }

    private void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (AppServices.Playback.IsPersonalFmMode)
            _ = AppServices.Playback.NextAsync();
    }

    private void RefreshHeart() =>
        SongHeart.Update(LikeBtn, FmHeart, AppServices.Playback.CurrentFmTrack);

    private async void LikeBtn_Click(object sender, RoutedEventArgs e) =>
        await SongHeart.ToggleAsync(AppServices.Playback.CurrentFmTrack);
}
