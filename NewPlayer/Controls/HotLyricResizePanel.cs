using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.UI;

namespace NewPlayer.Controls;

public enum HotLyricResizeEdge
{
    Left = 1,
    Right = 2,
    Top = 3,
    TopLeft = 4,
    TopRight = 5,
    Bottom = 6,
    BottomLeft = 7,
    BottomRight = 8
}

/// <summary>
/// Direct port of cnbluefire/HotLyric's ResizePanel + WindowDragCommandHelper:
/// Provides 8-edge/corner hit-test draggers with native Windows resize cursors and smooth
/// DPI-aware pointer drag-move and drag-resize for borderless WS_POPUP windows.
/// </summary>
public sealed class HotLyricResizePanel : UserControl
{
    private static readonly Dictionary<HotLyricResizeEdge, InputSystemCursor> Cursors = new()
    {
        [HotLyricResizeEdge.Left] = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast),
        [HotLyricResizeEdge.Right] = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast),
        [HotLyricResizeEdge.Top] = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth),
        [HotLyricResizeEdge.Bottom] = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth),
        [HotLyricResizeEdge.TopLeft] = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast),
        [HotLyricResizeEdge.BottomRight] = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast),
        [HotLyricResizeEdge.TopRight] = InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest),
        [HotLyricResizeEdge.BottomLeft] = InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest),
    };
    private static readonly InputSystemCursor ArrowCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);

    public event Action<PointerRoutedEventArgs, HotLyricResizeEdge>? ResizeRequested;

    public HotLyricResizePanel()
    {
        const double edgeSize = 14;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(edgeSize) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(edgeSize) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(edgeSize) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(edgeSize) });

        AddDragger(grid, 0, 1, HotLyricResizeEdge.Left);
        AddDragger(grid, 2, 1, HotLyricResizeEdge.Right);
        AddDragger(grid, 1, 0, HotLyricResizeEdge.Top);
        AddDragger(grid, 0, 0, HotLyricResizeEdge.TopLeft);
        AddDragger(grid, 2, 0, HotLyricResizeEdge.TopRight);
        AddDragger(grid, 1, 2, HotLyricResizeEdge.Bottom);
        AddDragger(grid, 0, 2, HotLyricResizeEdge.BottomLeft);
        AddDragger(grid, 2, 2, HotLyricResizeEdge.BottomRight);

        Content = grid;
    }

    private void AddDragger(Grid grid, int col, int row, HotLyricResizeEdge edge)
    {
        var rect = new Rectangle
        {
            Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(rect, col);
        Grid.SetRow(rect, row);
        rect.PointerEntered += (_, _) => ProtectedCursor = Cursors[edge];
        rect.PointerExited += (_, _) => ProtectedCursor = ArrowCursor;
        rect.PointerCaptureLost += (_, _) => ProtectedCursor = ArrowCursor;
        rect.PointerReleased += (_, _) => ProtectedCursor = ArrowCursor;
        rect.PointerPressed += (_, e) => ResizeRequested?.Invoke(e, edge);
        grid.Children.Add(rect);
    }

    public static void BeginPointerDrag(
        Window window,
        nint hwnd,
        PointerRoutedEventArgs e,
        bool isResize,
        HotLyricResizeEdge edge,
        int minWidthDip = 360,
        int minHeightDip = 100)
    {
        var pt = e.GetCurrentPoint(window.Content);
        if (!pt.Properties.IsLeftButtonPressed || !pt.Properties.IsPrimary) return;
        if (!GetWindowRect(hwnd, out var origRect) || !GetCursorPos(out var origCursor)) return;

        var content = window.Content;
        if (content is null || !content.CapturePointer(e.Pointer)) return;

        uint pointerId = e.Pointer.PointerId;
        uint dpi = Math.Max(96u, GetDpiForWindow(hwnd));
        int minW = (int)Math.Round(minWidthDip * dpi / 96.0);
        int minH = (int)Math.Round(minHeightDip * dpi / 96.0);
        int maxW = 2400;
        int maxH = 480;

        PointerEventHandler? onMove = null;
        PointerEventHandler? onEnd = null;

        onMove = (_, moveArgs) =>
        {
            if (moveArgs.Pointer.PointerId != pointerId) return;
            if (!GetCursorPos(out var cur)) return;
            int dx = cur.X - origCursor.X;
            int dy = cur.Y - origCursor.Y;

            if (!isResize)
            {
                window.AppWindow.Move(new PointInt32(origRect.Left + dx, origRect.Top + dy));
                return;
            }

            int left = origRect.Left;
            int top = origRect.Top;
            int right = origRect.Right;
            int bottom = origRect.Bottom;

            bool isL = edge is HotLyricResizeEdge.Left or HotLyricResizeEdge.TopLeft or HotLyricResizeEdge.BottomLeft;
            bool isR = edge is HotLyricResizeEdge.Right or HotLyricResizeEdge.TopRight or HotLyricResizeEdge.BottomRight;
            bool isT = edge is HotLyricResizeEdge.Top or HotLyricResizeEdge.TopLeft or HotLyricResizeEdge.TopRight;
            bool isB = edge is HotLyricResizeEdge.Bottom or HotLyricResizeEdge.BottomLeft or HotLyricResizeEdge.BottomRight;

            if (isL)
            {
                left += dx;
                int w = right - left;
                if (w < minW) left = right - minW;
                if (w > maxW) left = right - maxW;
            }
            if (isR)
            {
                right += dx;
                int w = right - left;
                if (w < minW) right = left + minW;
                if (w > maxW) right = left + maxW;
            }
            if (isT)
            {
                top += dy;
                int h = bottom - top;
                if (h < minH) top = bottom - minH;
                if (h > maxH) top = bottom - maxH;
            }
            if (isB)
            {
                bottom += dy;
                int h = bottom - top;
                if (h < minH) bottom = top + minH;
                if (h > maxH) bottom = top + maxH;
            }

            window.AppWindow.MoveAndResize(new RectInt32(left, top, right - left, bottom - top));
        };

        onEnd = (_, endArgs) =>
        {
            content.ReleasePointerCapture(endArgs.Pointer);
            content.RemoveHandler(UIElement.PointerMovedEvent, onMove);
            content.RemoveHandler(UIElement.PointerReleasedEvent, onEnd);
            content.RemoveHandler(UIElement.PointerCaptureLostEvent, onEnd);
        };

        content.AddHandler(UIElement.PointerMovedEvent, onMove, true);
        content.AddHandler(UIElement.PointerReleasedEvent, onEnd, true);
        content.AddHandler(UIElement.PointerCaptureLostEvent, onEnd, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}
