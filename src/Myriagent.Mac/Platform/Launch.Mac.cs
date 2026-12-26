using System.Diagnostics;
using System.Text;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Platform;

namespace Myriagent.Launch;

/// <summary>執行列的程序（Windows 的對應在 Launch/LaunchProcess.cs）：建置與 Debug 是 app 的子程序，Release 和 app 脫鉤（輸出寫檔、app 重開後接回）</summary>
internal sealed class LaunchProcessStarter : ILaunchProcessStarter
{
    // 建置工具留著的編譯伺服器不收
    public ILaunchProcess Build(LaunchCommand command, Action<string> onLine) => MacLaunchProcess.Start(command, null, onLine, endLeftovers: false);

    public ILaunchProcess RunAttached(LaunchCommand command, Action<string> onLine) => MacLaunchProcess.Start(command, null, onLine);

    public ILaunchProcess Run(LaunchCommand command, string logPath, Action<string> onLine) => MacLaunchProcess.Start(command, logPath, onLine);

    public ILaunchProcess? Reattach(IReadOnlyList<LaunchProcessRef> processes, string? logPath, Action<string> onLine) => MacLaunchProcess.Reattach(processes, logPath, onLine);
}

/// <summary>輸出的編碼：Mac 的主控台一律 UTF-8</summary>
internal static class LaunchNative
{
    public static uint GetOEMCP() => 65001;
}

/// <summary>
/// 一個根程序與它的整棵子孫（Mac 沒有工作物件）：記住看過的每一個，中間的程序先結束、子孫被系統接手之後照樣找得到。
/// 找子孫靠定期的程序表，剛開出來就脫離的可能漏掉
/// </summary>
internal sealed class MacProcessGroup(IEnumerable<ProcessStamp> roots)
{
    private readonly List<ProcessStamp> known = roots.ToList();

    /// <summary>還活著的（順便把新的子孫記下來）</summary>
    public List<ProcessStamp> Living()
    {
        var all = new Dictionary<int, long>();
        var table = new List<(int Id, int ParentId)>();
        foreach (var p in MacProcess.ReadAll())
        {
            if (p.Zombie || !all.TryAdd(p.Pid, p.StartTicks))
                continue;
            table.Add((p.Pid, p.ParentPid));
        }
        lock (known)
        {
            // 結束了的先拿掉：PID 會被重複使用，留著的話會把後來拿到同一個 PID 的別的程式（與它的子孫）當成自己的，停止時一起結束掉
            known.RemoveAll(p => !all.TryGetValue(p.Id, out var start) || start != p.StartTimeUtcTicks);
            foreach (var stamp in known.ToList())
            {
                foreach (var child in ProcessTreeSnapshot.FindDescendants(stamp.Id, stamp.StartTimeUtcTicks, table, pid => all.TryGetValue(pid, out var start) ? start : null))
                {
                    if (!known.Contains(child))
                        known.Add(child);
                }
            }
            return known.ToList();
        }
    }

    /// <param name="except">不送的那一個</param>
    public bool Signal(int signal, int except = 0)
    {
        var any = false;
        foreach (var process in Living())
            any |= process.Id != except && MacProcess.Signal(process.Id, signal);
        return any;
    }

    /// <summary>結束整棵樹：先全部停住再結束（逐一結束的話，還活著的父程序來得及再開新的）</summary>
    public bool Kill()
    {
        Signal(MacProcess.SignalStop);
        return Signal(MacProcess.SignalKill);
    }
}

internal sealed class MacLaunchProcess : ILaunchProcess
{
    /// <summary>多久記一次程序樹：主程序結束後要收掉的子程序，父程序沒了就只能靠之前記下的找到</summary>
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(1);

    private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource released = new();
    private readonly bool detached;
    private readonly MacProcessGroup group;
    private Process? process;
    private int child;

    private MacLaunchProcess(IEnumerable<ProcessStamp> known, bool detached)
    {
        group = new MacProcessGroup(known);
        this.detached = detached;
    }

    public Task<int> Exited => exited.Task;

