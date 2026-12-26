using System.Diagnostics;
using System.Runtime.InteropServices;
using Myriagent.Hub;

namespace Myriagent.Background;

/// <summary>背景工作健檢的取樣來源（中樞以 AttachBackgroundHealth 接上；測試換成假的）</summary>
internal interface IBackgroundHealthProbe
{
    /// <summary>
    /// 讀這些對話的背景工作現在的樣子（對話 id → 各背景工作讀到的，和 <see cref="HealthTarget.Works"/> 同順序）。背景執行緒呼叫、同一時間只有一個；
    /// 讀不到程序表時回空的（中樞照舊、不動狀態）
    /// </summary>
    IReadOnlyDictionary<string, IReadOnlyList<HealthReading>> Sample(IReadOnlyList<HealthTarget> targets);
}

/// <summary>程序的生命跡象（測試換成假的）</summary>
internal interface IProcessVitals
{
    /// <summary>這個程序（PID＋建立時間）還在跑的話回它累計用掉的 CPU 週期數（讀不到是 0）；已經結束、PID 換了人回 null</summary>
    ulong? Cycles(int pid, long createdAt);

    /// <summary>PID → 它在監聽的 TCP 連接埠（IPv4 與 IPv6）</summary>
    IReadOnlyDictionary<int, IReadOnlyList<int>> ListeningPorts();
}

/// <summary>
/// 背景工作健檢的探針：列一次程序（<see cref="IProcessSnapshotSource"/>，帶對話標記的才有命令列），把每個對話的背景工作對到程序
/// （<see cref="BackgroundHealthRules.Resolve"/>），再讀對到的程序還在不在、用了多少 CPU、有沒有在監聽連接埠。一律只讀
/// </summary>
internal sealed class BackgroundHealthProbe(IProcessSnapshotSource snapshots, IProcessVitals vitals) : IBackgroundHealthProbe
{
    /// <summary>正式的：程序表與生命跡象都讀 Win32（自己的一份程序快照：它記著每個程序讀過的標記，不和別的掃描共用）</summary>
    public static BackgroundHealthProbe CreateDefault() => new(new NativeProcessSnapshot(), new NativeProcessVitals());

    public IReadOnlyDictionary<string, IReadOnlyList<HealthReading>> Sample(IReadOnlyList<HealthTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var result = new Dictionary<string, IReadOnlyList<HealthReading>>(StringComparer.Ordinal);
        if (targets.Count == 0)
            return result;
        var rows = snapshots.Snapshot();
        if (rows.Count == 0)
            return result;
        var present = rows.Select(r => new HealthStamp(r.Pid, r.CreatedAt)).ToHashSet();
        var cycles = new Dictionary<HealthStamp, ulong?>();
        ulong? CyclesOf(HealthStamp stamp)
        {
            if (!cycles.TryGetValue(stamp, out var value))
                cycles[stamp] = value = vitals.Cycles(stamp.Pid, stamp.CreatedAt);
            return value;
        }
        List<HealthProcess> Living(IReadOnlyList<ProcessRow> list)
        {
            var living = new List<HealthProcess>(list.Count);
            foreach (var row in list)
            {
                if (CyclesOf(new HealthStamp(row.Pid, row.CreatedAt)) is { } used)
                    living.Add(new HealthProcess(row.Pid, row.CreatedAt, used));
            }
            return living;
        }

        IReadOnlyDictionary<int, IReadOnlyList<int>>? ports = null;
        foreach (var target in targets)
        {
            // 上次對到的程序裡已經結束的（結束了但還有人握著 handle 的仍在程序表裡）：對程序時當成不在
            var dead = new HashSet<HealthStamp>();
            foreach (var work in target.Works)
            {
                foreach (var stamp in work.Root is { } root ? work.Members.Append(root) : work.Members)
                {
                    if (present.Contains(stamp) && CyclesOf(stamp) == null)
                        dead.Add(stamp);
                }
            }
            var readings = new List<HealthReading>(target.Works.Count);
            foreach (var members in BackgroundHealthRules.Resolve(rows, target, dead))
            {
                var alive = Living(members.Tree);
                var listening = new List<int>();
                if (alive.Count > 0)
                {
                    ports ??= vitals.ListeningPorts();
                    var living = alive.Select(p => p.Pid).ToHashSet();
                    foreach (var row in members.Tree)
                    {
                        if (living.Contains(row.Pid) && BackgroundHealthRules.CountsAsServer(row.Name) && ports.TryGetValue(row.Pid, out var owned))
                            listening.AddRange(owned);
                    }
                }
                readings.Add(new HealthReading(members.Id, members.Root, members.RootName, alive, Living(members.Loose), listening, members.Firm));
            }
            result[target.ConversationId] = readings;
        }
        return result;
    }
}

