using System.Text.Json;
using HyPlayer.NeteaseApi;
using HyPlayer.NeteaseApi.ApiContracts;
using HyPlayer.NeteaseApi.ApiContracts.Song;
using NewPlayer.Services;
using Item = HyPlayer.NeteaseApi.ApiContracts.Song.SongUrlResponse.SongUrlItem;

int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

Item Make(string? level, int code = 200, bool url = true, bool trial = false, string? variant = null) =>
    new() { Id = "42", Level = level, Code = code, Url = url ? "https://example.invalid/test" : null,
        BitRate = "2000000", Time = 180000, FreeTrialInfo = trial ? new Item.FreeTrialInfoData() : null, ImmerseType = variant };

QualityResult Eval(string level, params Item[] data) =>
    SongQualityCheck.Evaluate(new SongUrlResponse { Code = 200, SongUrls = data }, "42", 180000, level);

foreach (var tier in new[] { "hires", "jymaster", "jyeffect", "sky" })
{
    var other = Eval(tier, Make("lossless"));
    Check(!other.CanSwitch && other.State == QualityState.DifferentLevel && other.Description == "返回无损音质", tier + " downgrade");
    Check(Eval(tier, Make(tier, variant: "c51")) is { CanSwitch: true, State: QualityState.Matched }, tier + " matched");
}

Check(Eval("hires", Make(null, 404, false)) is { CanSwitch: false, Description: "无链接 (404)" }, "404");
Check(Eval("sky", Make(null, -110, false)).State == QualityState.NoResource, "-110");
Check(Eval("jymaster", Make("jymaster", url: false)).State == QualityState.NoResource, "empty URL");
Check(Eval("hires", Make("hires", trial: true)) is { CanSwitch: false, State: QualityState.Trial }, "trial");
Check(Eval("hires", Make(null)) is { CanSwitch: false, State: QualityState.Unknown }, "missing level, high bitrate");
Check(Eval("hires", Make("hires"), Make("hires")).State == QualityState.Unknown, "duplicate ID");
Check(Eval("hires", Make(" HIRES ")).CanSwitch, "normalize level");
Check(Eval("sky", Make("sky", variant: "other")) is { CanSwitch: false, State: QualityState.DifferentVariant }, "wrong mix");
Check(Eval("sky", Make("sky")) is { CanSwitch: true, State: QualityState.SkyVariantUnknown }, "unspecified mix");
var shortItem = Make("hires");
shortItem.Time = 30000;
Check(!Eval("hires", shortItem).CanSwitch, "duration mismatch");
Check(SongQualityCheck.HasSky(JsonSerializer.Deserialize<SongMusicDetailDataDto>("""{"sks":[{"br":800000}]}""")!), "sks only");
Check(!SongQualityCheck.HasSky(JsonSerializer.Deserialize<SongMusicDetailDataDto>("""{"sks":[null,{}]}""")!), "empty sks");
Check(SongQualityCheck.CanPersist("hires", "hires", false), "persist exact");
Check(!SongQualityCheck.CanPersist("hires", "lossless", false), "no mislabeled fallback");
Check(!SongQualityCheck.CanPersist("hires", null, false), "no unlabeled audio");
Check(!SongQualityCheck.CanPersist("hires", "hires", true), "no trial");

static async Task<string> BuildSongUrlCookieHeaderAsync(Action<ApiHandlerOption> configure)
{
    var option = new ApiHandlerOption();
    configure(option);
    var api = NeteaseApis.SongUrlApi;
    api.Request = new SongUrlRequest { Id = "3316968660", Level = "hires" };
    await api.MapRequest(option);
    using var msg = await api.GenerateRequestMessageAsync(option);
    return msg.Headers.TryGetValues("Cookie", out var values) ? string.Join("; ", values) : string.Empty;
}

var qrCookies = await BuildSongUrlCookieHeaderAsync(o => o.Cookies["MUSIC_U"] = "stub");
Check(qrCookies.Contains("os=android", StringComparison.Ordinal) &&
      qrCookies.Contains("appver=8.10.10", StringComparison.Ordinal) &&
      qrCookies.Contains("versioncode=140", StringComparison.Ordinal),
      "QR login session emits EApi client identity cookies");

var carCookies = await BuildSongUrlCookieHeaderAsync(o =>
{
    o.Cookies["MUSIC_U"] = "stub";
    o.Cookies["os"] = "andrcar";
});
Check(carCookies.Contains("os=android", StringComparison.Ordinal) &&
      !carCookies.Contains("os=andrcar", StringComparison.Ordinal),
      "SongUrlApi overrides andrcar ceiling cookie");

var customEApiHeaderCookies = await BuildSongUrlCookieHeaderAsync(o =>
{
    o.AdditionalParameters.EApiHeaders["appver"] = "9.2.35";
    o.AdditionalParameters.EApiHeaders["versioncode"] = "9002035";
});
Check(customEApiHeaderCookies.Contains("appver=9.2.35", StringComparison.Ordinal) &&
      customEApiHeaderCookies.Contains("versioncode=9002035", StringComparison.Ordinal),
      "EApiHeaders custom version syncs to Cookie header");

var customCookieOverride = await BuildSongUrlCookieHeaderAsync(o =>
{
    o.AdditionalParameters.Cookies["os"] = "ios";
    o.AdditionalParameters.Cookies["appver"] = "9.2.35";
});
Check(customCookieOverride.Contains("os=ios", StringComparison.Ordinal) &&
      customCookieOverride.Contains("appver=9.2.35", StringComparison.Ordinal),
      "AdditionalParameters.Cookies retains highest precedence");

Console.WriteLine($"Passed {checks} offline quality checks.");