    /// <param name="endLeftovers">主程序結束時剩下的子程序跟著結束（同 Windows；例：關掉 Electron 視窗後還占著連接埠的 vite）</param>
    public static MacLaunchProcess Start(LaunchCommand command, string? logPath, Action<string> onLine, bool endLeftovers = true)
    {
        // 中間隔一層殼層等它結束，不直接當 app 的子程序：app 直接的子程序一被暫停，.NET 收子程序的執行緒就一直空轉而且握著鎖
        // （macOS 的 waitid 連暫停的都回報），app 之後開程序、收結束碼全部卡住，直到它繼續執行
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = command.WorkingDirectory, UseShellExecute = false, RedirectStandardInput = true };
        IEnumerable<string> arguments;
        if (logPath == null)
        {
            psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            arguments = ["-c", "\"$@\" & wait $!", "sh"];
        }
        else
        {
            // 脫鉤：不收 HUP、輸出接到檔案（管線在 app 結束後會斷）
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllBytes(logPath, []);
            arguments = ["-c", "trap '' HUP; log=$1; shift; \"$@\" >>\"$log\" 2>&1 & wait $!", "sh", logPath];
        }
        foreach (var a in arguments.Append(command.FileName).Concat(command.Arguments))
            psi.ArgumentList.Add(a);
        var process = Process.Start(psi) ?? throw new InvalidOperationException("程序沒有啟動");
        process.StandardInput.Close();
        var info = MacProcess.Read(process.Id);
        var launched = new MacLaunchProcess(info is { } i ? [new ProcessStamp(i.Pid, i.StartTicks)] : [], logPath != null) { process = process, child = process.Id };
        var readers = new List<Task>();
        if (logPath == null)
        {
            readers.Add(PipeReadThread.Start($"launch {process.Id} stdout", () => Pump(process.StandardOutput.BaseStream, onLine)));
            readers.Add(PipeReadThread.Start($"launch {process.Id} stderr", () => Pump(process.StandardError.BaseStream, onLine)));
        }
        else
        {
            launched.Tail(logPath, onLine);
        }
        _ = Task.Run(async () =>
        {
            var ended = process.WaitForExitAsync();
            while (endLeftovers && await Task.WhenAny(ended, Task.Delay(WatchInterval)).ConfigureAwait(false) != ended && !launched.released.IsCancellationRequested)
                launched.Living();
            await ended.ConfigureAwait(false);
            if (endLeftovers && !launched.released.IsCancellationRequested)
                launched.Kill();
            await Task.WhenAny(Task.WhenAll(readers), Task.Delay(LaunchRules.OutputDrainTimeout)).ConfigureAwait(false);
            launched.exited.TrySetResult(process.ExitCode);
        });
        return launched;
    }

    public static MacLaunchProcess? Reattach(IReadOnlyList<LaunchProcessRef> processes, string? logPath, Action<string> onLine)
    {
        var alive = new List<ProcessStamp>();
        foreach (var p in processes)
        {
            if (MacProcess.Read(p.Pid) is { Zombie: false } i && FileTime(i.StartTicks) == p.Created)
                alive.Add(new ProcessStamp(p.Pid, i.StartTicks));
        }
        if (alive.Count == 0)
            return null;
        var root = alive[0];   // 主程序是第一個（Processes 照記下的順序）；它已經不在的話以還在的最早那一個代替，同 Windows
        var attached = new MacLaunchProcess(alive, detached: true);
        if (logPath != null)
            attached.Tail(logPath, onLine);
        _ = Task.Run(async () =>
        {
            // 不是自己的子程序：等不到結束碼，只知道結束了
            while (attached.Living().Contains(root) && !attached.released.IsCancellationRequested)
                await Task.Delay(WatchInterval).ConfigureAwait(false);
            if (attached.released.IsCancellationRequested)
                return;
            attached.Kill();
            attached.exited.TrySetResult(0);
        });
        return attached;
    }

    private static long FileTime(long ticks) => new DateTime(ticks, DateTimeKind.Utc).ToFileTimeUtc();

    private static void Pump(Stream stream, Action<string> onLine)
    {
        var splitter = new LaunchLineSplitter(Encoding.UTF8, onLine);
        var buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            splitter.Feed(buffer.AsSpan(0, read));
        splitter.Flush();
    }

    private void Tail(string logPath, Action<string> onLine, long maxLogBytes = LaunchRules.MaxLogFileBytes) => _ = PipeReadThread.Start("launch log", () =>
    {
        var splitter = new LaunchLineSplitter(Encoding.UTF8, onLine);
        using var stream = new FileStream(logPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        var buffer = new byte[8192];
        while (!released.IsCancellationRequested)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read > 0)
            {
                splitter.Feed(buffer.AsSpan(0, read));
                continue;
            }
            if (exited.Task.IsCompleted)
                break;
            // 讀完了而且太大：清空（程式以附加的方式寫，接著從開頭寫；清空之前那一瞬間寫的會丟掉，同 Windows）
            if (stream.Position >= maxLogBytes)
                stream.SetLength(0);
            Thread.Sleep(100);
        }
        splitter.Flush();
    });

    private List<ProcessStamp> Living() => group.Living();

    public void Kill() => group.Kill();

    /// <summary>中間那一層殼層不停住（理由見 <see cref="Start"/>；接回來的不是 app 的子程序，照停）</summary>
    public bool Suspend() => group.Signal(MacProcess.SignalStop, except: child);

    public bool Resume() => group.Signal(MacProcess.SignalContinue);

    public IReadOnlyList<LaunchProcessRef> Processes() => Living().Select(p => new LaunchProcessRef(p.Id, FileTime(p.StartTimeUtcTicks))).ToList();

    /// <summary>脫鉤的放開就好；Debug 與建置的跟著結束</summary>
    public void Dispose()
    {
        if (!detached && !exited.Task.IsCompleted)
            Kill();
        released.Cancel();
        process?.Dispose();
    }
}