#if !MACOS
/// <summary>
/// 以 Win32 讀程序的生命跡象：<c>QueryProcessCycleTime</c>（累計的 CPU 週期數——比 GetProcessTimes 細：閒著的伺服器每分鐘只用幾十萬到一百萬週期，
/// GetProcessTimes 看起來是 0）與 <c>GetExtendedTcpTable</c>（監聽中的連接埠是誰的）。只用查詢權限、不改任何程序、不需要管理員
/// </summary>
internal sealed class NativeProcessVitals : IProcessVitals
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    public ulong? Cycles(int pid, long createdAt)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero)
        {
            // 開不了（提升權限的程序）：在程序表裡就當成還在，只是讀不到用量
            return Marshal.GetLastWin32Error() == ErrorAccessDenied ? 0UL : null;
        }
        try
        {
            if (!GetProcessTimes(handle, out var created, out _, out _, out _) || created != createdAt)
                return null;
            if (GetExitCodeProcess(handle, out var code) && code != StillActive)
                return null;
            return QueryProcessCycleTime(handle, out var used) ? used : 0UL;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public IReadOnlyDictionary<int, IReadOnlyList<int>> ListeningPorts()
    {
        var result = new Dictionary<int, IReadOnlyList<int>>();
        if (!OperatingSystem.IsWindows())
            return result;
        try
        {
            // MIB_TCPROW_OWNER_PID：state、localAddr、localPort、remoteAddr、remotePort、owningPid（各 4 位元組）
            Read(AfInet, rowSize: 24, portOffset: 8, pidOffset: 20, result);
            // MIB_TCP6ROW_OWNER_PID：localAddr（16）、localScopeId、localPort、remoteAddr（16）、remoteScopeId、remotePort、state、owningPid
            Read(AfInet6, rowSize: 56, portOffset: 20, pidOffset: 52, result);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or OutOfMemoryException)
        {
            Debug.WriteLine($"[NativeProcessVitals] 讀監聽的連接埠失敗：{ex.Message}");
        }
        return result;
    }

    private static void Read(int family, int rowSize, int portOffset, int pidOffset, Dictionary<int, IReadOnlyList<int>> result)
    {
        int size = 0;
        var status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);
        for (int attempt = 0; attempt < 4 && status == ErrorInsufficientBuffer && size > 0; attempt++)
        {
            // 兩次呼叫之間表可能變長：多留一點
            size += 1024;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                status = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0);
                if (status != 0)
                    continue;
                int count = Marshal.ReadInt32(buffer);
                for (int i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * rowSize;
                    // 連接埠是網路位元組順序，放在 DWORD 的前兩個位元組
                    int port = (Marshal.ReadByte(row, portOffset) << 8) | Marshal.ReadByte(row, portOffset + 1);
                    int pid = Marshal.ReadInt32(row, pidOffset);
                    if (port == 0 || pid <= 0)
                        continue;
                    if (!result.TryGetValue(pid, out var list))
                        result[pid] = list = new List<int>();
                    if (!list.Contains(port))
                        ((List<int>)list).Add(port);
                }
                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycleTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, int reserved);
}
#endif
