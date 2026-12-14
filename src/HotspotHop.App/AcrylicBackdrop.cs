using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace HotspotHop;

internal record BackdropResult(bool Enabled, int HResult, int ReadBack, string Reason);

// One ordinary HWND, never a layered window: DWM draws the real desktop material.
internal sealed class AcrylicBackdrop(Window window, bool disabled) : IDisposable
{
    private HwndSource? source;
    public BackdropResult Result { get; private set; } = new(false, 0, 0, "Not initialized");
    public void Initialize()
    {
        source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        source?.AddHook(WindowMessage);
        Refresh();
    }
    public void Refresh()
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        Set(hwnd, 33, 2); // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND
        Set(hwnd, 20, 0); // Light material, independent of the desktop app theme.
        bool transparency = true;
        try { transparency = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1) is not int enabled || enabled != 0; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { transparency = false; }
        bool layered = (GetWindowLongPtr(hwnd, -20).ToInt64() & 0x80000) != 0;
        bool supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        if (disabled || SystemParameters.HighContrast || !transparency || !supported || layered)
        {
            Set(hwnd, 38, 1); // DWMSBT_NONE
            window.Background = new SolidColorBrush(Color.FromRgb(237, 249, 250));
            Result = new(false, 0, 1, disabled ? "--no-blur" : "System fallback");
            return;
        }
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        int frameResult = DwmExtendFrameIntoClientArea(hwnd, ref margins);
        int hr = Set(hwnd, 38, 3); // DWMSBT_TRANSIENTWINDOW = Desktop Acrylic (Win11 22H2+)
        int readResult = DwmGetWindowAttribute(hwnd, 38, out int actual, sizeof(int));
        bool applied = frameResult >= 0 && hr >= 0 && readResult >= 0 && actual == 3;
        window.Background = applied ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(237, 249, 250));
        if (source?.CompositionTarget is { } target) target.BackgroundColor = applied ? Colors.Transparent : Color.FromRgb(237, 249, 250);
        if (!applied) Set(hwnd, 38, 1);
        Result = new(applied, hr, actual, applied ? "Desktop Acrylic requested; final appearance controlled by Windows" : "DWM unavailable");
    }
    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is 0x031E or 0x001A or 0x031A) // Composition, settings or theme changed.
            window.Dispatcher.BeginInvoke(new Action(Refresh));
        return IntPtr.Zero;
    }
    private static int Set(IntPtr hwnd, int attribute, int value) => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));
    public void Dispose() { source?.RemoveHook(WindowMessage); source = null; }
    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
}
