using System.Runtime.InteropServices;
using System.Text;

namespace Myriagent.Platform;

/// <summary>一個程序的基本資料</summary>
/// <param name="StartTicks">啟動時間（UTC 的 DateTime ticks；和 PID 一起認一個程序，PID 會被重複使用）</param>
internal readonly record struct MacProcessInfo(int Pid, int ParentPid, long StartTicks, uint Uid, string Name, bool Zombie);

/// <summary>
/// 以 libproc 與 sysctl 讀程序（只讀；同一個使用者的程序都讀得到，別的使用者的只有部分）。啟動時間一律用核心記的 pbi_start：
/// .NET 的 Process.StartTime 在 Mac 上由開機時間換算，前後幾次可能差幾毫秒，不能拿來認程序
/// </summary>
internal static unsafe partial class MacProcess
{
    private const int ProcPidTBsdInfo = 3;
    private const int ZombieStatus = 5;
    private const int RusageInfoV4 = 4;

    // struct proc_bsdinfo（sys/proc_info.h）：136 位元組
    [StructLayout(LayoutKind.Explicit, Size = 136)]
    private struct BsdInfo
    {
        [FieldOffset(4)] public uint Status;
        [FieldOffset(12)] public uint Pid;
        [FieldOffset(16)] public uint ParentPid;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(48)] public fixed byte Comm[16];
        [FieldOffset(64)] public fixed byte Name[32];
        [FieldOffset(120)] public ulong StartSeconds;
        [FieldOffset(128)] public ulong StartMicroseconds;
    }

    // struct rusage_info_v4（sys/resource.h）的前段；後面的欄位用不到，但緩衝要夠大
    [StructLayout(LayoutKind.Explicit, Size = 512)]
    private struct Rusage
    {
        [FieldOffset(16)] public ulong UserTime;
        [FieldOffset(24)] public ulong SystemTime;
        [FieldOffset(72)] public ulong PhysicalFootprint;
        [FieldOffset(144)] public ulong DiskRead;
        [FieldOffset(152)] public ulong DiskWritten;
        [FieldOffset(248)] public ulong Instructions;
        [FieldOffset(256)] public ulong Cycles;
    }

    [LibraryImport("libSystem.dylib")] private static partial int proc_listallpids(int* buffer, int size);
    [LibraryImport("libSystem.dylib")] private static partial int proc_pidinfo(int pid, int flavor, ulong arg, void* buffer, int size);
    [LibraryImport("libSystem.dylib")] private static partial int proc_pidpath(int pid, byte* buffer, uint size);
    [LibraryImport("libSystem.dylib")] private static partial int proc_pid_rusage(int pid, int flavor, Rusage* buffer);
    [LibraryImport("libSystem.dylib", SetLastError = true)] private static partial int sysctl(int* name, uint count, void* old, nuint* oldSize, void* fresh, nuint freshSize);
    [LibraryImport("libSystem.dylib")] private static partial int mach_timebase_info(uint* info);
    [LibraryImport("libSystem.dylib", SetLastError = true)] private static partial int kill(int pid, int signal);
    [LibraryImport("libSystem.dylib", SetLastError = true)] private static partial int setpriority(int which, uint who, int value);
    [LibraryImport("libSystem.dylib")] private static partial int getpriority(int which, uint who);
    [LibraryImport("libSystem.dylib")] private static partial uint getuid();

    public const int SignalStop = 17, SignalContinue = 19, SignalKill = 9, SignalTerminate = 15;

    private static readonly double NanosecondsPerTick = ReadTimebase();

    private static double ReadTimebase()
    {
        var info = stackalloc uint[2];
        return mach_timebase_info(info) == 0 && info[1] != 0 ? (double)info[0] / info[1] : 1;
    }

    public static uint CurrentUser => getuid();

    public static MacProcessInfo? Read(int pid)
    {
        if (pid <= 0)
            return null;
        BsdInfo info;
        if (proc_pidinfo(pid, ProcPidTBsdInfo, 0, &info, sizeof(BsdInfo)) != sizeof(BsdInfo))
            return null;
        var name = Text(info.Name, 32);
        return new MacProcessInfo((int)info.Pid, (int)info.ParentPid,
            DateTime.UnixEpoch.Ticks + (long)info.StartSeconds * TimeSpan.TicksPerSecond + (long)info.StartMicroseconds * 10,
            info.Uid, name.Length > 0 ? name : Text(info.Comm, 16), info.Status == ZombieStatus);
    }

    private static string Text(byte* bytes, int length)
    {
        var n = 0;
        while (n < length && bytes[n] != 0)
            n++;
        return Encoding.UTF8.GetString(bytes, n);
    }

    public static List<MacProcessInfo> ReadAll()
    {
        var capacity = Math.Max(1024, proc_listallpids(null, 0) + 256);
        var pids = new int[capacity];
        int count;
        fixed (int* p = pids)
            count = proc_listallpids(p, capacity * sizeof(int));
        var result = new List<MacProcessInfo>(Math.Max(0, count));
        for (var i = 0; i < count && i < capacity; i++)
        {
            if (Read(pids[i]) is { } info)
                result.Add(info);
        }
        return result;
    }

    /// <summary>執行檔的完整路徑；讀不到回 null</summary>
    public static string? PathOf(int pid)
    {
        var buffer = stackalloc byte[4096];
        var length = proc_pidpath(pid, buffer, 4096);
        return length > 0 ? Encoding.UTF8.GetString(buffer, length) : null;
    }

    /// <summary>用掉的 CPU（100 奈秒）、讀寫磁碟的位元組、記憶體（同「活動監視器」的記憶體欄）、CPU 週期；讀不到回 null</summary>
    public static (ulong Cpu, ulong Io, ulong Memory, ulong Cycles)? Usage(int pid)
    {
        Rusage usage;
        if (proc_pid_rusage(pid, RusageInfoV4, &usage) != 0)
            return null;
        var cpu = (ulong)((usage.UserTime + usage.SystemTime) * NanosecondsPerTick / 100);
        // 週期數讀不到的機型（虛擬機）以 CPU 時間代替：只拿來看有沒有增加
        return (cpu, usage.DiskRead + usage.DiskWritten, usage.PhysicalFootprint, usage.Cycles != 0 ? usage.Cycles : cpu);
    }

    /// <summary>命令列參數與環境變數（KERN_PROCARGS2：同一個使用者的程序；系統內建的程式讀不到環境變數）</summary>
    public static (IReadOnlyList<string> Arguments, IReadOnlyList<string> Environment)? ArgumentsOf(int pid)
    {
        var name = stackalloc int[3] { 1, 49, pid };   // CTL_KERN、KERN_PROCARGS2
        nuint size = 0;
        if (sysctl(name, 3, null, &size, null, 0) != 0 || size < 8)
            return null;
        var buffer = new byte[(int)Math.Min(size, 1u << 20)];
        size = (nuint)buffer.Length;
        fixed (byte* data = buffer)
        {
            if (sysctl(name, 3, data, &size, null, 0) != 0)
                return null;
        }
        // int argc、執行檔路徑、補零、argv…、envp…（都以 NUL 結尾）
        var argc = BitConverter.ToInt32(buffer, 0);
        var at = Array.IndexOf(buffer, (byte)0, 4);
        if (at < 0)
            return null;
        while (at < (int)size && buffer[at] == 0)
            at++;
        var strings = new List<string>();
        while (at < (int)size)
        {
            var end = Array.IndexOf(buffer, (byte)0, at, (int)size - at);
            if (end < 0)
                end = (int)size;
            if (end == at && strings.Count >= argc)
                break;
            strings.Add(Encoding.UTF8.GetString(buffer, at, end - at));
            at = end + 1;
        }
        argc = Math.Clamp(argc, 0, strings.Count);
        return (strings.Take(argc).ToList(), strings.Skip(argc).ToList());
    }

    /// <summary>可以給人看、也拆得回來的命令列（有空白的參數加引號）</summary>
    public static string? CommandLineOf(int pid) => ArgumentsOf(pid) is { } a
        ? string.Join(' ', a.Arguments.Select(x => x.Length == 0 || x.Any(c => char.IsWhiteSpace(c)) ? "\"" + x.Replace("\"", "\\\"") + "\"" : x)) : null;

    public static bool Signal(int pid, int signal) => pid > 1 && kill(pid, signal) == 0;

    /// <summary>降成最低的 CPU 優先權（nice 20）；之後開的子程序沿用</summary>
    public static bool SetLowPriority(int pid) => getpriority(0, (uint)pid) >= 20 || setpriority(0, (uint)pid, 20) == 0;
}
