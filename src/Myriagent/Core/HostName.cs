#if MACOS
using System.Runtime.InteropServices;
#endif

namespace Myriagent.Core;

/// <summary>
/// 這台電腦的名稱（配對、電腦狀態面板、排程、myriagent-remote 顯示與比對用的）。Windows 是電腦名稱；
/// Mac 是「系統設定」裡的電腦名稱——<see cref="Environment.MachineName"/> 在 Mac 是網路給的主機名稱，
/// 沒設定 HostName 時是 IP 反查的結果（例：125-229-73-157），換個網路就變了
/// </summary>
internal static class HostName
{
    public static string Value { get; } = Read();

    private static string Read()
    {
#if MACOS
        try
        {
            var name = SCDynamicStoreCopyComputerName(IntPtr.Zero, IntPtr.Zero);
            if (name != IntPtr.Zero)
            {
                try
                {
                    var buffer = new byte[512];
                    if (CFStringGetCString(name, buffer, buffer.Length, Utf8))
                    {
                        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)).Trim();
                        if (text.Length > 0)
                            return text;
                    }
                }
                finally
                {
                    CFRelease(name);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 讀不到就用網路的主機名稱
        }
#endif
        return Environment.MachineName;
    }

#if MACOS
    private const uint Utf8 = 0x08000100;

    [DllImport("/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration")]
    private static extern IntPtr SCDynamicStoreCopyComputerName(IntPtr store, IntPtr encoding);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr text, byte[] buffer, nint size, uint encoding);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr value);
#endif
}
