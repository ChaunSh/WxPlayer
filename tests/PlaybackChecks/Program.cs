using NewPlayer.Controls;
using NewPlayer.Models;
using NewPlayer.Services;

// Run with dotnet run --project tests/PlaybackChecks. No audio device or user session required.
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

Check(AccentRgb.Parse(null) is null && AccentRgb.Parse("blue") is null &&
    AccentRgb.Parse("#12x456") is null && AccentRgb.Parse("#12345678") is null, "Invalid accent fallback");
foreach (string value in new[] { "#000000", "#ffffff", "#4Db6AC", "#FF4800", "#0000FF", "#ffff00" })
{
    var color = AccentRgb.Parse(value)!.Value;
    Check(color.Hex == value.ToUpperInvariant() && color.ForTheme(false).Luminance <= 0.17 &&
          color.ForTheme(true).Luminance >= 0.32, "Custom accent color and contrast");
}
Console.WriteLine("PASS  Accent parsing, invalid values and light/dark contrast");

var noise = DitherTile.Create();
Check(noise.Length == DitherTile.Side * DitherTile.Side * 4 &&
    noise.SequenceEqual(DitherTile.Create()), "Screen-space dither must stay still");
var levels = new int[4];
for (int i = 0; i < noise.Length; i += 4)
{
    Check(noise[i] <= 3 && noise[i] == noise[i + 1] && noise[i] == noise[i + 2] && noise[i + 3] == 6,
        "Bounded, neutral premultiplied dither");
    levels[noise[i]]++;
}
double mean = levels.Select((count, value) => (double)count * value).Sum() / levels.Sum();
Check(levels.All(n => n > 0) && Math.Abs(mean - 1.5) < 0.02, "Dither must be balanced");
Console.WriteLine("PASS  Stable, color-neutral background dither and balanced brightness");

var pane = new PlayerPaneState();
Check(pane.Mode == PlayerDisplayMode.Both && pane.LyricsVisible && pane.ControlsVisible && !pane.QueueVisible, "Initial both mode");
pane.ToggleLyrics();
Check(pane.Mode == PlayerDisplayMode.LyricsOnly && pane.LyricsVisible && !pane.ControlsVisible && pane.LyricsOnlyActive, "Cycle to lyrics-only");
pane.ToggleQueue();
Check(pane.QueueVisible && pane.ControlsVisible && !pane.LyricsVisible && !pane.LyricsOnlyActive, "Queue over lyrics-only shows controls and queue");
pane.ToggleQueue();
Check(pane.Mode == PlayerDisplayMode.LyricsOnly && pane.LyricsOnlyActive && !pane.QueueVisible, "Close queue restores lyrics-only");
pane.ToggleLyrics();
Check(pane.Mode == PlayerDisplayMode.ControlsOnly && !pane.HasSidePane && pane.ControlsVisible, "Cycle to controls-only");
pane.ToggleQueue();
Check(pane.QueueVisible && !pane.LyricsVisible && pane.ControlsVisible, "Queue over controls-only");
pane.ToggleQueue();
Check(!pane.HasSidePane && pane.Mode == PlayerDisplayMode.ControlsOnly, "Close queue back to controls-only");
pane.ToggleQueue();
pane.ToggleLyrics();
Check(pane.Mode == PlayerDisplayMode.Both && pane.LyricsVisible && !pane.QueueVisible, "Lyrics button from queue in controls-only restores both");
Console.WriteLine("PASS  3-state lyrics (both / lyrics-only / controls-only) and queue transitions");

var lyrics = new ParsedLyrics { Lines = [new() { StartMs = 200 }, new() { StartMs = 1000 }, new() { StartMs = 1800 }] };
Check(lyrics.FindActiveLineIndex(199) == -1 && lyrics.FindActiveLineIndex(200) == 0 &&
      lyrics.FindActiveLineIndex(999) == 0 && lyrics.FindActiveLineIndex(1000) == 1, "Lyric boundaries");

