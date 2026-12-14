using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Data;
using NewPlayer.Services;

namespace NewPlayer.Controls;

/// <summary>One-way clock updates. A drag previews the time and commits once on release.</summary>
internal sealed class PlaybackTimeline
{
    private readonly Slider _slider;
    private readonly Action<string, string> _setText;
    private bool _dragging;
    private bool _insideBar;
    private ProgressBar? _staticBar;
    private bool _trackVisible;
    private ImmersiveRail? _rail;
    private bool _updating;
    private int _lastSecond = -1, _lastDuration = -1;

    public PlaybackTimeline(Slider slider, Action<string, string> setText)
    {
        _slider = slider;
        _setText = setText;
        slider.StepFrequency = 0.1;
        slider.SmallChange = 5;
        slider.LargeChange = 15;
        slider.IsThumbToolTipEnabled = true;
        slider.ThumbToolTipValueConverter = new TimeLabel();
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _dragging = true;
            ShowBarSlider();
        }), true);
        slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Commit()), true);
        slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => Commit()), true);
        slider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => Reset()), true);
        slider.ValueChanged += (_, e) =>
        {
            _rail?.SetPosition(slider.Value / slider.Maximum);
            if (_updating) return;
            ShowTime(e.NewValue, slider.Maximum);
            if (!_dragging) AppServices.Playback.Seek(TimeSpan.FromSeconds(e.NewValue));
        };
    }

    public void AttachBar(FrameworkElement bar, ProgressBar progress)
    {
        _staticBar = progress;
        bar.PointerEntered += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
            _insideBar = true;
            ShowBarSlider();
        };
        bar.PointerExited += (_, _) => { _insideBar = false; ShowBarSlider(); };
        _slider.GotFocus += (_, _) => ShowBarSlider();
        _slider.LostFocus += (_, _) => ShowBarSlider();
    }

    private void ShowBarSlider()
    {
        if (_staticBar is null) return;
        // Keep the native slider in layout for first-contact taps and keyboard focus.
        // Switching the entire control lets WinUI animate the inner thumb and track states.
        bool interactive = _trackVisible && _slider.IsEnabled &&
            (_insideBar || _dragging || _slider.FocusState == FocusState.Keyboard);
        _staticBar.Opacity = _trackVisible && !interactive ? 1 : 0;
        _slider.Opacity = interactive ? 1 : 0;
        _slider.IsHitTestVisible = _trackVisible && _slider.IsEnabled;
    }

    public void AttachRail(Grid surface)
    {
        _slider.IsThumbToolTipEnabled = false;
        _rail = new ImmersiveRail(surface, _slider, () => _dragging = true, Commit, Reset);
    }

    public void AttachRailHdrGlow(FrameworkElement coordHost, Func<bool> hdrActiveProvider, Action<bool, Windows.Foundation.Rect, float, float, bool> callback) =>
        _rail?.AttachHdrGlow(coordHost, hdrActiveProvider, callback);

    public void RefreshRailGlow() => _rail?.RefreshGlow();

    public void ReleaseRail() => _rail?.Dispose();

    private void Commit()
    {
        if (!_dragging) return;
        _dragging = false;
        ShowBarSlider();
        AppServices.Playback.Seek(TimeSpan.FromSeconds(_slider.Value));
    }

    public void Reset()
    {
        _dragging = false;
        ShowBarSlider();
        _lastSecond = -1;
        Update();
    }

    public TimeSpan Update()
    {
        var playback = AppServices.Playback;
        var time = playback.Position;
        if (_dragging) return time;
        double duration = playback.Duration.TotalSeconds;
        double position = Math.Clamp(time.TotalSeconds, 0, duration);
        _updating = true;
        try
        {
            bool haveTrack = duration > 0 && playback.CurrentTrack is not null;
            bool canSeek = haveTrack && (playback.CurrentQualityLabel is not null ||
                (_staticBar is not null && playback.IsPreview));
            if (_trackVisible != haveTrack || _slider.IsEnabled != canSeek)
            {
                _trackVisible = haveTrack;
                _slider.IsEnabled = canSeek;
                ShowBarSlider();
            }
            if (_slider.Maximum != Math.Max(1, duration)) _slider.Maximum = Math.Max(1, duration);
            if (_rail is not null) _rail.IsEnabled = _slider.IsEnabled;
            _slider.Value = position;
            _rail?.SetPosition(position / _slider.Maximum);
        }
        finally { _updating = false; }
        ShowTime(position, duration);
        return time;
    }

    private void ShowTime(double seconds, double duration)
    {
        if (_lastSecond == (int)seconds && _lastDuration == (int)duration) return;
        _lastSecond = (int)seconds;
        _lastDuration = (int)duration;
        _setText(Format(_lastSecond), Format(_lastDuration));
    }

    private sealed class TimeLabel : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            value is double seconds ? Format((int)seconds) : string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

    private static string Format(int seconds) => TimeSpan.FromSeconds(seconds)
        .ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}
