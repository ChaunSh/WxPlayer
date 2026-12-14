using Microsoft.UI.Xaml;
using NewPlayer.Services;
using NewPlayer.Views;

namespace NewPlayer;

public partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += App_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogUnhandledException(e.Message, e.Exception);
        if (e.Exception is not OutOfMemoryException)
        {
            e.Handled = true;
            MainWindowInstance?.ShowUnhandledException(e.Message, e.Exception);
        }
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        var ex = e.Exception?.Flatten().InnerExceptions.FirstOrDefault() ?? e.Exception;
        LogUnhandledException(ex?.Message ?? "后台任务未捕获异常", ex);
        if (ex is not null && ex is not OutOfMemoryException)
            MainWindowInstance?.ShowUnhandledException(ex.Message, ex);
    }

    private static void LogUnhandledException(string? message, Exception? ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WxPlayer");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n{ex}\r\n---\r\n");
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
        _ = AppServices.Netease.InitializeAsync();
    }
}
