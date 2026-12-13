using HyPlayer.NeteaseApi;
using HyPlayer.NeteaseApi.ApiContracts;
using HyPlayer.NeteaseApi.ApiContracts.Login;
using HyPlayer.NeteaseApi.Extensions;

namespace NewPlayer.Services;

// Each QR code owns its response cookies. A late poll for an abandoned code
// must never overwrite the device or login state of the replacement code.
internal sealed class QrLoginSession
{
    private readonly NeteaseCloudMusicApiHandler _client;
    private readonly string _device;
    private string? _key;
    private bool _confirmed;

    public static bool HasCustomId(ApiHandlerOption option) =>
        option.AdditionalParameters.Cookies.ContainsKey("deviceId") ||
        option.AdditionalParameters.EApiHeaders.ContainsKey("deviceId");

    public static string EnsureDevice(ApiHandlerOption option, bool regenerate = false)
    {
        lock (option.Cookies)
        {
            if (regenerate && HasCustomId(option))
                throw new InvalidOperationException("请先在网络设置中移除自定义 deviceId，或使用原设备刷新二维码。");
            if (!regenerate && option.Cookies.TryGetValue("deviceId", out var saved) && !string.IsNullOrWhiteSpace(saved))
                return saved;
            if (regenerate) option.Cookies.Remove("MUSIC_A");
            return option.Cookies["deviceId"] = NeteaseUtils.GetDeviceId();
        }
    }

    public QrLoginSession(NeteaseCloudMusicApiHandler api, bool regenerate)
    {
        var original = api.Option;
        _device = EnsureDevice(original, regenerate);
        _client = new NeteaseCloudMusicApiHandler(api.HttpClient);
        var session = _client.Option;
        session.AdditionalParameters = original.AdditionalParameters;
        session.XRealIP = original.XRealIP;
        session.UserAgent = original.UserAgent;
        session.JsonSerializerOptions = original.JsonSerializerOptions;
        lock (original.Cookies)
        {
            foreach (var (name, value) in original.Cookies)
            {
                if (name is "MUSIC_U" or "MUSIC_R_U" or "__csrf" || regenerate && name == "MUSIC_A") continue;
                session.Cookies[name] = value;
            }
        }
    }

    public async Task<string> CreateKeyAsync(CancellationToken token)
    {
        _confirmed = false;
        var response = await _client.RequestAsync(NeteaseApis.LoginQrCodeUnikeyApi, new LoginQrCodeUnikeyRequest(), token);
        token.ThrowIfCancellationRequested();
        if (!response.IsSuccess || string.IsNullOrWhiteSpace(response.Value?.Unikey))
            throw new InvalidOperationException(response.Error?.Message ?? "未获取到二维码，请刷新。");
        return _key = response.Value.Unikey;
    }

    public async Task<(int Code, string? Message)> PollAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = _key ?? throw new InvalidOperationException("请刷新二维码。");
        _client.Option.Cookies["deviceId"] = _device;
        var response = await _client.RequestAsync(NeteaseApis.LoginQrCodeCheckApi, new LoginQrCodeCheckRequest { Unikey = key }, token);
        token.ThrowIfCancellationRequested();
        (int Code, string? Message) result = response.Match(ok => (ok.Code, ok.Message), err => (err.ErrorCode, err.Message));
        _confirmed = response.IsSuccess && result.Code == 803;
        if (result.Code is not (801 or 802)) _key = null;
        return result;
    }

    public void Commit(ApiHandlerOption destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_confirmed) throw new InvalidOperationException("本次扫码尚未获得确认，请重新扫码。");
        var source = _client.Option.Cookies;
        if (string.IsNullOrEmpty(source.GetValueOrDefault("MUSIC_U")))
            throw new InvalidOperationException("确认后没有收到登录凭据，请刷新二维码。");
        lock (destination.Cookies)
        {
            if (destination.Cookies.GetValueOrDefault("deviceId") != _device)
                throw new InvalidOperationException("设备信息已更新，请重新扫码。");
            destination.Cookies.Remove("MUSIC_A");
            destination.Cookies.Remove("MUSIC_R_U");
            destination.Cookies.Remove("__csrf");
            foreach (var (key, value) in source)
                if (key != "MUSIC_A") destination.Cookies[key] = value;
            destination.Cookies["deviceId"] = _device;
            _confirmed = false;
        }
    }
}
