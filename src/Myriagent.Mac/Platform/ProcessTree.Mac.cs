using System.Diagnostics;
using Myriagent.Background;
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
/// app 當掉時 CLI 的 stdin 會關閉，四家 CLI 都會自己結束，不必另外收
/// </summary>
internal static class ChildProcessJob
{
    private static readonly object Gate = new();
    private static readonly List<ProcessStamp> Roots = new();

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
