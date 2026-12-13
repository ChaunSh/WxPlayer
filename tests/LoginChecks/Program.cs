using HyPlayer.NeteaseApi;
using HyPlayer.NeteaseApi.ApiContracts;
using HyPlayer.NeteaseApi.ApiContracts.Utils;
using NewPlayer.Services;
using System.Net;
using System.Text;

static void Check(bool valid, string name)
{
    if (!valid) throw new InvalidOperationException(name);
}

var server = new LoginStub();
using var http = new HttpClient(server);
var api = new NeteaseCloudMusicApiHandler(http);
var state = api.Option;
var token = CancellationToken.None;
state.Cookies["MUSIC_A"] = "guest";
var first = new QrLoginSession(api, false);
var original = state.Cookies["deviceId"];
var parts = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(original))).Split('\t');
Check(parts is ["null", "02:00:00:00:00:00", {Length:16}, "null"], "Device format");
await first.CreateKeyAsync(token);
Check((await first.PollAsync(token)).Code == 802, "Scanned");
Check((await first.PollAsync(token)).Code == 8821, "Server refusal");
try { first.Commit(state, token); throw new Exception("Refused QR session committed"); }
catch (InvalidOperationException) { }
Check(server.Cookies.All(c => c.Contains($"deviceId={original}")), "Same device in key and polls");
Check(!state.Cookies.ContainsKey("MUSIC_U"), "Refused session cannot change login");
var refresh = new QrLoginSession(api, false);
Check(state.Cookies["deviceId"] == original, "Manual refresh should preserve ID");
await refresh.CreateKeyAsync(token);
await refresh.PollAsync(token);
var replacement = new QrLoginSession(api, true);
var updated = state.Cookies["deviceId"];
Check(original != updated && !state.Cookies.ContainsKey("MUSIC_A"), "Manual regeneration");
try { refresh.Commit(state, token); throw new Exception("Obsolete QR session committed"); }
catch (InvalidOperationException) { }
await replacement.CreateKeyAsync(token);
Check((await replacement.PollAsync(token)).Code == 803, "Confirmed");
Check(server.Cookies[^1].Contains($"deviceId={updated}") && !server.Cookies[^1].Contains("guest"), "New session");
try { replacement.Commit(state, new CancellationToken(true)); throw new Exception("Canceled QR session committed"); }
catch (OperationCanceledException) { }
Check(!state.Cookies.ContainsKey("MUSIC_U"), "Canceled login leaked");
replacement.Commit(state, token);
Check(state.Cookies["MUSIC_U"] == "mock==" && state.Cookies["deviceId"] == updated, "Session and padded cookie");
Console.WriteLine("PASS  QR device persistence, 802/8821, retry, cancellation, stale session and 803");

var declaration = NeteaseApis.LoginAnnounceDeviceApi;
declaration.Request = new LoginAnnounceDeviceRequest();
await declaration.MapRequest(state);
using var request = await declaration.GenerateRequestMessageAsync(state);
Check(declaration.ActualRequest?.Header?.Contains(state.Cookies["deviceId"]) == true, "Device announcement header");
Console.WriteLine("PASS  Device announcement includes the device ID");

sealed class LoginStub : HttpMessageHandler
{
    internal List<string> Cookies { get; } = [];
    private readonly Queue<int> _codes = new([802, 8821, 803, 803]);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Cookies.Add(request.Headers.GetValues("Cookie").Single());
        bool key = request.RequestUri!.AbsolutePath.EndsWith("/unikey");
        var code = key ? 200 : _codes.Dequeue();
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"code\":{code},\"unikey\":\"test\"}}")
        };
        if (code is 803 or 8821)
            response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_U=mock==; Path=/; HttpOnly");
        return Task.FromResult(response);
    }
}
