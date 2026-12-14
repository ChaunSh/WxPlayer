using HyPlayer.NeteaseApi.ApiContracts.Song;

namespace NewPlayer.Services;

public enum QualityState
{
    Matched,              // 同档、有链接、无试听标记且无明显时长冲突
    SkyVariantUnknown,    // 同为 sky，但响应模型未提供子类型
    DifferentVariant,     // sky 子类型与请求不同
    DifferentLevel,       // 收到其他音质（不推断账号权限）
    Trial,                // 明确的试听标记
    NoResource,           // 此次曲目无可用链接
    Unknown               // 异常、缺字段、时长存疑或 ID 无法唯一匹配
}

public sealed record QualityResult(
    string SongId,
    string Requested,
    QualityState State,
    string? Returned = null,
    int? ItemCode = null,
    string? Variant = null)
{
    // The switch requests a sky tier, not a user-selectable speaker configuration.
    public bool CanSwitch => State is QualityState.Matched or QualityState.SkyVariantUnknown;

    public string Description => State switch
    {
        QualityState.DifferentLevel when !string.IsNullOrWhiteSpace(Returned) =>
            $"返回{NewPlayer.Models.AudioQualityHelper.ToChineseName(Returned)}",
        QualityState.NoResource => $"无链接 ({ItemCode})",
        QualityState.Trial => "仅试听",
        QualityState.Matched => "已匹配",
        QualityState.SkyVariantUnknown => "沉浸声子类型未知",
        QualityState.DifferentVariant => "沉浸声子类型不同",
        _ => "未能确认"
    };
}

public sealed record SongQualityReport(
    string SongId,
    long DurationMs,
    HashSet<string> CatalogLevels,
    Dictionary<string, QualityResult> TierResults)
{
    private readonly long _created = Environment.TickCount64;
    public bool IsExpired => Environment.TickCount64 - _created >= 120_000;
}

/// <summary>
/// Per-song quality evaluator aligned with HyPlayer-Quality/QualityCheck.cs:
/// distinguishes "catalog lists this tier" from "current session actually received this exact tier".
/// </summary>
public static class SongQualityCheck
{
    public static bool HasSky(SongMusicDetailDataDto data) =>
        data.Sky is not null || (data.SkyVariants is { ValueKind: System.Text.Json.JsonValueKind.Array } variants &&
            variants.EnumerateArray().Any(x => x.ValueKind == System.Text.Json.JsonValueKind.Object && x.EnumerateObject().Any()));

    public static bool CanPersist(string requested, string? returned, bool trial) =>
        !trial && !string.IsNullOrWhiteSpace(returned) &&
        string.Equals(requested, returned, StringComparison.OrdinalIgnoreCase);

    public static QualityResult Evaluate(
        SongUrlResponse? response,
        string id,
        long durationMs,
        string requested,
        string expectedVariant = "c51")
    {
        var unknown = new QualityResult(id, requested, QualityState.Unknown);
        if (response?.Code != 200 || response.SongUrls is null) return unknown;

        var matches = response.SongUrls.Where(x => x is not null && x.Id == id).Take(2).ToArray();
        if (matches.Length != 1) return unknown;

        var item = matches[0];
        var variant = item.ImmerseType?.Trim();
        var returned = item.Level?.Trim();
        QualityResult With(QualityState state) =>
            new(id, requested, state, returned, item.Code, variant);

        if (item.FreeTrialInfo is not null) return With(QualityState.Trial);
        if (item.Code != 200)
            return With((item.Code is -110 or 404) && string.IsNullOrWhiteSpace(item.Url)
                ? QualityState.NoResource : QualityState.Unknown);
        if (string.IsNullOrWhiteSpace(item.Url)) return With(QualityState.NoResource);
        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) || string.IsNullOrWhiteSpace(item.Level))
            return With(QualityState.Unknown);
        if (!string.Equals(returned, requested, StringComparison.OrdinalIgnoreCase))
            return With(QualityState.DifferentLevel);

        if (durationMs > 0 && item.Time > 0 && Math.Abs(durationMs - item.Time) > 2000)
            return With(QualityState.Unknown);

        if (string.Equals(requested, "sky", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(variant)) return With(QualityState.SkyVariantUnknown);
            if (!string.Equals(variant, expectedVariant, StringComparison.OrdinalIgnoreCase))
                return With(QualityState.DifferentVariant);
        }

        return With(QualityState.Matched);
    }
}
