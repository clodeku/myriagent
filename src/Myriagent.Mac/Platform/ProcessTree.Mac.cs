using System.Diagnostics;
using Myriagent.Background;
using Myriagent.Core;
using Myriagent.Platform;

namespace Myriagent.Agents;

internal sealed partial class ProcessTreeSnapshot
{
    private static long? TryGetStartTicks(int processId) => MacProcess.Read(processId) is { Zombie: false } info ? info.StartTicks : null;

    /// <summary>所有程序的 (PID, 父 PID)</summary>
    internal static List<(int Id, int ParentId)> ReadProcessTable() => MacProcess.ReadAll().Select(p => (p.Pid, p.ParentPid)).ToList();
}

internal sealed partial class ProcessTreeIo
{
    internal static (long Start, ulong Io, ulong Cpu, ulong? Mem)? ReadProcess(int processId)
    {
        if (MacProcess.Read(processId) is not { } info || MacProcess.Usage(processId) is not { } usage)
            return null;
        return (info.StartTicks, usage.Io, usage.Cpu, info.Zombie ? null : usage.Memory);
    }
}

/// <summary>
/// app 開的 CLI 程序（Windows 是工作物件，Mac 沒有對應的東西）：記下開過的根，「在不在裡面」看它是不是其中一個還活著的根或它的子孫。
/// Windows 的 app 當掉時系統會結束工作物件裡的程序；Mac 上 CLI 的 stdin 雖然關了，它還是會把正在做的那一輪做完（可能好幾分鐘），
/// 下次啟動又接續同一個對話，就有兩個 CLI 同時改同一批檔案。所以根另外記在檔案裡，啟動時先把上次留下的結束（<see cref="EndLeftovers"/>）
/// </summary>
internal static class ChildProcessJob
{
    private static readonly object Gate = new();
    private static readonly List<ProcessStamp> Roots = new();

    private static string RootsFile => Path.Combine(AppPaths.Root, "run", "cli-roots.txt");

    public static bool IsCreated
    {
        get
        {
            lock (Gate)
                return Roots.Count > 0;
        }
    }

    public static void TryAssign(Process process)
    {
        if (MacProcess.Read(process.Id) is not { } info)
            return;
        lock (Gate)
        {
            Roots.RemoveAll(r => MacProcess.Read(r.Id) is not { Zombie: false } alive || alive.StartTicks != r.StartTimeUtcTicks);
            Roots.Add(new ProcessStamp(info.Pid, info.StartTicks));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RootsFile)!);
                File.WriteAllLines(RootsFile, Roots.Select(r => $"{r.Id} {r.StartTimeUtcTicks}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"記不下 CLI 程序：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 啟動時（拿到單一實例、載入對話之前）：結束上次的 app 留下的 CLI。只結束記下的根——啟動時間對得上（PID 會重複使用）而且父程序已經不在（變成 1）；
    /// 它開的程式不動，和 Windows 一樣（代理替使用者開的伺服器不跟著 app 結束）
    /// </summary>
    public static int EndLeftovers()
    {
        try
        {
            if (!File.Exists(RootsFile))
                return 0;
            var ended = 0;
            foreach (var line in File.ReadAllLines(RootsFile))
            {
                var parts = line.Split(' ');
                if (parts.Length == 2 && int.TryParse(parts[0], out var pid) && long.TryParse(parts[1], out var start)
                    && MacProcess.Read(pid) is { Zombie: false, ParentPid: 1 } info && info.StartTicks == start && MacProcess.Signal(pid, MacProcess.SignalKill))
                    ended++;
            }
            File.Delete(RootsFile);
            return ended;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"讀不到上次的 CLI 程序：{ex.Message}");
            return 0;
        }
    }

    /// <summary>代理主機只有 Windows 有：Mac 的 CLI 都直接開</summary>
    public static IntPtr AttachHostJob(string name) => IntPtr.Zero;

    public static void DetachHostJob(IntPtr handle)
    {
    }

    public static bool Contains(int processId)
    {
        List<ProcessStamp> roots;
        lock (Gate)
            roots = [.. Roots];
        // 往上找父程序，碰到其中一個根就是（中間的程序結束、父程序變成 1 的就不是）
        for (var depth = 0; depth < 64 && processId > 1; depth++)
        {
            if (MacProcess.Read(processId) is not { } info || (depth == 0 && info.Zombie))
                return false;
            if (roots.Any(r => r.Id == info.Pid && r.StartTimeUtcTicks == info.StartTicks))
                return true;
            processId = info.ParentPid;
        }
        return false;
    }

    public static IReadOnlyList<int> GetProcessIds()
    {
        List<ProcessStamp> roots;
        lock (Gate)
            roots = [.. Roots];
        if (roots.Count == 0)
            return Array.Empty<int>();
        var all = MacProcess.ReadAll().Where(p => !p.Zombie).ToDictionary(p => p.Pid);
        var table = all.Values.Select(p => (p.Pid, p.ParentPid)).ToList();
        return roots.Where(r => all.TryGetValue(r.Id, out var p) && p.StartTicks == r.StartTimeUtcTicks)
            .SelectMany(r => ProcessTreeSnapshot.FindDescendants(r.Id, r.StartTimeUtcTicks, table, pid => all.TryGetValue(pid, out var p) ? p.StartTicks : null))
            .Select(p => p.Id).Distinct().ToList();
    }
}

internal static class ProcessImage
{
    public static string? TryGetPath(int processId) => MacProcess.PathOf(processId);
}
