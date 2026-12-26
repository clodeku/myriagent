using System.Diagnostics;
using System.Runtime.InteropServices;
using Myriagent.Core;
using Myriagent.Sync;
using Myriagent.UI;
using Newtonsoft.Json.Linq;

namespace Myriagent.SystemStatus;

/// <summary>電腦狀態面板的讀值（Windows 的對應在 NativeStats.cs、GpuReader.cs、CpuTemperatureReader.cs）：一律只讀、不要求管理員</summary>
internal static unsafe partial class NativeStats
{
    private const int HostCpuLoadInfo = 3;
    private const int HostVmInfo64 = 4;

    [LibraryImport("libSystem.dylib")] private static partial uint mach_host_self();
    [LibraryImport("libSystem.dylib")] private static partial int host_statistics(uint host, int flavor, uint* info, uint* count);
    [LibraryImport("libSystem.dylib")] private static partial int host_statistics64(uint host, int flavor, uint* info, uint* count);
    [LibraryImport("libSystem.dylib", StringMarshalling = StringMarshalling.Utf8)] internal static partial int sysctlbyname(string name, void* old, nuint* oldSize, void* fresh, nuint freshSize);

    private static readonly uint Host = mach_host_self();

    /// <summary>CPU 溫度：Mac 沒有不必權限的公開讀法，讀不到（面板不列）</summary>
    public static DeviceStatsSampler CreateSampler() => new(ReadCpuTimes, ReadMemory, ReadCpuName(), Log.Warn, ReadGpus, () => null, ReadNetwork);

    /// <summary>累計的閒置、核心（含閒置，和 Windows 的 GetSystemTimes 同一個算法）、使用者時間</summary>
    public static CpuTimes? ReadCpuTimes()
    {
        var ticks = stackalloc uint[4];   // user、system、idle、nice
        uint count = 4;
        if (host_statistics(Host, HostCpuLoadInfo, ticks, &count) != 0)
            return null;
        return new CpuTimes(ticks[2], (ulong)ticks[1] + ticks[2], (ulong)ticks[0] + ticks[3]);
    }

    /// <summary>用掉的記憶體，同「活動監視器」的「已使用的記憶體」：app（扣掉可清除的）＋固定＋壓縮</summary>
    public static (long Used, long Total)? ReadMemory()
    {
        ulong total = 0;
        nuint size = sizeof(ulong);
        if (sysctlbyname("hw.memsize", &total, &size, null, 0) != 0 || total == 0)
            return null;
        var info = stackalloc uint[64];
        uint count = 40;   // HOST_VM_INFO64_COUNT
        if (host_statistics64(Host, HostVmInfo64, info, &count) != 0)
            return null;
        // vm_statistics64：free、active、inactive、wire（uint32）、8 個 uint64 計數、purgeable、speculative、4 個 uint64、compressor_page_count、throttled、external、internal
        ulong page = (ulong)Environment.SystemPageSize, wired = info[3], purgeable = info[22], compressor = info[32], anonymous = info[35];
        var used = (Math.Max(anonymous, purgeable) - purgeable + wired + compressor) * page;
        return ((long)Math.Min(used, total), (long)total);
    }

    public static string? ReadCpuName()
    {
        var buffer = stackalloc byte[256];
        nuint size = 256;
        return sysctlbyname("machdep.cpu.brand_string", buffer, &size, null, 0) == 0 ? Marshal.PtrToStringUTF8((IntPtr)buffer) : null;
    }

    private static (long Rx, long Tx)? ReadNetwork()
        => NetworkTotals.Read() is { } totals ? ((long)Math.Min(totals.Rx, long.MaxValue), (long)Math.Min(totals.Tx, long.MaxValue)) : null;

    private static IReadOnlyList<GpuStats>? ReadGpus()
    {
        // Apple 晶片的顯示記憶體就是主記憶體：上限以整台的記憶體表示
        var total = ReadMemory()?.Total ?? 0;
        var list = MacNative.TakeArray(MacNative.ms_gpus()).OfType<JObject>()
            .Select(o => new GpuStats(o.Value<string>("name") ?? "GPU", o.Value<double>("load"), o.Value<long>("used"), total)).ToList();
        return list.Count > 0 ? list : null;
    }
}

/// <summary>整台電腦網路介面的累計位元組（en*：Wi-Fi、乙太網路；不含回送、虛擬介面）</summary>
internal static unsafe partial class NetworkTotals
{
    [LibraryImport("libSystem.dylib", SetLastError = true)] private static partial int sysctl(int* name, uint count, void* old, nuint* oldSize, void* fresh, nuint freshSize);
    [LibraryImport("libSystem.dylib")] private static partial byte* if_indextoname(uint index, byte* name);

    public static (ulong Rx, ulong Tx)? Read()
    {
        var mib = stackalloc int[6] { 4, 17, 0, 0, 6, 0 };   // CTL_NET、PF_ROUTE、0、0、NET_RT_IFLIST2、0
        nuint size = 0;
        if (sysctl(mib, 6, null, &size, null, 0) != 0 || size == 0)
            return null;
        var buffer = new byte[(int)size + 4096];
        size = (nuint)buffer.Length;
        ulong rx = 0, tx = 0;
        var name = stackalloc byte[16];
        fixed (byte* data = buffer)
        {
            if (sysctl(mib, 6, data, &size, null, 0) != 0)
                return null;
            // struct if_msghdr2：msglen(2) version(1) type(1) addrs(4) flags(4) index(2) … data 從 32 開始（if_data64）：ibytes 在 +64、obytes 在 +72
            for (var at = 0; at + 4 <= (int)size;)
            {
                int length = BitConverter.ToUInt16(buffer, at);
                if (length == 0)
                    break;
                if (data[at + 3] == 0x12 && at + 32 + 80 <= (int)size && if_indextoname(BitConverter.ToUInt16(buffer, at + 12), name) != null
                    && name[0] == (byte)'e' && name[1] == (byte)'n')
                {
                    rx += BitConverter.ToUInt64(buffer, at + 32 + 64);
                    tx += BitConverter.ToUInt64(buffer, at + 32 + 72);
                }
                at += length;
            }
        }
        return (rx, tx);
    }
}

/// <summary>喇叭音量與關閉螢幕</summary>
internal sealed class MacDeviceControls : IDeviceControls
{
    public (int Volume, bool Muted)? GetAudio() => MacNative.ms_audio_get(out var volume, out var muted) != 0 ? ((int)Math.Round(volume * 100), muted != 0) : null;

    public (int Volume, bool Muted)? SetAudio(int? volume, bool? mute)
        => MacNative.ms_audio_set(volume is { } v ? Math.Clamp(v, 0, 100) / 100.0 : -1, mute switch { true => 1, false => 0, null => -1 }) != 0 ? GetAudio() : null;

    public bool ScreenOff()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/pmset", "displaysleepnow") { UseShellExecute = false });
            return process != null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
