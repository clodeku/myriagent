namespace Myriagent.UI;

/// <summary>和 Windows 的 UI/NativeMethods.cs 同名的那幾個動作（共用的 AppController 呼叫的；視窗的 handle 是原生視窗的代號）</summary>
internal static class NativeMethods
{
    public static bool LockWorkstation()
    {
        MacNative.ms_lock_screen();
        return true;
    }

    public static void AllowAnyForegroundWindow()
    {
    }

    public static void Restore(IntPtr window) => MacNative.ms_window_restore(window);

    /// <summary>視窗外框：狀態顏色畫在內容的邊緣（Mac 的視窗沒有可以上色的外框）；回到主題的灰＝不畫</summary>
    public static void SetBorderColor(IntPtr window, byte r, byte g, byte b)
        => MacNative.ms_window_border(window, r == g && Math.Abs(g - b) <= 8 ? -1 : (r << 16) | (g << 8) | b);

    public static bool IsSystemDarkTheme() => MacNative.ms_is_dark() != 0;

    /// <summary>要使用者注意：Dock 圖示跳一下（同時很多個也只跳一次）</summary>
    public static void Flash(IntPtr window) => MacNative.ms_dock_bounce(0);

    public static TimeSpan IdleTime() => TimeSpan.FromSeconds(Math.Max(0, MacNative.ms_idle_seconds()));

    public static (uint ProcessId, bool Visible, bool Minimized) ForegroundWindowInfo()
        => MacNative.ms_app_active() != 0 ? ((uint)Environment.ProcessId, true, false) : (0u, false, false);

    /// <summary>這個位置最上面的視窗：app 的視窗是它的代號、app 的其他面板是 -1、別的程式或桌面是 0</summary>
    public static IntPtr RootWindowAt(Point screenPoint) => (IntPtr)MacNative.ms_window_at(screenPoint.X, screenPoint.Y);

    public static uint ProcessIdOfWindow(IntPtr window) => window == IntPtr.Zero ? 0 : (uint)Environment.ProcessId;

    public static bool IsEscapeDown() => MacNative.ms_escape_down() != 0;
}
