using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Controls;

/// <summary>Inline links keep each artist's identity, including names containing a slash.</summary>
public sealed class TrackLinks : UserControl
{
    private readonly TextBlock _text = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        CharacterSpacing = -20,
        MaxLines = 1,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center
    };

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(TrackItem), typeof(TrackLinks),
        new PropertyMetadata(null, (d, _) => ((TrackLinks)d).BindTrack()));

    public TrackItem? Track
    {
        get => (TrackItem?)GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public string Part { get; set; } = "Both";
    public string Placeholder { get; set; } = "";

    public TrackLinks()
    {
        Content = _text;
        VerticalContentAlignment = VerticalAlignment.Center;
        // Keep the final inline hyperlink from extending into the unused width of a grid column.
        HorizontalAlignment = HorizontalAlignment.Left;
        HorizontalContentAlignment = HorizontalAlignment.Left;
        Loaded += (_, _) => BindTrack();
        Unloaded += (_, _) => UnbindTrack();
        PointerEntered += (_, _) => RefreshArtists();
        GotFocus += (_, _) => RefreshArtists();
        RegisterPropertyChangedCallback(ForegroundProperty, (_, _) => RenderLinks());
        ContextRequested += (_, e) =>
        {
            var menu = CreateMenu();
            if (menu.Items.Count == 0) return;
            e.Handled = true;
            menu.ShowAt(this);
        };
    }

    private TrackItem? _boundTrack;

    private void UnbindTrack()
    {
        if (_boundTrack is null) return;
        _boundTrack.CreditsChanged -= RenderLinks;
        AppServices.Artists.AvailabilityChanged -= ArtistAvailabilityChanged;
        _boundTrack = null;
    }

    private void BindTrack()
    {
        UnbindTrack();
        if (!IsLoaded) return;
        if (Part != "Album" && Track is { } track)
        {
            _boundTrack = track;
            track.CreditsChanged += RenderLinks;
            AppServices.Artists.AvailabilityChanged += ArtistAvailabilityChanged;
            if (track == AppServices.Playback.CurrentTrack) _ = AppServices.Artists.RefreshAsync(track);
        }
        RenderLinks();
    }

    private void ArtistAvailabilityChanged(string id)
    {
        if (_boundTrack?.GetCredits().Any(a => a.Id == id) == true) RenderLinks();
    }

    private void RefreshArtists()
    {
        if (_boundTrack is not { } track) return;
        _ = AppServices.Artists.RefreshAsync(track);
    }

    private static bool HasId(string? id) => ArtistCredit.HasId(id);

    private void Add(string name, Action? navigate, MenuFlyout? menu, string? menuIconGlyph = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (menu is not null)
        {
            if (navigate is null) return;
            var item = new MenuFlyoutItem
            {
                Text = name,
                Icon = string.IsNullOrEmpty(menuIconGlyph) ? null : new FontIcon { Glyph = menuIconGlyph }
            };
            item.Click += (_, _) => navigate();
            menu.Items.Add(item);
        }
        else if (navigate is null)
            _text.Inlines.Add(new Run { Text = name });
        else
        {
            var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None, Foreground = Foreground };
            link.Inlines.Add(new Run { Text = name });
            link.Click += (_, _) => navigate();
            _text.Inlines.Add(link);
        }
    }

    public MenuFlyout CreateMenu()
    {
        var menu = new MenuFlyout();
        Populate(menu);
        return menu;
    }

    private void RenderLinks()
    {
        if (!IsLoaded) return;
        _text.Inlines.Clear();
        Populate(null);
        ToolTipService.SetToolTip(this, Track?.Subtitle);
    }

    private void Populate(MenuFlyout? menu)
    {
        var track = Track;
        if (track is null) { Add(Placeholder, null, menu); return; }
        if (Part != "Album")
        {
            var credits = track.GetCredits();
            for (int i = 0; i < credits.Length; i++)
            {
                var credit = credits[i];
                if (i > 0) Add(" / ", null, menu);
                bool available = AppServices.Artists.CanOpen(credit);
                Add(credit.Name, available ? () => App.MainWindowInstance?.NavigateToArtist(credit.Id) : null, menu, "\uEA8C");
            }
        }
        if (Part == "Artists" || string.IsNullOrWhiteSpace(track.AlbumName)) return;
        if (Part != "Album" && !string.IsNullOrWhiteSpace(track.Artists)) Add(" · ", null, menu);
        Add(track.AlbumName, HasId(track.AlbumId) ? () => OpenAlbum(track)
            : (HasId(track.Id) || track.IsCloudTrack) && track.AlbumName != "未知专辑"
                ? () => _ = ResolveAlbumAsync(track) : null, menu, "\uE93C");
    }

    private static void OpenAlbum(TrackItem track) =>
        App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
        {
            Kind = "album", Id = track.AlbumId, Title = track.AlbumName, CoverUrl = track.CoverUrl,
            Subtitle = track.Artists
        });

    private static async Task<TrackItem?> ResolveAsync(TrackItem track)
    {
        try
        {
            if (!HasId(track.Id)) return null;
            var tracks = await AppServices.Netease.GetSongsByIdsAsync([track.Id]);
            return tracks.FirstOrDefault(t => t.Id == track.Id);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return null; }
    }

    private async Task ResolveAlbumAsync(TrackItem track)
    {
        var song = await ResolveAsync(track);
        if (!IsLoaded || Track != track) return;
        var id = song?.AlbumId;
        if (!HasId(id) && track.IsCloudTrack)
        {
            try { id = await AppServices.Netease.MatchCloudAlbumAsync(track); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            if (!IsLoaded || Track != track) return;
        }
        if (!HasId(id)) App.MainWindowInstance?.ShowToast("无法确定这首歌对应的专辑。");
        else
        {
            track.AlbumId = id!;
            OpenAlbum(track);
        }
    }
}
