using System.Diagnostics;
using System.Globalization;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Controls;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace NewPlayer.Views;

public sealed partial class SettingsPage : Page
{
    private const string FollowMainFontLabel = "（跟随主要字体）";
    private bool _loading;
    private readonly LyricDisplay _hdrDisplay = new();
    private LyricSwapChain? _preview;

    public SettingsPage()
    {
        InitializeComponent();
        _hdrDisplay.Changed += DrawHdrPreview;
        AppServices.Settings.DesktopLyricSettingsChanged += OnDesktopLyricSettingsChanged;
        Unloaded += (_, _) =>
        {
            AppServices.Settings.DesktopLyricSettingsChanged -= OnDesktopLyricSettingsChanged;
            _hdrDisplay.Dispose();
        };
        Loaded += SettingsPage_Loaded;
    }

    private void OnDesktopLyricSettingsChanged()
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_loading || !IsLoaded || DlLocked is null) return;
            _loading = true;
            try
            {
                var dl = AppServices.Settings.Settings.DesktopLyric;
                DlEnabled.IsOn = dl.Enabled;
                DlLocked.IsOn = dl.IsLocked;
                DlKeepLocked.IsChecked = dl.KeepLocked;
                DlDoubleClickUnlock.IsChecked = dl.DoubleClickToUnlock;
                DlExcludeCapture.IsOn = dl.ExcludeFromScreenCapture;
                RefreshOffsetText();
            }
            finally
            {
                _loading = false;
            }
        });
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (SettingsTabs is null) return;
        var param = e.Parameter as string;
        if (param == "desktop-lyric" && TabLyricCommon is not null)
        {
            SettingsTabs.SelectedItem = TabLyricCommon;
            UpdateTabVisibility();
        }
        else if (param == "download" && TabDownload is not null)
        {
            SettingsTabs.SelectedItem = TabDownload;
            UpdateTabVisibility();
        }
    }

    private void SettingsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded && PanelGeneral is not null) UpdateTabVisibility();
    }

    private void UpdateTabVisibility()
    {
        if (PanelGeneral is null || PanelAudio is null || PanelDownload is null || PanelLyricCommon is null || PanelLyricStyle is null || PanelNetwork is null)
            return;
        PanelGeneral.Visibility = SettingsTabs.SelectedItem == TabGeneral ? Visibility.Visible : Visibility.Collapsed;
        PanelAudio.Visibility = SettingsTabs.SelectedItem == TabAudio ? Visibility.Visible : Visibility.Collapsed;
        PanelDownload.Visibility = SettingsTabs.SelectedItem == TabDownload ? Visibility.Visible : Visibility.Collapsed;
        PanelLyricCommon.Visibility = SettingsTabs.SelectedItem == TabLyricCommon ? Visibility.Visible : Visibility.Collapsed;
        PanelLyricStyle.Visibility = SettingsTabs.SelectedItem == TabLyricStyle ? Visibility.Visible : Visibility.Collapsed;
        PanelNetwork.Visibility = SettingsTabs.SelectedItem == TabNetwork ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded) RefreshHdrPreview();
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        try
        {
            var s = AppServices.Settings.Settings;
            var dl = s.DesktopLyric;

            // General & Audio
            SelectComboByTag(ThemeCombo, s.Theme);
            RefreshAccentOptions();
            SelectComboByTag(QualityCombo, s.PreferredQuality);
            SelectComboByTag(LyricScaleModeCombo, s.PlayerLyricScaleMode);
            LyricScaleSlider.Value = Math.Clamp(s.PlayerLyricScalePercent, 60, 180);
            LyricScalePercentText.Text = $"{(int)LyricScaleSlider.Value}%";
            LyricScaleSliderRow.Visibility = s.PlayerLyricScaleMode == "Custom" ? Visibility.Visible : Visibility.Collapsed;
            SwFluidBg.IsOn = s.EnableFluidBackground;
            int bufSec = Math.Clamp(s.AudioBufferSeconds, 0, 10);
            AudioBufferSlider.Value = bufSec;
            AudioBufferText.Text = FormatBufferSeconds(bufSec);
            SwPreloadNext.IsOn = s.PreloadNextTrack;
            SwSkipVip.IsOn = s.SkipVipTracks;
            if (s.EnableExclusiveAudio && s.EnableLoudnessNormalization)
                s.EnableLoudnessNormalization = false;
            SwLoudnessNorm.IsOn = s.EnableLoudnessNormalization;
            SwExclusiveAudio.IsOn = s.EnableExclusiveAudio;
            HdrLyricsToggle.IsOn = s.EnableHdrLyrics;
            int hdrNits = Math.Clamp(s.HdrLyricNits, 100, 2000);
            HdrNitsSlider.Value = hdrNits;
            HdrNitsText.Text = $"{hdrNits} 尼特";
            HdrNitsRow.Visibility = s.EnableHdrLyrics ? Visibility.Visible : Visibility.Collapsed;
            RefreshHdrPreview();
            SwMinToTray.IsOn = s.MinimizeToTrayOnClose;
            SwGlobalHotkeys.IsOn = s.EnableGlobalHotkeys;

            var devices = await AudioPlaybackService.GetOutputDevicesAsync();
            AudioDeviceCombo.ItemsSource = devices;
            AudioDeviceCombo.SelectedItem = devices.FirstOrDefault(d => d.Id == s.AudioDeviceId) ?? devices.FirstOrDefault();
            RefreshCacheSizeText();
            RefreshMemoryUsageText();

            // Download settings
            SelectComboByTag(DownloadQualityCombo, s.DownloadQuality);
            SelectComboByTag(DownloadDuplicatePolicyCombo, s.DownloadDuplicatePolicy);
            TxtDownloadFolder.Text = AppServices.Download.GetResolvedDownloadFolder();
            TxtDownloadNamingPattern.Text = string.IsNullOrWhiteSpace(s.DownloadFileNamePattern)
                ? "{artist} - {title}"
                : s.DownloadFileNamePattern;
            SyncNamingPresetCombo(TxtDownloadNamingPattern.Text);
            SwEmbedMetadata.IsOn = s.EmbedMetadataAndCover;
            SwDownloadLyrics.IsOn = s.DownloadLyricsWithSong;
            RefreshDownloadPreview();

            // HotLyric Common
            DlEnabled.IsOn = dl.Enabled;
            DlLocked.IsOn = dl.IsLocked;
            DlKeepLocked.IsChecked = dl.KeepLocked;
            DlDoubleClickUnlock.IsChecked = dl.DoubleClickToUnlock;
            SelectComboByTag(DlSecondRowCombo, dl.SecondRowType);
            SelectComboByTag(DlAlignCombo, dl.Alignment);
            DlKaraoke.IsOn = dl.KaraokeEnabled;
            DlHideOnPaused.IsOn = dl.HideOnPaused;
            DlAlwaysShowBg.IsOn = dl.AlwaysShowBackground;
            DlHideFullscreen.IsOn = dl.HideOnFullscreen;
            DlExcludeCapture.IsOn = dl.ExcludeFromScreenCapture;
            DlAutoResetPos.IsChecked = dl.AutoResetWindowPos;
            RefreshOffsetText();

            // HotLyric Style & Performance
            DlOpacityMask.IsChecked = dl.TextOpacityMask;
            SelectComboByTag(DlLowPowerCombo, dl.LowPowerMode);
            SelectComboByTag(DlScrollAnimCombo, dl.ScrollAnimationMode);
            SelectComboByTag(DlStrokeTypeCombo, dl.TextStrokeType);
            DlShadow.IsOn = dl.TextShadowEnabled;
            SelectComboByTag(DlOpacityCombo, dl.LyricOpacity.ToString("0.0", CultureInfo.InvariantCulture));
            DlBold.IsChecked = dl.IsBold;
            DlItalic.IsChecked = dl.IsItalic;

            await PopulateSystemFontsAsync(dl);

            bool isCustom = dl.ThemePreset == "自定义";
            SelectComboByTag(ThemeModeCombo, isCustom ? "Custom" : "Preset");
            ThemePresetsPanel.Visibility = isCustom ? Visibility.Collapsed : Visibility.Visible;
            CustomThemePanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            BuildThemePresetCards();
            SyncCustomColorBoxes();

            // Network
            TxtXRealIp.Text = s.XRealIP ?? string.Empty;
            TxtProxyUrl.Text = s.ProxyUrl ?? string.Empty;
            ChkDegradeHttp.IsChecked = s.DegradeHttp;
            ChkAutoAnon.IsChecked = s.AutoRegisterAnonymous;
            ChkBypassCheckToken.IsChecked = s.BypassCheckTokenApi;
            TxtAdditionalParams.Text = s.AdditionalParametersJson;

            UpdateTabVisibility();
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task PopulateSystemFontsAsync(DesktopLyricSettings dl)
    {
        List<string> fonts;
        try
        {
            fonts = await Task.Run(() =>
            {
                try
                {
                    return CanvasTextFormat.GetSystemFontFamilies()
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                }
                catch
                {
                    return new List<string> { "Microsoft YaHei UI", "Segoe UI", "SimHei", "SimSun", "KaiTi" };
                }
            });
        }
        catch
        {
            fonts = ["Microsoft YaHei UI", "Segoe UI"];
        }
        if (fonts.Count == 0) fonts.Add("Microsoft YaHei UI");

        var fontsWithEmpty = new List<string>(fonts.Count + 1) { FollowMainFontLabel };
        fontsWithEmpty.AddRange(fonts);

        DlFontMainCombo.ItemsSource = fonts;
        DlFontMainCombo.SelectedItem = fonts.FirstOrDefault(f => string.Equals(f, dl.FontFamily, StringComparison.OrdinalIgnoreCase))
                                       ?? fonts.FirstOrDefault(f => f.Contains("Microsoft YaHei", StringComparison.OrdinalIgnoreCase))
                                       ?? fonts[0];

        DlFontWesternCombo.ItemsSource = fontsWithEmpty;
        DlFontWesternCombo.SelectedItem = string.IsNullOrWhiteSpace(dl.WesternFontFamily)
            ? FollowMainFontLabel
            : fontsWithEmpty.FirstOrDefault(f => string.Equals(f, dl.WesternFontFamily, StringComparison.OrdinalIgnoreCase)) ?? FollowMainFontLabel;

        DlFontJapaneseCombo.ItemsSource = fontsWithEmpty;
        DlFontJapaneseCombo.SelectedItem = string.IsNullOrWhiteSpace(dl.JapaneseFontFamily)
            ? FollowMainFontLabel
            : fontsWithEmpty.FirstOrDefault(f => string.Equals(f, dl.JapaneseFontFamily, StringComparison.OrdinalIgnoreCase)) ?? FollowMainFontLabel;

        DlFontKoreanCombo.ItemsSource = fontsWithEmpty;
        DlFontKoreanCombo.SelectedItem = string.IsNullOrWhiteSpace(dl.KoreanFontFamily)
            ? FollowMainFontLabel
            : fontsWithEmpty.FirstOrDefault(f => string.Equals(f, dl.KoreanFontFamily, StringComparison.OrdinalIgnoreCase)) ?? FollowMainFontLabel;
    }

    private void ThemeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded || ThemePresetsPanel is null || CustomThemePanel is null) return;
        bool isCustom = (ThemeModeCombo.SelectedItem as ComboBoxItem)?.Tag as string == "Custom";
        ThemePresetsPanel.Visibility = isCustom ? Visibility.Collapsed : Visibility.Visible;
        CustomThemePanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildThemePresetCards()
    {
        ThemePresetsPanel.Children.Clear();
        var currentPreset = AppServices.Settings.Settings.DesktopLyric.ThemePreset;

        foreach (var preset in DesktopLyricSettings.OfficialPresets)
        {
            bool isSelected = string.Equals(preset.Name, currentPreset, StringComparison.Ordinal);

            var previewText = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 0,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            previewText.Children.Add(new TextBlock
            {
                Text = "热词",
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(ParseColor(preset.KaraokeColor))
            });
            previewText.Children.Add(new TextBlock
            {
                Text = "歌词",
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(ParseColor(preset.LyricColor))
            });

            var contentStack = new StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            contentStack.Children.Add(previewText);
            contentStack.Children.Add(new TextBlock
            {
                Text = preset.Name,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(200, 235, 235, 235)),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Width = 178,
                Height = 54,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(ParseColor(preset.BackgroundColor)),
                BorderThickness = new Thickness(isSelected ? 2.5 : 1),
                BorderBrush = isSelected
                    ? new SolidColorBrush(Color.FromArgb(255, 30, 158, 137))
                    : new SolidColorBrush(ParseColor(preset.BorderColor)),
                Content = contentStack,
                Tag = preset.Name
            };
            btn.Click += ThemePresetCard_Click;
            ThemePresetsPanel.Children.Add(btn);
        }
    }

    private void ThemePresetCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string presetName })
        {
            AppServices.Settings.Settings.DesktopLyric.ApplyPreset(presetName);
            SyncCustomColorBoxes();
            BuildThemePresetCards();
            AppServices.Settings.NotifyDesktopLyricChanged();
        }
    }

    private void SyncCustomColorBoxes()
    {
        var dl = AppServices.Settings.Settings.DesktopLyric;
        UpdateColorSwatch(SwatchLyric, HexLyric, dl.LyricColor);
        UpdateColorSwatch(SwatchLyricStroke, HexLyricStroke, dl.LyricStrokeColor);
        UpdateColorSwatch(SwatchKaraoke, HexKaraoke, dl.KaraokeColor);
        UpdateColorSwatch(SwatchKaraokeStroke, HexKaraokeStroke, dl.KaraokeStrokeColor);
        UpdateColorSwatch(SwatchBg, HexBg, dl.BackgroundColor);
        UpdateColorSwatch(SwatchBorder, HexBorder, dl.BorderColor);
    }

    private static void UpdateColorSwatch(Border swatch, TextBlock hexText, string hex)
    {
        var c = ParseColor(hex);
        swatch.Background = new SolidColorBrush(c);
        hexText.Text = FormatHexArgb(c);
    }

    private static string FormatHexArgb(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static string FormatBufferSeconds(int sec) => sec <= 0 ? "关闭" : $"{sec} 秒";

    private void RefreshCacheSizeText()
    {
        double mb = AppServices.Cache.GetTotalCacheBytes() / (1024.0 * 1024.0);
        CacheSizeText.Text = $"已缓存 {mb:F2} MB（上限 {AppServices.Settings.Settings.DiskCacheLimitMb} MB）";
    }

    private void RefreshMemoryUsageText()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            double gcMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            MemoryUsageText.Text = $"当前占用约 {wsMb:F1} MB（托管堆 {gcMb:F1} MB），点击可清理闲置页面与缓存资源";
        }
        catch
        {
            MemoryUsageText.Text = "清理闲置页面、历史栈与未使用的托管内存，仅保留当前播放与界面资源";
        }
    }

    private void RefreshOffsetText()
    {
        int ms = AppServices.Settings.Settings.DesktopLyric.LyricOffsetMs;
        DlOffsetDesc.Text = $"当前偏移：{(ms >= 0 ? "+" : "")}{ms} ms（正值提前，负值延后）";
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private static readonly (string Name, string Hex)[] AccentChoices =
    [
        ("海蓝", "#2879DB"), ("靛青", "#5755D9"), ("紫藤", "#9852CB"), ("玫瑰", "#C84282"),
        ("珊瑚", "#D7484E"), ("琥珀", "#E58722"), ("青叶", "#378156"), ("松石", "#009688")
    ];

    private void RefreshAccentOptions()
    {
        var selected = AccentRgb.Parse(AppServices.Settings.Settings.AccentColor);
        AccentLabel.Text = selected is { } rgb
            ? AccentChoices.FirstOrDefault(c => c.Hex == rgb.Hex).Name ?? rgb.Hex
            : "默认 · 青绿";
        AccentSample.Fill = new SolidColorBrush(AppAccent.ColorOf(selected ?? new AccentRgb(77, 182, 172)));
        ResetAccentButton.IsEnabled = selected.HasValue;
        if (AccentOptions.Children.Count == 0)
        {
            foreach (var (name, hex) in AccentChoices)
            {
                var color = ParseColor(hex);
                var chip = new Button
                {
                    Tag = hex, Width = 34, Height = 34, Padding = new Thickness(3),
                    CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(2),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    Content = new Border
                    {
                        Background = new SolidColorBrush(color), CornerRadius = new CornerRadius(12),
                        Width = 24, Height = 24
                    }
                };
                ToolTipService.SetToolTip(chip, name);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, name);
                chip.Click += (_, _) => SetAccent(hex);
                AccentOptions.Children.Add(chip);
            }
        }
        foreach (Button chip in AccentOptions.Children)
            chip.BorderBrush = (chip.Tag as string) == selected?.Hex
                ? ((Border)chip.Content).Background
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void SetAccent(string? hex)
    {
        AppServices.Settings.Settings.AccentColor = hex;
        AppServices.Settings.SaveSettings();
        RefreshAccentOptions();
    }

    private void ResetAccent_Click(object sender, RoutedEventArgs e) => SetAccent(null);

    private void CustomAccent_Click(object sender, RoutedEventArgs e)
    {
        // Instantiate the picker only when the user opens it.
        var picker = new ColorPicker
        {
            Color = ((SolidColorBrush)AccentSample.Fill).Color,
            IsAlphaEnabled = false, IsHexInputVisible = true, IsColorChannelTextInputVisible = true
        };
        var apply = new Button
        {
            Content = "应用主题色", HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["TealPillButtonStyle"]
        };
        var panel = new StackPanel { Spacing = 12, Children = { picker, apply } };
        var flyout = new Flyout { Content = new ScrollViewer
        {
            Content = panel, MaxHeight = Math.Max(200, XamlRoot.Size.Height - 100),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        } };
        apply.Click += (_, _) =>
        {
            var c = picker.Color;
            SetAccent(new AccentRgb(c.R, c.G, c.B).Hex);
            flyout.Hide();
        };
        flyout.ShowAt(CustomAccentButton);
    }

    private void GeneralSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        var s = AppServices.Settings.Settings;
        s.Theme = (ThemeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Default";
        s.PreferredQuality = (QualityCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "exhigh";
        AppServices.Settings.SaveSettings();
    }

    private void LyricScaleModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded || LyricScaleSliderRow is null) return;
        var mode = (LyricScaleModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
        AppServices.Settings.Settings.PlayerLyricScaleMode = mode;
        LyricScaleSliderRow.Visibility = mode == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        AppServices.Settings.SaveSettings();
    }

    private void LyricScaleSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        int pct = (int)Math.Round(e.NewValue);
        if (LyricScalePercentText is not null)
            LyricScalePercentText.Text = $"{pct}%";
        if (_loading || !IsLoaded) return;
        AppServices.Settings.Settings.PlayerLyricScalePercent = Math.Clamp(pct, 60, 180);
        AppServices.Settings.SaveSettings();
    }

    private void RefreshHdrPreview()
    {
        var settings = AppServices.Settings.Settings;
        if (App.MainWindowInstance is not { } window) return;
        _hdrDisplay.Configure(window.AppWindow.Id, settings.EnableHdrLyrics &&
            PanelGeneral.Visibility == Visibility.Visible, settings.HdrLyricNits);
    }

    private void DrawHdrPreview()
    {
        if (_preview is not null)
        {
            HdrPreview.Children.Remove(_preview.Panel);
            _preview.Dispose();
            _preview = null;
        }
        HdrStatus.Text = _hdrDisplay.Status;
        HdrPreviewRow.Visibility = HdrStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var light = _hdrDisplay.Light;
        HdrPreview.Visibility = light.IsHdr ? Visibility.Visible : Visibility.Collapsed;
        if (!light.IsHdr || !IsLoaded) return;
        try
        {
            _preview = new(148, 42, (float)(96 * XamlRoot.RasterizationScale));
            HdrPreview.Children.Add(_preview.Panel);
            using (var ds = _preview.Begin())
            using (var bg = Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(ds,
                LyricLuminance.LinearColor(0x20, 0x21, 0x24, 255, light.PaperWhite)))
            using (var font = new CanvasTextFormat
            {
                FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center
            })
            {
                ds.FillRectangle(0, 0, 148, 42, bg);
                void Sample(string label, int x, float level)
                {
                    using var layout = new CanvasTextLayout(ds, label, font, 74, 42);
                    using var glyphs = CanvasGeometry.CreateText(layout);
                    LyricInk.DrawHdr(ds, glyphs, x, 0, new(level, level, level, 1));
                }
                Sample("SDR", 0, light.PaperWhite);
                Sample("HDR", 74, light.Highlight);
            }
            _preview.Present();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HdrStatus.Text = $"HDR 预览创建失败（0x{ex.HResult:X8}）。";
            HdrPreview.Visibility = Visibility.Collapsed;
        }
    }

    private void HdrLyricsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        HdrNitsRow.Visibility = HdrLyricsToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        AppServices.Settings.Settings.EnableHdrLyrics = HdrLyricsToggle.IsOn;
        RefreshHdrPreview();
        AppServices.Settings.SaveSettings();
    }

    private void HdrNitsSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        int nits = Math.Clamp((int)Math.Round(e.NewValue), 100, 2000);
        if (HdrNitsText is not null)
            HdrNitsText.Text = $"{nits} 尼特";
        if (_loading || !IsLoaded) return;
        var settings = AppServices.Settings.Settings;
        if (settings.HdrLyricNits == nits) return;
        settings.HdrLyricNits = nits;
        RefreshHdrPreview();
        AppServices.Settings.SaveSettings();
    }

    private void AudioBufferSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        int sec = Math.Clamp((int)Math.Round(e.NewValue), 0, 10);
        if (AudioBufferText is not null)
            AudioBufferText.Text = FormatBufferSeconds(sec);
        if (_loading || !IsLoaded) return;
        var settings = AppServices.Settings.Settings;
        if (settings.AudioBufferSeconds == sec) return;
        settings.AudioBufferSeconds = sec;
        AppServices.Settings.SaveSettings();
    }

    private void PreloadNextToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        AppServices.Settings.Settings.PreloadNextTrack = SwPreloadNext.IsOn;
        AppServices.Settings.SaveSettings();
        AppServices.Playback.RefreshPreloadTarget();
    }

    private void SkipVipToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        AppServices.Settings.Settings.SkipVipTracks = SwSkipVip.IsOn;
        AppServices.Settings.SaveSettings();
        AppServices.Playback.RefreshPreloadTarget();
    }

    private async void AudioProcessingToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        _loading = true;
        try
        {
            if (ReferenceEquals(sender, SwExclusiveAudio) && SwExclusiveAudio.IsOn && SwLoudnessNorm.IsOn)
                SwLoudnessNorm.IsOn = false;
            else if (ReferenceEquals(sender, SwLoudnessNorm) && SwLoudnessNorm.IsOn && SwExclusiveAudio.IsOn)
                SwExclusiveAudio.IsOn = false;
        }
        finally { _loading = false; }

        var s = AppServices.Settings.Settings;
        s.EnableLoudnessNormalization = SwLoudnessNorm.IsOn;
        s.EnableExclusiveAudio = SwExclusiveAudio.IsOn;
        AppServices.Settings.SaveSettings();
        await AppServices.Playback.ApplyAudioProcessingSettingsAsync();
    }

    private void GeneralToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        var s = AppServices.Settings.Settings;
        s.EnableFluidBackground = SwFluidBg.IsOn;
        s.MinimizeToTrayOnClose = SwMinToTray.IsOn;
        s.EnableGlobalHotkeys = SwGlobalHotkeys.IsOn;
        AppServices.Settings.SaveSettings();
    }

    private async void AudioDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        if (AudioDeviceCombo.SelectedItem is AudioDeviceOption dev)
        {
            AppServices.Settings.Settings.AudioDeviceId = dev.Id;
            AppServices.Settings.SaveSettings();
            await AppServices.Playback.ApplyAudioDeviceAsync(dev.Id);
            App.MainWindowInstance?.ShowToast($"音频输出已切换至：{dev.Name}");
        }
    }

    private void ClearCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Cache.ClearAll();
        RefreshCacheSizeText();
        App.MainWindowInstance?.ShowToast("磁盘缓存已清空。", InfoBarSeverity.Success);
    }

    private void RefreshMemoryBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshMemoryUsageText();
    }

    private void ReleaseMemoryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is null) return;
        var (beforeMb, afterMb) = App.MainWindowInstance.ReleaseUnusedMemory();
        RefreshMemoryUsageText();
        double freed = Math.Max(0, beforeMb - afterMb);
        App.MainWindowInstance.ShowToast(
            $"内存释放完成：{beforeMb:F1} MB → {afterMb:F1} MB（释放 {freed:F1} MB）。",
            InfoBarSeverity.Success);
    }

    private void SyncNamingPresetCombo(string pattern)
    {
        foreach (var item in DownloadNamingPresetCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, pattern, StringComparison.Ordinal))
            {
                DownloadNamingPresetCombo.SelectedItem = cbi;
                return;
            }
        }
        SelectComboByTag(DownloadNamingPresetCombo, "custom");
    }

    private void RefreshDownloadPreview()
    {
        if (TxtDownloadNamingPreview is null) return;
        var quality = (DownloadQualityCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? AppServices.Settings.Settings.DownloadQuality;
        var pattern = TxtDownloadNamingPattern?.Text ?? AppServices.Settings.Settings.DownloadFileNamePattern;
        TxtDownloadNamingPreview.Text = $"示例文件名：{DownloadService.PreviewFileName(pattern, quality)}";
    }

    private void DownloadSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        var s = AppServices.Settings.Settings;
        s.DownloadQuality = (DownloadQualityCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "lossless";
        s.DownloadDuplicatePolicy = (DownloadDuplicatePolicyCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "Skip";
        AppServices.Settings.SaveSettings();
        RefreshDownloadPreview();
    }

    private void DownloadNamingPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        var tag = (DownloadNamingPresetCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrEmpty(tag) && tag != "custom")
        {
            _loading = true;
            TxtDownloadNamingPattern.Text = tag;
            _loading = false;
            AppServices.Settings.Settings.DownloadFileNamePattern = tag;
            AppServices.Settings.SaveSettings();
            RefreshDownloadPreview();
        }
    }

    private void TxtDownloadNamingPattern_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshDownloadPreview();
    }

    private void SaveDownloadNamingBtn_Click(object sender, RoutedEventArgs e)
    {
        var pat = TxtDownloadNamingPattern.Text?.Trim();
        if (string.IsNullOrWhiteSpace(pat)) pat = "{artist} - {title}";
        AppServices.Settings.Settings.DownloadFileNamePattern = pat;
        AppServices.Settings.SaveSettings();
        SyncNamingPresetCombo(pat);
        RefreshDownloadPreview();
        App.MainWindowInstance?.ShowToast($"歌曲命名模板已保存：{pat}", InfoBarSeverity.Success);
    }

    private void DownloadToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        var s = AppServices.Settings.Settings;
        s.EmbedMetadataAndCover = SwEmbedMetadata.IsOn;
        s.DownloadLyricsWithSong = SwDownloadLyrics.IsOn;
        AppServices.Settings.SaveSettings();
    }

    private async void BrowseDownloadFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is null) return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            AppServices.Settings.Settings.DownloadFolder = folder.Path;
            AppServices.Settings.SaveSettings();
            TxtDownloadFolder.Text = folder.Path;
            App.MainWindowInstance.ShowToast($"下载目录已更新为：{folder.Path}", InfoBarSeverity.Success);
        }
    }

    private void OpenDownloadFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var dir = AppServices.Download.GetResolvedDownloadFolder();
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
        catch { }
    }

    private void OffsetMinusBtn_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Settings.DesktopLyric.LyricOffsetMs = Math.Clamp(AppServices.Settings.Settings.DesktopLyric.LyricOffsetMs - 500, -10000, 10000);
        RefreshOffsetText();
        AppServices.Settings.NotifyDesktopLyricChanged();
    }

    private void OffsetResetBtn_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Settings.DesktopLyric.LyricOffsetMs = 0;
        RefreshOffsetText();
        AppServices.Settings.NotifyDesktopLyricChanged();
    }

    private void OffsetPlusBtn_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Settings.DesktopLyric.LyricOffsetMs = Math.Clamp(AppServices.Settings.Settings.DesktopLyric.LyricOffsetMs + 500, -10000, 10000);
        RefreshOffsetText();
        AppServices.Settings.NotifyDesktopLyricChanged();
    }

    private void DesktopLyric_Changed(object sender, object e) => SaveDesktopLyricFields();

    private void SaveDesktopLyricFields()
    {
        if (_loading || !IsLoaded) return;
        var dl = AppServices.Settings.Settings.DesktopLyric;
        dl.Enabled = DlEnabled.IsOn;
        dl.IsLocked = DlLocked.IsOn;
        dl.KeepLocked = DlKeepLocked.IsChecked == true;
        dl.DoubleClickToUnlock = DlDoubleClickUnlock.IsChecked == true;
        dl.AutoResetWindowPos = DlAutoResetPos.IsChecked == true;
        dl.SecondRowType = (DlSecondRowCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "TranslationOrNext";
        dl.Alignment = (DlAlignCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Center";
        dl.KaraokeEnabled = DlKaraoke.IsOn;
        dl.HideOnPaused = DlHideOnPaused.IsOn;
        dl.AlwaysShowBackground = DlAlwaysShowBg.IsOn;
        dl.HideOnFullscreen = DlHideFullscreen.IsOn;
        dl.ExcludeFromScreenCapture = DlExcludeCapture.IsOn;

        dl.FontFamily = DlFontMainCombo.SelectedItem as string ?? "Microsoft YaHei UI";
        dl.WesternFontFamily = NormalizeOptionalFont(DlFontWesternCombo.SelectedItem as string);
        dl.JapaneseFontFamily = NormalizeOptionalFont(DlFontJapaneseCombo.SelectedItem as string);
        dl.KoreanFontFamily = NormalizeOptionalFont(DlFontKoreanCombo.SelectedItem as string);
        dl.IsBold = DlBold.IsChecked == true;
        dl.IsItalic = DlItalic.IsChecked == true;

        dl.TextStrokeType = (DlStrokeTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";
        dl.TextShadowEnabled = DlShadow.IsOn;
        dl.TextOpacityMask = DlOpacityMask.IsChecked == true;
        if (double.TryParse((DlOpacityCombo.SelectedItem as ComboBoxItem)?.Tag as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var op))
            dl.LyricOpacity = Math.Clamp(op, 0.2, 1.0);
        dl.ScrollAnimationMode = (DlScrollAnimCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Fast";
        dl.LowPowerMode = (DlLowPowerCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";

        AppServices.Settings.NotifyDesktopLyricChanged();
    }

    private static string NormalizeOptionalFont(string? font) =>
        string.IsNullOrWhiteSpace(font) || font == FollowMainFontLabel ? string.Empty : font.Trim();

    private void CustomColorPickerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } btn) return;
        var dl = AppServices.Settings.Settings.DesktopLyric;
        string currentHex = key switch
        {
            "LyricColor" => dl.LyricColor,
            "LyricStrokeColor" => dl.LyricStrokeColor,
            "KaraokeColor" => dl.KaraokeColor,
            "KaraokeStrokeColor" => dl.KaraokeStrokeColor,
            "BackgroundColor" => dl.BackgroundColor,
            "BorderColor" => dl.BorderColor,
            _ => "#FFFFFFFF"
        };

        var picker = new ColorPicker
        {
            Color = ParseColor(currentHex),
            IsAlphaEnabled = true,
            IsAlphaSliderVisible = true,
            IsAlphaTextInputVisible = true,
            IsHexInputVisible = true,
            IsColorChannelTextInputVisible = true
        };

        void ApplyColor(Color c)
        {
            string hex = FormatHexArgb(c);
            dl.ThemePreset = "自定义";
            switch (key)
            {
                case "LyricColor": dl.LyricColor = hex; break;
                case "LyricStrokeColor": dl.LyricStrokeColor = hex; break;
                case "KaraokeColor": dl.KaraokeColor = hex; break;
                case "KaraokeStrokeColor": dl.KaraokeStrokeColor = hex; break;
                case "BackgroundColor": dl.BackgroundColor = hex; break;
                case "BorderColor": dl.BorderColor = hex; break;
            }
            SyncCustomColorBoxes();
            BuildThemePresetCards();
            AppServices.Settings.NotifyDesktopLyricChanged();
        }

        picker.ColorChanged += (_, args) => ApplyColor(args.NewColor);

        var doneBtn = new Button
        {
            Content = "完成",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["TealPillButtonStyle"]
        };
        var panel = new StackPanel { Spacing = 12, Children = { picker, doneBtn } };
        var flyout = new Flyout
        {
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = Math.Max(260, XamlRoot.Size.Height - 100),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }
        };
        doneBtn.Click += (_, _) => flyout.Hide();
        flyout.ShowAt(btn);
    }

    private void ResetLyricPosBtn_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.ResetDesktopLyricPosition();
        App.MainWindowInstance?.ShowToast("桌面歌词窗口位置已重置到屏幕底部居中。");
    }

    private void SaveNetworkBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = AppServices.Settings.Settings;
        s.XRealIP = string.IsNullOrWhiteSpace(TxtXRealIp.Text) ? null : TxtXRealIp.Text.Trim();
        s.ProxyUrl = string.IsNullOrWhiteSpace(TxtProxyUrl.Text) ? null : TxtProxyUrl.Text.Trim();
        s.DegradeHttp = ChkDegradeHttp.IsChecked == true;
        s.AutoRegisterAnonymous = ChkAutoAnon.IsChecked == true;
        s.BypassCheckTokenApi = ChkBypassCheckToken.IsChecked == true;
        s.AdditionalParametersJson = string.IsNullOrWhiteSpace(TxtAdditionalParams.Text) ? "{}" : TxtAdditionalParams.Text.Trim();
        AppServices.Settings.SaveSettings();
        App.MainWindowInstance?.ShowToast("网络与风控参数已保存并实时生效。", InfoBarSeverity.Success);
    }

    private async void AnnounceDeviceBtn_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = await AppServices.Netease.AnnounceDeviceAsync();
        App.MainWindowInstance?.ShowToast(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private static Color ParseColor(string hex)
    {
        try
        {
            hex = hex.Trim().TrimStart('#');
            if (hex.Length == 6) hex = "FF" + hex;
            if (hex.Length == 8)
            {
                return Color.FromArgb(
                    byte.Parse(hex[..2], NumberStyles.HexNumber),
                    byte.Parse(hex[2..4], NumberStyles.HexNumber),
                    byte.Parse(hex[4..6], NumberStyles.HexNumber),
                    byte.Parse(hex[6..8], NumberStyles.HexNumber));
            }
        }
        catch { }
        return Color.FromArgb(255, 44, 44, 44);
    }
}
