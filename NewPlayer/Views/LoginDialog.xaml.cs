using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Services;
using QRCoder;
using Windows.Storage.Streams;

namespace NewPlayer.Views;

public sealed partial class LoginDialog : ContentDialog
{
    private CancellationTokenSource? _qrCts;

    public LoginDialog()
    {
        InitializeComponent();
        Opened += (_, _) => _ = StartQrFlowAsync();
        Closed += (_, _) => _qrCts?.Cancel();
    }

    private async Task StartQrFlowAsync()
    {
        _qrCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _qrCts = cts;

        try
        {
            QrBusy.IsActive = true;
            QrImage.Source = null;
            QrStatusText.Text = "正在获取二维码…";
            var (ok, unikey, err) = await AppServices.Netease.CreateQrKeyAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ok || string.IsNullOrWhiteSpace(unikey))
            {
                QrStatusText.Text = $"获取二维码失败：{err}";
                return;
            }

            var image = await RenderQrAsync($"https://music.163.com/login?codekey={unikey}");
            cts.Token.ThrowIfCancellationRequested();
            QrImage.Source = image;
            QrBusy.IsActive = false;
            QrStatusText.Text = "等待扫码";

            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(2000, cts.Token);
                var (code, msg) = await AppServices.Netease.CheckQrStatusAsync(unikey, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (code == 800)
                {
                    QrStatusText.Text = "二维码已过期，正在自动刷新...";
                    _ = StartQrFlowAsync();
                    return;
                }
                if (code == 801)
                {
                    QrStatusText.Text = "等待扫码...";
                }
                else if (code == 802)
                {
                    QrStatusText.Text = "已扫码，请在手机上点击确认登录";
                }
                else if (code == 803)
                {
                    QrStatusText.Text = "登录成功，正在同步账号信息...";
                    bool signedIn = await AppServices.Netease.RefreshLoginStatusAsync();
                    cts.Token.ThrowIfCancellationRequested();
                    if (signedIn) Hide();
                    else QrStatusText.Text = "账号同步失败，请刷新二维码后重试。";
                    return;
                }
                else if (!string.IsNullOrWhiteSpace(msg))
                {
                    QrStatusText.Text = $"状态 ({code}): {msg}";
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested) QrStatusText.Text = $"无法连接网易云音乐，{ex.Message}";
        }
        finally
        {
            if (_qrCts == cts)
            {
                _qrCts = null;
                QrBusy.IsActive = false;
            }
        }
    }

    private static async Task<BitmapImage> RenderQrAsync(string url)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        var pngBytes = qr.GetGraphic(12);

        using var ms = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ms.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes);
            await writer.StoreAsync();
        }
        ms.Seek(0);
        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(ms);
        return bmp;
    }

    private void RefreshQrBtn_Click(object sender, RoutedEventArgs e) => _ = StartQrFlowAsync();
}
