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
        Loaded += (_, _) => _ = StartQrFlowAsync();
        Closed += (_, _) => _qrCts?.Cancel();
    }

    private async Task StartQrFlowAsync()
    {
        _qrCts?.Cancel();
        var cts = new CancellationTokenSource();
        _qrCts = cts;

        try
        {
            QrStatusText.Text = "正在获取二维码...";
            var (ok, unikey, err) = await AppServices.Netease.CreateQrKeyAsync();
            if (!ok || string.IsNullOrWhiteSpace(unikey))
            {
                QrStatusText.Text = $"获取二维码失败：{err}";
                return;
            }

            await RenderQrAsync($"https://music.163.com/login?codekey={unikey}");
            QrStatusText.Text = "请使用网易云音乐 App 扫描上方二维码";

            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(2000, cts.Token);
                var (code, msg) = await AppServices.Netease.CheckQrStatusAsync(unikey);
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
                    await AppServices.Netease.RefreshLoginStatusAsync();
                    Hide();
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
            QrStatusText.Text = $"扫码流程异常：{ex.Message}";
        }
    }

    private async Task RenderQrAsync(string url)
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
        QrImage.Source = bmp;
    }

    private void RefreshQrBtn_Click(object sender, RoutedEventArgs e) => _ = StartQrFlowAsync();

    private async void RegisterDeviceBtn_Click(object sender, RoutedEventArgs e)
    {
        QrStatusText.Text = "正在向网易云注册当前设备...";
        var (ok, msg) = await AppServices.Netease.AnnounceDeviceAsync();
        QrStatusText.Text = ok ? msg : $"注册失败：{msg}";
    }

    private async void PhoneLoginBtn_Click(object sender, RoutedEventArgs e)
    {
        var phone = PhoneBox.Text.Trim();
        var pwd = PasswordBox.Password;
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(pwd))
        {
            PhoneErrorText.Text = "请输入手机号和密码";
            PhoneErrorText.Visibility = Visibility.Visible;
            return;
        }

        PhoneLoginBtn.IsEnabled = false;
        PhoneErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var (ok, err) = await AppServices.Netease.LoginWithCellphoneAsync(phone, pwd);
            if (ok) Hide();
            else
            {
                PhoneErrorText.Text = err ?? "登录失败";
                PhoneErrorText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            PhoneLoginBtn.IsEnabled = true;
        }
    }
}
