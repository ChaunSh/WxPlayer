using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using NewPlayer.Services;

namespace NewPlayer;

public static class Program
{
    private const string InstanceKey = "WxPlayer-SingleInstance-1BCF4985";

    [STAThread]
    private static void Main(string[] args)
    {
        SparsePackageService.InitializeProcessIdentity();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (DecideRedirection()) return;

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }

    private static bool DecideRedirection()
    {
        try
        {
            var current = AppInstance.GetCurrent();
            var activatedArgs = current.GetActivatedEventArgs();
            var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (!mainInstance.IsCurrent)
            {
                mainInstance.RedirectActivationToAsync(activatedArgs).AsTask().GetAwaiter().GetResult();
                return true;
            }
            mainInstance.Activated += OnActivated;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        return false;
    }

    private static void OnActivated(object? sender, AppActivationArguments args)
    {
        if (App.MainWindowInstance is { } window)
            window.DispatcherQueue.TryEnqueue(window.RestoreMainWindow);
    }
}