foreach (int hz in new[] { 60, 75, 90, 120, 144, 165, 240 })
{
    var clock = new LyricFrameClock();
    double now = 0;
    int reads = 0;
    double nextSample = 0;
    long previous = -1;
    for (int i = 0; i <= hz * 4; i++)
    {
        now = i / (double)hz;
        if (now >= nextSample)
        {
            clock.Sample(now, TimeSpan.FromSeconds(now));
            nextSample += 0.2;
            reads++;
        }
        long current = clock.Read(now, true);
        Check(current > previous && Math.Abs(current - 1000 * now) <= 1.01, $"Non-monotonic time at {hz} Hz");
        previous = current;
    }
    Check(reads <= 21, "Too many samples");
    foreach (double target in new double[] { 1, 100, 500, 1500 })
    {
        double pos = target - 1, speed = 0;
        for (int frame = 0; frame < hz * 2; frame++)
        {
            double before = pos;
            LyricFrameClock.Advance(ref pos, ref speed, target, 1d / hz);
            Check(pos >= before && pos <= target, $"Spring overshoot at {hz} Hz on row {target}");
            if (frame == hz / 4 - 1)
            {
                double t = (frame + 1d) / hz;
                double expected = target - (1 + 13 * t) * Math.Exp(-13 * t);
                Check(Math.Abs(pos - expected) < 0.002, $"Refresh-dependent position at {hz} Hz");
            }
        }
        Check(pos == target && speed == 0, $"Unsettled spring at {hz} Hz on row {target}, position {pos}, speed {speed}");
    }
    Console.WriteLine($"PASS  {hz} Hz simulation, {reads} timer samples for {hz * 4 + 1} frames");
}

// A single slow frame should produce the same spring position as several short frames.
double p1 = 0, p2 = 0, v1 = 0, v2 = 0;
foreach (double frame in new[] { 0.016, 0.013, 0.070, 0.008, 0.033, 0.020 })
    LyricFrameClock.Advance(ref p1, ref v1, 3, frame);
for (int i = 0; i < 16; i++) LyricFrameClock.Advance(ref p2, ref v2, 3, 0.010);
Check(Math.Abs(p1 - p2) < 1e-8 && Math.Abs(v1 - v2) < 1e-8, "Late frame recovery");

var jitter = new LyricFrameClock();
double sampleTime = 0;
TimeSpan QuantizedTime() => TimeSpan.FromMilliseconds(Math.Floor(sampleTime * 1000 / 40) * 40);
long prior = -1;
for (int i = 0; i < 720; i++)
{
    sampleTime = i / 144d;
    if (i % 29 == 0) jitter.Sample(sampleTime, QuantizedTime());
    long value = jitter.Read(sampleTime, true);
    Check(value >= prior && Math.Abs(value - sampleTime * 1000) <= 41, "Quantized media clock jitter");
    prior = value;
}
Console.WriteLine("PASS  Delayed frames and coarse media timestamps");

var timeline = new LyricFrameClock();
timeline.Sample(0, TimeSpan.FromSeconds(30));
Check(timeline.Read(0, true) == 30000, "Initial sync");
timeline.Sample(0.035, TimeSpan.FromMilliseconds(30035));
Check(timeline.Read(0.035, false) == 30035 && timeline.Read(0.21, false) == 30035, "Pause");
timeline.Sample(0.22, TimeSpan.FromSeconds(3));
Check(timeline.Read(0.22, false, sync: true) == 3000, "Seek while paused");
timeline.Sample(0.23, TimeSpan.FromSeconds(11));
Check(timeline.Read(0.23, true) == 11000, "Resume");
timeline.Sample(0.24, TimeSpan.FromSeconds(70));
Check(timeline.Read(0.24, true, sync: true) == 70000, "Seek while playing");
timeline.Sample(23.24, TimeSpan.FromSeconds(93));
Check(timeline.Read(23.24, true) == 93000, "Return after a long delay");
Console.WriteLine("PASS  Lyric boundaries, pause, seek, resume and resynchronization");

