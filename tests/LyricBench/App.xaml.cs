using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Controls;
using NewPlayer.Models;

namespace LyricBench;

// Standalone real WinUI window, no audio, network, account or playback history.
// Build Release/x64 and run LyricBench.exe. Results are written beside the test executable.
public partial class App : Application
{
    private Window _window = null!;
    private readonly string _report = Path.Combine(AppContext.BaseDirectory, "measurements.tsv");
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Environment.GetCommandLineArgs().Contains("--check-hdr"))
        {
            var report = Path.Combine(AppContext.BaseDirectory, "hdr-check.txt");
            try
            {
                HdrInkChecks.Run();
                File.WriteAllText(report, "PASS  HDR glyph coverage, transparent background and scRGB brightness");
            }
            catch (Exception ex)
            {
                File.WriteAllText(report, ex.ToString());
                Environment.ExitCode = 1;
            }
            Exit();
            return;
        }

        var canvas = new Win2DLyricCanvas { ShowTranslation = true };
        _window = new Window
        {
            Content = new Grid
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 53, 36, 51)),
                Children = { canvas }
            }
        };
        _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(890, 910));
        bool closed = false;
        _window.Closed += (_, _) => { closed = true; canvas.Release(); };
        _window.Activate();
        File.WriteAllText(_report, "mode\twall_ms\tcpu_ms\tcpu_pct\tmax_callback_gap_ms\n");
        var clock = new Stopwatch();
        canvas.BindPositionProvider(() => clock.Elapsed);
        canvas.SetOverlayVisible(true);
        using var process = Process.GetCurrentProcess();
        foreach (var mode in new[] { "idle", "line", "word", "paused-wheel", "playing-wheel" })
        {
            if (closed) return;
            _window.Title = "NewPlayer · LyricBench · " + mode;
            var playing = mode is "word" or "line" or "playing-wheel";
            bool wheel = mode.EndsWith("wheel");
            canvas.SetLyrics(BuildLyrics(mode is "word" or "playing-wheel"));
            clock.Reset();
            if (playing) clock.Start();
            canvas.SetPlaying(playing);
            canvas.RefreshPosition();
            await Task.Delay(1000);
            if (closed) return;
            var watch = Stopwatch.StartNew();
            var cpu = process.TotalProcessorTime;
            long prev = 0, maxGap = 0, nextSample = 0, nextWheel = 0;
            while (watch.ElapsedMilliseconds < 7000)
            {
                if (closed) return;
                long elapsed = watch.ElapsedMilliseconds;
                maxGap = Math.Max(elapsed - prev, maxGap);
                prev = elapsed;
                if (playing && elapsed >= nextSample)
                {
                    canvas.SamplePosition(clock.Elapsed);
                    nextSample += 200;
                }
                if (wheel && elapsed >= nextWheel)
                {
                    canvas.ScrollBy(elapsed / 1400 % 2 == 0 ? -120 : 120);
                    nextWheel += 75;
                }
                await Task.Delay(wheel ? 30 : 50);
            }
            double ms = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            double pct = 100 * ms / watch.Elapsed.TotalMilliseconds / Environment.ProcessorCount;
            File.AppendAllText(_report, $"{mode}\t{watch.ElapsedMilliseconds}\t{ms:F1}\t{pct:F3}\t{maxGap}\n");
        }
        _window.Close();
    }

    private static ParsedLyrics BuildLyrics(bool words)
    {
        var lyrics = new ParsedLyrics();
        for (int i = 0; i < 120; i++)
        {
            string text = i % 4 == 1 ? "这是一句比较长的测试文字，用来验证自动换行后移动的距离" : $"第 {i+1} 行 · 顺着河岸看夜色";
            var line = new LyricLine { StartMs = 1500 * i, DurationMs = 1500, Text = text,
                Translation = i % 3 == 0 ? "Test translation with a second row" : null };
            if (words)
                for (int j = 0; j < text.Length; j++)
                    line.Syllables.Add(new() { Text = text[j].ToString(),
                        StartMs = line.StartMs + 1500 * j / text.Length, DurationMs = 1500 / text.Length });
            lyrics.Lines.Add(line);
        }
        return lyrics;
    }
}
