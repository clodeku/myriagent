using System.Runtime.InteropServices;
using System.Text;
using Myriagent.Sync;

namespace MyriagentHub.Realtime;

/// <summary>Mac 主機的負載讀值（Windows 的在 <see cref="HubStatsSampler"/>）：同桌面 Mac 版的算法，只讀、不要求權限</summary>
internal static class MacHostStats
{
    private const int HostCpuLoadInfo = 3;
    private const int HostVmInfo64 = 4;
    private const uint HostVmInfo64Count = 40;

    private static readonly uint Host = mach_host_self();

    /// <summary>累計的閒置、核心（含閒置，和 Windows 的 GetSystemTimes 同一個算法）、使用者時間</summary>
    public static CpuTimes? ReadCpuTimes()
    {
        var ticks = new uint[4];   // user、system、idle、nice
        uint count = 4;
        return host_statistics(Host, HostCpuLoadInfo, ticks, ref count) == 0
            ? new CpuTimes(ticks[2], (ulong)ticks[1] + ticks[2], (ulong)ticks[0] + ticks[3])
            : null;
    }

    /// <summary>用掉的記憶體，同「活動監視器」的「已使用的記憶體」：app（扣掉可清除的）＋固定＋壓縮</summary>
    public static (long Used, long Total)? ReadMemory()
    {
        var raw = new byte[sizeof(ulong)];
        nuint size = sizeof(ulong);
        if (sysctlbyname("hw.memsize", raw, ref size, IntPtr.Zero, 0) != 0)
            return null;
        var total = (long)Math.Min(BitConverter.ToUInt64(raw), (ulong)DeviceStatsRules.MaxBytes);
        var info = new uint[64];
        var count = HostVmInfo64Count;
        if (total == 0 || host_statistics64(Host, HostVmInfo64, info, ref count) != 0)
            return null;
        // vm_statistics64：free、active、inactive、wire（uint32）、8 個 uint64 計數、purgeable、speculative、4 個 uint64、compressor_page_count、throttled、external、internal
        ulong page = (ulong)Environment.SystemPageSize, wired = info[3], purgeable = info[22], compressor = info[32], anonymous = info[35];
        var used = (Math.Max(anonymous, purgeable) - purgeable + wired + compressor) * page;
        return ((long)Math.Min(used, (ulong)total), total);
    }

    public static string? ReadCpuName()
    {
        var raw = new byte[256];
        nuint size = 256;
        return sysctlbyname("machdep.cpu.brand_string", raw, ref size, IntPtr.Zero, 0) == 0 && size > 1
            ? Encoding.UTF8.GetString(raw, 0, (int)size - 1)
            : null;
    }

    [DllImport("libSystem.dylib")]
    private static extern uint mach_host_self();

    [DllImport("libSystem.dylib")]
    private static extern int host_statistics(uint host, int flavor, [Out] uint[] info, ref uint count);

    [DllImport("libSystem.dylib")]
    private static extern int host_statistics64(uint host, int flavor, [Out] uint[] info, ref uint count);

    [DllImport("libSystem.dylib", CharSet = CharSet.Ansi)]
    private static extern int sysctlbyname(string name, [Out] byte[] old, ref nuint oldSize, IntPtr fresh, nuint freshSize);
}