var paused = new LyricFrameClock();
paused.Sample(0, TimeSpan.FromSeconds(12));
for (int i = 0; i < 720; i++) Check(paused.Read(i / 144d, false) == 12000, "Paused position drifted");
paused.Sample(5, TimeSpan.FromSeconds(42));
Check(paused.Read(5, false, sync: true) == 42000, "Paused seek after scrolling");

foreach (int hz in new[] { 60, 90, 120, 144, 240 })
{
    var scroll = new LyricScroll();
    scroll.Track(30, true);
    for (int i = 0; i < 12; i++) scroll.Wheel(-120, 100, 0);
    scroll.Track(0, false);
    Check(scroll.Position == 30, "A rapid wheel burst snapped to the end of the gesture");
    scroll.Advance(1d / hz);
    double firstFrame = scroll.Position;
    Check(firstFrame is > 30 and < 44, "Paused wheel did not advance continuously");
    scroll.Wheel(120, 100, 0.1);
    scroll.Advance(1d / hz);
    Check(scroll.Position < firstFrame, "Reverse input was blocked by pending travel");

    // Keep the media clock frozen for half the gesture, then change the active line.
    for (int i = 0; i < 5 * hz; i++)
    {
        double now = (double)i / hz;
        scroll.Wheel(-4, 150, now);
        double priorLine = scroll.Position;
        scroll.Track(i < 2 * hz ? 0 : 90, false);
        scroll.Advance(1d / hz);
        Check(scroll.Position > priorLine && scroll.Position < 90, "A wheel frame stalled or followed playback");
    }
    Check(scroll.Remaining(5) > 3.4 && scroll.Remaining(8.5) == 0, "Idle deadline ignored the last wheel event");
    scroll.Follow();
    scroll.Track(0, false);
    Check(!scroll.Browsing && scroll.Position == 0 && !scroll.Moving, "Return to current lyric failed");
    scroll.Wheel(120, 5, 12);
    scroll.Advance(0.01);
    Check(scroll.Position == 0, "Wheel before start");
    scroll.Wheel(-1000, 5, 13);
    scroll.Track(0, true);
    Check(scroll.Position == 4, "Reduced motion and wheel after end");
}
Console.WriteLine("PASS  Paused and playing wheel bursts, reversal, browsing timeout and bounds");

const string original = "[00:01.000]one\n[00:04.000]two";
const string meta = "{\"t\":1000,\"c\":[{\"tx\":\"producer\"}]}";
var noExtras = LyricParser.Parse(original, meta + "\n[00:03.000]  ", "[00:01.650]mismatch", null, null, null);
Check(!noExtras.HasTranslation && !noExtras.HasRomaji, "Credits, blank or unaligned lines exposed a language toggle");
var translated = LyricParser.Parse(original, "[00:03.980]second", null, null, null, null);
Check(translated.HasTranslation && !translated.HasRomaji && translated.Lines[1].Translation == "second", "Translation only");
var romanized = LyricParser.Parse(original, null, "[00:01]ichi", null, null, null);
Check(!romanized.HasTranslation && romanized.HasRomaji && romanized.Lines[0].Romaji == "ichi", "Romaji only");
var both = LyricParser.Parse(original, "[00:01]first", "[00:01]ichi", "[1000,500](1000,500,0)one",
    "[00:01]YRC", "[00:08]unmatched");
Check(both.HasTranslation && both.HasRomaji && both.Lines[0].Translation == "YRC" &&
    both.Lines[0].Romaji == "ichi", "YRC preference and language fallback");
var empty = LyricParser.Parse(null, "[00:01]first", "[00:01]ichi", null, null, null);
Check(!empty.HasTranslation && !empty.HasRomaji, "Instrumental track showed stale toggles");
Console.WriteLine("PASS  Instrumental, translation only, romaji only, both, mismatches and metadata");

Check(!noExtras.Lines[0].HasTimedWords && noExtras.Lines[0].HighlightProgress(999) == 0 &&
    noExtras.Lines[0].HighlightProgress(1000) == 1, "LRC must light up as a whole line");
