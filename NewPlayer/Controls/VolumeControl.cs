using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NewPlayer.Services;

namespace NewPlayer.Controls;

internal static class VolumeControl
{
    // Both pages live for the lifetime of the player. Only the open flyout
    // can send input, including when the other page is created for the first time.
    public static void Attach(Button button, Slider slider, TextBlock text, FontIcon icon, FontIcon? flyoutIcon = null)
    {
        var playback = AppServices.Playback;
        var dispatcher = button.DispatcherQueue;
        bool syncing = false;
        bool? lastExclusive = null;
        void Sync()
        {
            if (!dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(Sync);
                return;
            }
            if (syncing) return;
            syncing = true;
            try
            {
                double percent = playback.Volume * 100;
                if (Math.Abs(slider.Value - percent) > 0.0001) slider.Value = percent;
                text.Text = Math.Round(percent).ToString();
                string key = percent <= 0.1 ? "FluentFontIconVolume0" :
                    percent < 50 ? "FluentFontIconVolume1" : "FluentFontIconVolume2";
                string glyph = (string)Application.Current.Resources[key];
                if (icon.Glyph != glyph) icon.Glyph = glyph;
                if (flyoutIcon is not null && flyoutIcon.Glyph != glyph) flyoutIcon.Glyph = glyph;
                bool exclusive = playback.IsExclusiveAudioActive;
                if (lastExclusive != exclusive)
                {
                    lastExclusive = exclusive;
                    button.IsEnabled = slider.IsEnabled = !exclusive;
                    ToolTipService.SetToolTip(button, exclusive ? "音频直通（独占）模式下已禁用应用内音量调节" : "音量");
                }
            }
            finally { syncing = false; }
        }

        Sync();
        playback.VolumeChanged += Sync;
        playback.ExclusiveAudioStateChanged += _ => Sync();
        button.Flyout.Opening += (_, _) => Sync();
        button.Flyout.Closed += (_, _) => playback.FlushVolume();
        slider.Loaded += (_, _) => Sync();
        slider.ValueChanged += (_, args) =>
        {
            if (syncing || !slider.IsLoaded || !button.Flyout.IsOpen || playback.IsExclusiveAudioActive ||
                args.NewValue != slider.Value) return;
            playback.Volume = args.NewValue / 100;
        };
    }
}
