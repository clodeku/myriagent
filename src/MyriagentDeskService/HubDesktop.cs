using System.Runtime.InteropServices;
using Myriagent.Remote;
using Myriagent.RemoteDesk;

namespace MyriagentDesk;

/// <summary>
/// 伺服器模式的幫手（<c>hub.json</c>）：列這個工作階段的螢幕、在任何桌面注入（交給 <see cref="DesktopInjector"/> 的專用執行緒）。
/// 螢幕以實際像素列（幫手一開始就 <see cref="DesktopCapturer.UsePhysicalPixels"/>），名稱照 app 的「螢幕 1、螢幕 2」
/// </summary>
internal sealed class HubDesktop(DesktopInjector injector) : IHubDesktop
{
    public DeskServiceScreens? Screens()
    {
        var found = new List<(DeskRect Bounds, bool Primary)>();
        bool Callback(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                var r = info.Monitor;
                found.Add((new DeskRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), (info.Flags & MonitorInfoPrimary) != 0));
            }

            return true;
        }

        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero) || found.Count == 0)
            return null;
        var screens = found.Where(s => s.Bounds.W > 0 && s.Bounds.H > 0)
            .Select((s, i) => new DeskScreenInfo("螢幕 " + (i + 1), s.Bounds, s.Primary))
            .ToList();
        var virtualBounds = new DeskRect(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        return screens.Count == 0 || virtualBounds.W <= 0 || virtualBounds.H <= 0 ? null : new DeskServiceScreens(screens, virtualBounds);
    }

    public bool InjectAnyDesktop(IReadOnlyList<DeskInputEvent> events, DeskRect screen) => injector.InjectAnyDesktop(events, screen);

    public void ReleaseAnyDesktop() => injector.ReleaseAnyDesktop();

    private const int MonitorInfoPrimary = 1;

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref NativeRect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