Check(!both.Lines[0].HasTimedWords && both.Lines[0].HighlightProgress(1100) == 1, "Whole-line YRC");
var mixed = LyricParser.Parse(null, null, null,
    "[1000,1000](1000,500,0)A(1500,500,0)B\n[2000,1000](2000,1000,0)A(2000,1000,0)B\n[3000,1000](3000,0,0)A(3500,0,0)B", null, null);
Check(mixed.Lines[0].HasTimedWords && mixed.Lines[0].HighlightProgress(1250) == 0.25 &&
    mixed.Lines[0].HighlightProgress(1750) == 0.75, "Valid word timing");
Check(!mixed.Lines[1].HasTimedWords && !mixed.Lines[2].HasTimedWords &&
    mixed.Lines[1].HighlightProgress(2000) == 1 && mixed.Lines[2].HighlightProgress(3000) == 1, "Identical or blank timing");
Console.WriteLine("PASS  Whole-line highlighting and timed words in mixed lyrics");

var band = new LyricSweep(5, 29);
band.Append(1000, 1400, 0, 80);
band.Append(1550, 1750, 80, 140);
Check(band.Position(900) == 0 && band.Position(1200) == 40 && band.Position(1480) == 80 &&
      band.Position(1650) == 110 && band.Position(1750) == 140, "Word spans and pauses");
var wrapped = new LyricSweep(34, 29);
wrapped.Append(1750, 2000, 0, 55);
Check(wrapped.Position(1650) == 0 && wrapped.Position(1875) == 27.5 && band.Position(1875) == 140,
      "Wrapped lyric timing and independent masks");
Check(band.Position(1700) > band.Position(1300) && band.Position(1300) == 60, "Backward seek into a syllable");
Console.WriteLine("PASS  Compositor sweep clips, rests, wrapped words and backward seeks");

// A missing credit is plain text. A later unambiguous result upgrades only that artist.
long ticks = 0;
bool available = false;
int queries = 0;
TrackItem? catalog = null;
var resolver = new ArtistLinks(id => { queries++; return Task.FromResult(catalog); },
    _ => Task.FromResult<string?>(null), _ => Task.FromResult(available), () => ticks);
var tagged = new TrackItem { Id = "33", Credits = [new("11", "A / B"), new("0", "C")] };
Check(resolver.CanOpen(tagged.Credits[0]) && !resolver.CanOpen(tagged.Credits[1]), "Mixed credits");
foreach (string invalid in new[] { "", " ", "0", "-1", "null", "N/A", "000" })
    Check(!resolver.CanOpen(new ArtistCredit(invalid, "name")), "Unusable artist ID");
await resolver.RefreshAsync(tagged);
await resolver.RefreshAsync(tagged);
Check(queries == 1 && !resolver.CanOpen(tagged.Credits[1]), "Missing IDs should back off");
ticks += 121000;
catalog = new() { Credits = [new("23", "C"), new("24", "C")] };
await resolver.RefreshAsync(tagged);
Check(!resolver.CanOpen(tagged.Credits[1]), "Ambiguous name must not link");
ticks += 121000;
catalog = new() { Credits = [new("23", "C")] };
await resolver.RefreshAsync(tagged);
Check(tagged.Credits[0].Id == "11" && tagged.Credits[1].Id == "23" && resolver.CanOpen(tagged.Credits[1]),
    "Recovered name should link without disturbing other credits");
resolver.Report("23", false);
Check(!resolver.CanOpen(tagged.Credits[1]), "Known unavailable artist kept a hyperlink");
ticks += 121000;
await resolver.RefreshAsync(tagged);
Check(!resolver.CanOpen(tagged.Credits[1]), "A timeout alone restored a broken hyperlink");
available = true;
ticks += 121000;
await resolver.RefreshAsync(tagged);
Check(resolver.CanOpen(tagged.Credits[1]), "Temporarily unavailable artist never retried");
Console.WriteLine("PASS  Missing, ambiguous and recovered artist metadata");

var hdr = LyricLuminance.Resolve(true, 600, 200, 1000);
Check(hdr.IsHdr && hdr.PaperWhite == 2.5f && hdr.Highlight == 7.5f, "Linear scRGB white levels");
Check(hdr.HighlightColor == new System.Numerics.Vector4(7.5f, 7.5f, 7.5f, 1f) &&
      LyricLuminance.Resolve(false, 600, 200, 1000).HighlightColor is null,
      "Pass the unclamped scRGB color to the glyphs only on an HDR display");
