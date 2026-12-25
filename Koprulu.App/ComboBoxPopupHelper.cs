using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Koprulu.App;

/// <summary>
/// Mitigates a WPF-UI ComboBox issue near the bottom of the screen where opening the Popup
/// with ClickMode=Press causes the tall dropdown (with its 30px shadow margin) to shift/overlap
/// the ComboBox button under the stationary cursor, turning the opening MouseUp into an
/// accidental item selection.
/// </summary>
internal static class ComboBoxPopupHelper
{
    private sealed class OpenState
    {
        public long OpenedTickMs;
        public Rect ComboScreenRectPx;
    }

    private static readonly ConditionalWeakTable<ComboBox, OpenState> OpenStates = new();
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        EventManager.RegisterClassHandler(
            typeof(ComboBox),
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(OnComboBoxPreviewMouseLeftButtonDown),
            handledEventsToo: true);

        EventManager.RegisterClassHandler(
            typeof(ComboBoxItem),
            UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler(OnComboBoxItemPreviewMouseLeftButtonUp),
            handledEventsToo: true);
    }

    private static void OnComboBoxPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBox combo || combo.IsDropDownOpen || !combo.IsVisible)
            return;

        try
        {
            var topLeft = combo.PointToScreen(new Point(0, 0));
            var bottomRight = combo.PointToScreen(new Point(combo.ActualWidth, combo.ActualHeight));
            var state = OpenStates.GetOrCreateValue(combo);
            state.OpenedTickMs = Environment.TickCount64;
            state.ComboScreenRectPx = new Rect(topLeft, bottomRight);
        }
        catch
        {
            // Ignore if visual is not connected
        }

        AdjustPopupPlacementAndHeight(combo);
    }

    private static void OnComboBoxItemPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBoxItem item)
            return;

        if (ItemsControl.ItemsControlFromItemContainer(item) is not ComboBox combo)
            return;

        if (!OpenStates.TryGetValue(combo, out var state))
            return;

        if (Environment.TickCount64 - state.OpenedTickMs > 400)
            return;

        try
        {
            var clickScreenPos = item.PointToScreen(e.GetPosition(item));
            var paddedRect = state.ComboScreenRectPx;
            paddedRect.Inflate(4, 4);
            if (paddedRect.Contains(clickScreenPos))
            {
                e.Handled = true;
            }
        }
        catch
        {
            // Ignore hit-test translation failures
        }
    }

    private static void AdjustPopupPlacementAndHeight(ComboBox combo)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(combo);
            var topLeftPx = combo.PointToScreen(new Point(0, 0));
            var bottomRightPx = combo.PointToScreen(new Point(combo.ActualWidth, combo.ActualHeight));
            var workAreaPx = GetMonitorWorkAreaPx(topLeftPx);

            double spaceBelowDip = (workAreaPx.Bottom - bottomRightPx.Y) / dpi.DpiScaleY;
            double spaceAboveDip = (topLeftPx.Y - workAreaPx.Top) / dpi.DpiScaleY;

            // Leave room for WPF-UI's 30px EffectThicknessDecorator bottom shadow margin + padding
            const double shadowOverheadDip = 40;
            const double maxDesiredHeight = 280;

            double usableBelow = Math.Max(0, spaceBelowDip - shadowOverheadDip);
            double usableAbove = Math.Max(0, spaceAboveDip - shadowOverheadDip);

            if (usableBelow >= 160 || usableBelow >= usableAbove)
            {
                combo.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
                combo.MaxDropDownHeight = Math.Clamp(usableBelow, 100, maxDesiredHeight);
            }
            else
            {
                combo.SetValue(Popup.PlacementProperty, PlacementMode.Top);
                combo.MaxDropDownHeight = Math.Clamp(usableAbove, 100, maxDesiredHeight);
            }
        }
        catch
        {
            // Fallback gracefully to default ComboBox behavior
        }
    }

    private static Rect GetMonitorWorkAreaPx(Point screenPointPx)
    {
        var pt = new POINT { X = (int)Math.Round(screenPointPx.X), Y = (int)Math.Round(screenPointPx.Y) };
        var hMonitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMonitor != IntPtr.Zero && GetMonitorInfo(hMonitor, ref info))
        {
            return new Rect(
                info.rcWork.Left,
                info.rcWork.Top,
                info.rcWork.Right - info.rcWork.Left,
                info.rcWork.Bottom - info.rcWork.Top);
        }

        var primary = SystemParameters.WorkArea;
        return new Rect(primary.Left, primary.Top, primary.Width, primary.Height);
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
