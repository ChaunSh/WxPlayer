using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class LibraryPage : Page
{
    private List<AlbumSummary> _albums = [];
    private List<ArtistSummary> _artists = [];

    public LibraryPage()
    {
        InitializeComponent();
        Loaded += (_, _) => AppServices.Netease.AuthStateChanged += OnAuthChanged;
        Unloaded += (_, _) => AppServices.Netease.AuthStateChanged -= OnAuthChanged;
    }

    private void OnAuthChanged() => DispatcherQueue.TryEnqueue(() => _ = LoadLibraryAsync());

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = LoadLibraryAsync();
    }

    private async Task LoadLibraryAsync()
    {
        if (!AppServices.Netease.IsLoggedIn)
        {
            LoginPromptCard.Visibility = Visibility.Visible;
            AlbumsRepeater.ItemsSource = null;
            ArtistsRepeater.ItemsSource = null;
            EmptyHintText.Visibility = Visibility.Collapsed;
            return;
        }

        LoginPromptCard.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = true;
        try
        {
            var albTask = AppServices.Netease.GetSubscribedAlbumsAsync(60);
            var artTask = AppServices.Netease.GetSubscribedArtistsAsync(60);
            await Task.WhenAll(albTask, artTask);

            _albums = albTask.Result;
            _artists = artTask.Result;
            AlbumsRepeater.ItemsSource = _albums;
            ArtistsRepeater.ItemsSource = _artists;
            UpdateTabVisibility();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void UpdateTabVisibility()
    {
        bool showAlbums = LibraryTabs.SelectedItem == AlbumsTab;
        AlbumsRepeater.Visibility = showAlbums ? Visibility.Visible : Visibility.Collapsed;
        ArtistsRepeater.Visibility = showAlbums ? Visibility.Collapsed : Visibility.Visible;

        int count = showAlbums ? _albums.Count : _artists.Count;
        EmptyHintText.Visibility = AppServices.Netease.IsLoggedIn && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHintText.Text = showAlbums ? "暂无收藏的专辑" : "暂无关注的表演者";
    }

    private void LibraryTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) UpdateTabVisibility();
    }

    private async void LoginBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
            await App.MainWindowInstance.OpenLoginDialogAsync();
    }

    private void AlbumCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AlbumSummary alb })
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "album",
                Id = alb.Id,
                Title = alb.Name,
                CoverUrl = alb.CoverUrl,
                Subtitle = alb.ArtistName
            });
        }
    }

    private void ArtistCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ArtistSummary art })
            App.MainWindowInstance?.NavigateToArtist(art.Id);
    }
}