Check(LyricLuminance.Resolve(true, 2000, 160, 640).Highlight == 8f, "Respect display limit");
Check(LyricLuminance.Resolve(true, 5000, 160, 0).Highlight == 25f, "Bound requests even without peak info");
Check(!LyricLuminance.Resolve(false, 600, 200, 1000).IsHdr &&
      !LyricLuminance.Resolve(true, 100, 200, 1000).IsHdr &&
      !LyricLuminance.Resolve(true, 600, double.NaN, 1000).IsHdr &&
      !LyricLuminance.Resolve(true, 600, 200, 180).IsHdr, "SDR fallback and low brightness");
var orange = LyricLuminance.LinearColor(255, 128, 0, 128, hdr.Highlight);
Check(orange.X == hdr.Highlight && orange.Y > 1.61f && orange.Y < 1.63f &&
      orange.Z == 0 && orange.W == 128 / 255f, "Linear colored highlight with unchanged alpha");
Console.WriteLine("PASS  HDR target, monitor peak, SDR fallback and desktop theme colors");

var pool = new TrackMetadataPool();
var singer = pool.Artist("17", "歌手");
Check(ReferenceEquals(singer, pool.Artist("17", "歌手")), "Share identical artist");
Check(pool.Artist("17", "別名").Name == "別名" && pool.Artist("0", "歌手").Id == "0", "Preserve alternate credits");
var albumTrack = new TrackItem { AlbumId = "11", AlbumName = "同一张专辑", CoverUrl = "test", Credits = [singer] };
var alternate = new TrackItem { AlbumId = "11", AlbumName = new string(albumTrack.AlbumName.ToCharArray()), CoverUrl = "other" };
pool.ShareAlbum(albumTrack);
pool.ShareAlbum(alternate);
Check(ReferenceEquals(albumTrack.AlbumName, alternate.AlbumName) && alternate.CoverUrl == "other", "Album fields");
Console.WriteLine("PASS  Playlist metadata reuse preserves alternate names and covers");

