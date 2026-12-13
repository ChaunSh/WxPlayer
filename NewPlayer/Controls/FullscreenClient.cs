using System.Runtime.InteropServices;
using Windows.Graphics;

namespace NewPlayer.Controls;

internal static class FullscreenClient
{
    // WinUI 1.7 can reserve a physical pixel for an extended title bar even on a frameless
    // full-screen presenter (microsoft/microsoft-ui-xaml#12138). XAML margins cannot fill
    // space outside the child HWND. Only adjust that exact geometry after the resize.
    public static void FillTopInset(nint parent, SizeInt32 size)
    {
        nint child = FindWindowEx(parent, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", null);
        if (child == 0) child = FindWindowEx(parent, 0, "Microsoft.UI.Content.ContentWindowSiteBridge", null);
        if (child == 0 || !GetClientRect(child, out var bounds) ||
            bounds.Width != size.Width || bounds.Height != size.Height - 1) return;

        PointInt32 origin = default;
        MapWindowPoints(child, parent, ref origin, 1);
        if (origin.X != 0 || origin.Y != 1) return;
        const uint NoZOrder = 0x0004, NoActivate = 0x0010;
        SetWindowPos(child, 0, 0, 0, size.Width, size.Height, NoZOrder | NoActivate);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);

    // GetClientRect uses a zero origin, so its right/bottom fields equal width/height.
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out RectInt32 bounds);

    [DllImport("user32.dll")]
    private static extern int MapWindowPoints(nint from, nint to, ref PointInt32 point, uint count);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