var scratch = Directory.CreateTempSubdirectory("WxPlayerChecks-");
try
{
    string path = Path.Combine(scratch.FullName, "queue.json");
    var opts = new System.Text.Json.JsonSerializerOptions { IgnoreReadOnlyProperties = true };
    JsonFile.Write(path, new QueueSnapshot { Tracks = Enumerable.Repeat(albumTrack, 500).ToList(), CurrentIndex = 123 }, opts);
    var snapshot = JsonFile.Read<QueueSnapshot>(path, opts)!;
    Check(snapshot.Tracks.Count == 500 && snapshot.CurrentIndex == 123 && snapshot.Tracks[499].Credits[0] == singer,
        "Large Unicode playback queue round trip");
    JsonFile.Write(path, new AppSettings { EnableHdrLyrics = true, HdrLyricNits = 950, AudioBufferSeconds = 6, PreloadNextTrack = false }, opts);
    try { JsonFile.Write(path, double.NaN); } catch (ArgumentException) { }
    Check(JsonFile.Read<AppSettings>(path, opts) is { EnableHdrLyrics: true, HdrLyricNits: 950, AudioBufferSeconds: 6, PreloadNextTrack: false }
        && scratch.GetFiles().Length == 1, "A failed write must preserve settings and remove temporary file");
    File.WriteAllText(path, "{}", System.Text.Encoding.UTF8);
    Check(JsonFile.Read<AppSettings>(path, opts) is
        { EnableHdrLyrics: false, HdrLyricNits: 600, AudioBufferSeconds: 3, PreloadNextTrack: true,
          PlaybackIgnoredQualities.Length: 0, DownloadIgnoredQualities.Length: 0,
          EnableLoudnessNormalization: false, EnableExclusiveAudio: false },
        "Default settings and UTF-8 BOM");
    JsonFile.Write(path, new AppSettings
    {
        PreferredQuality = "jymaster", DownloadQuality = "hires",
        PlaybackIgnoredQualities = ["sky", "jyeffect"], DownloadIgnoredQualities = ["standard"]
    }, opts);
    var savedQualities = JsonFile.Read<AppSettings>(path, opts)!;
    var playQuality = savedQualities.PlaybackQualityPreference;
    var downloadQuality = savedQualities.DownloadQualityPreference;
    Check(playQuality.Preferred == "jymaster" && !playQuality.IsIgnored("jymaster") &&
        playQuality.IsIgnored(" SKY ") && !downloadQuality.IsIgnored("sky") &&
        !playQuality.IsIgnored("standard") && downloadQuality.IsIgnored("standard"),
        "Separate playback and download exclusions survive settings reload");
    Check(playQuality.NextLower("jymaster", null) == "hires" &&
        playQuality.NextLower("jymaster", "jyeffect") == "hires" &&
        playQuality.NextLower("hires", "sky") == "lossless" &&
        downloadQuality.NextLower("hires", null) == "lossless" &&
        downloadQuality.NextLower("higher", null) is null &&
        downloadQuality.NextLower("hires", "standard") is null,
        "Skip consecutive exclusions, descend from the actual result and stop before ignored standard");
    savedQualities.PlaybackIgnoredQualities = [];
    Check(savedQualities.PlaybackQualityPreference != playQuality &&
        savedQualities.PlaybackQualityPreference.NextLower("jymaster", null) == "sky" &&
        savedQualities.DownloadQualityPreference == downloadQuality,
        "Changing playback exclusions invalidates old preloads without changing download preferences");
    Console.WriteLine("PASS  Streamed queue, settings persistence, interrupted write, HDR and audio defaults");

    File.WriteAllText(path, """{"EnableLoudnessNormalization":true,"LoudnessNormalizationMode":"WholeTrack","LoudnessTargetDb":-20}""");
    Check(JsonFile.Read<AppSettings>(path, opts) is { EnableLoudnessNormalization: true, EnableExclusiveAudio: false },
        "Existing normalization preference survives removal of the local analyzer settings");
}
finally
{
    foreach (var file in scratch.GetFiles()) file.Delete();
    scratch.Delete();
}

{
    static float Gain(string? level, float? db, float? peak) =>
        new SongStream("track", level, false, db, peak).GetAudioGain();

    foreach (var level in new[] { "standard", "higher", "exhigh", "lossless", "HiRes", "jymaster" })
        Check(Math.Abs(Gain(level, -9.006f, 1f) - Math.Pow(10, -9.006 / 20)) < 1e-6,
            $"Convert NetEase dB correction at {level}");
    foreach (var level in new[] { null, "", "sky", "jyeffect", "unknown" })
        Check(Gain(level, -8, 1) == 1f, "Unsupported and unknown tiers use unity gain");

    Check(Gain("lossless", null, 1f) == 1f && Gain("lossless", float.NaN, 1f) == 1f &&
          Gain("lossless", float.NegativeInfinity, 1f) == 1f, "Missing and invalid gain");
    foreach (var peak in new float?[] { null, 0, -1, 4.1f, float.NaN, float.PositiveInfinity })
    {
        Check(Gain("hires", 6, peak) == 1f, "Missing or invalid peak must prevent amplification");
        Check(Math.Abs(Gain("hires", -6, peak) - Math.Pow(10, -6d / 20)) < 1e-6,
            "Attenuation is allowed without peak data");
    }
    Check(Math.Abs(Gain("standard", 6, 0.5f) * 0.5f - Math.Pow(10, -1d / 20)) < 1e-6,
        "Apply one dB of peak headroom");
    Check(Math.Abs(Gain("lossless", -100, null) - Math.Pow(10, -24d / 20)) < 1e-6 &&
          Math.Abs(Gain("lossless", 100, 0.1f) - Math.Pow(10, 12d / 20)) < 1e-6,
        "Constrain provider gain to the supported range");
    Console.WriteLine("PASS  NetEase per-stream gain, peak headroom and supported tiers");
}
