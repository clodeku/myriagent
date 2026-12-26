using System.Diagnostics;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Platform;

namespace Myriagent.Background;

/// <summary>
/// 列程序（背景程式的偵測；Windows 的對應在 NativeProcessSnapshot.cs）。規則（BackgroundProgramRules、BackgroundHealthRules）以 Windows 的執行檔名稱寫，
/// 這裡把名稱換成同一套（bash → bash.exe、Google Chrome Helper → chrome.exe），兩個平台才用得上同一份規則；給人看的時候規則自己拿掉 .exe
/// </summary>
internal sealed class NativeProcessSnapshot : IProcessSnapshotSource
{
    private sealed record Entry(string Kernel, string? Marker, bool IsConsole, string? CommandLine, string Name);

    private readonly Dictionary<(int Pid, long Start), Entry> cache = new();
    private readonly uint user = MacProcess.CurrentUser;

    public IReadOnlyList<ProcessRow> Snapshot()
    {
        var rows = new List<ProcessRow>();
        var seen = new HashSet<(int, long)>();
        foreach (var info in MacProcess.ReadAll())
        {
            if (info.Uid != user || info.Zombie)
                continue;
            var key = (info.Pid, info.StartTicks);
            seen.Add(key);
            // 殼層以 exec 換成別的程式時 PID 與啟動時間都不變、名稱會變：重看一次
            if (!cache.TryGetValue(key, out var entry) || entry.Kernel != info.Name)
                cache[key] = entry = Inspect(info);
            rows.Add(new ProcessRow(info.Pid, info.ParentPid, FileTime(info.StartTicks), entry.Name, entry.Marker, entry.Marker == null ? null : entry.IsConsole, entry.CommandLine));
        }
        foreach (var gone in cache.Keys.Where(k => !seen.Contains(k)).ToList())
            cache.Remove(gone);
        return rows;
    }

    public static long FileTime(long utcTicks) => new DateTime(utcTicks, DateTimeKind.Utc).ToFileTimeUtc();

    private static Entry Inspect(MacProcessInfo info)
    {
        var path = MacProcess.PathOf(info.Pid);
        var name = NameOf(path is { Length: > 0 } ? Path.GetFileName(path) : info.Name);
        var arguments = MacProcess.ArgumentsOf(info.Pid);
        var marker = arguments is { } a ? BackgroundProgramRules.MarkerOf(string.Join('\0', a.Environment) + "\0") : null;
        return new Entry(info.Name, marker, path == null || !IsAppProgram(path), marker == null ? null : MacProcess.CommandLineOf(info.Pid), name);
    }

    /// <summary>
    /// 有視窗的 app 的執行檔（在 .app 包裡）。Python 的框架版（Homebrew、python.org）與 Xcode 的命令列工具也放在 .app 裡，但它們是命令列程式
    /// </summary>
    internal static bool IsAppProgram(string path)
        => path.Contains(".app/Contents/", StringComparison.Ordinal) && !path.Contains("/Python.app/Contents/", StringComparison.Ordinal)
           && !path.Contains(".app/Contents/Developer/", StringComparison.Ordinal);

    internal static string NameOf(string name)
    {
        var plain = name switch
        {
            _ when name.StartsWith("Google Chrome", StringComparison.Ordinal) || name.StartsWith("chrome-headless-shell", StringComparison.Ordinal) => "chrome",
            _ when name.StartsWith("Microsoft Edge", StringComparison.Ordinal) => "msedge",
            _ when name.StartsWith("Chromium", StringComparison.Ordinal) => "chromium",
            _ when name.StartsWith("Brave Browser", StringComparison.Ordinal) => "brave",
            _ when name.StartsWith("Python", StringComparison.Ordinal) || name.StartsWith("python3", StringComparison.Ordinal) => "python",
            _ => name,
        };
        return plain + ".exe";
    }
}

/// <summary>背景程式的追蹤與停止（Windows 的對應在 NativeProgramControl.cs）。別人的子程序讀不到結束碼：只知道結束了</summary>
internal sealed class NativeProgramControl : IProgramProcessControl
{
    private static bool Same(int pid, long createdAt)
        => MacProcess.Read(pid) is { Zombie: false } info && NativeProcessSnapshot.FileTime(info.StartTicks) == createdAt;

    public bool Watch(int pid, long createdAt) => Same(pid, createdAt);

    public bool IsAlive(int pid, long createdAt) => Same(pid, createdAt);

    public (int? ExitCode, long? ExitedAt) Release(int pid, long createdAt) => (null, null);

    public bool KillTree(int pid, long createdAt)
    {
        if (!Same(pid, createdAt))
            return false;
        var tree = ProcessTreeSnapshot.Capture(pid);
        var killed = MacProcess.Signal(pid, MacProcess.SignalKill);
        tree.KillAlive();
        return killed;
    }

    public void Dispose()
    {
    }
}

/// <summary>程序的生命跡象（背景工作健檢；Windows 的對應在 BackgroundHealthProbe.cs）</summary>
internal sealed class NativeProcessVitals : IProcessVitals
{
    public ulong? Cycles(int pid, long createdAt)
    {
        if (MacProcess.Read(pid) is not { Zombie: false } info || NativeProcessSnapshot.FileTime(info.StartTicks) != createdAt)
            return null;
        return MacProcess.Usage(pid)?.Cycles ?? 0;
    }

    /// <summary>監聽中的連接埠是誰的：系統內建的 lsof（只看這個使用者的 TCP LISTEN；約 0.1 秒，每分鐘一次）</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> ListeningPorts()
    {
        var result = new Dictionary<int, IReadOnlyList<int>>();
        try
        {
            var psi = new ProcessStartInfo("/usr/sbin/lsof") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-nP", "-iTCP", "-sTCP:LISTEN", "-a", "-u", MacProcess.CurrentUser.ToString(), "-Fpn" })
                psi.ArgumentList.Add(argument);
            using var process = Process.Start(psi);
            if (process == null)
                return result;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var reading = process.StandardOutput.ReadToEndAsync();
            if (!reading.Wait(5000))
            {
                process.Kill();
                Log.Warn("lsof 沒有在 5 秒內回覆，這次不知道哪些程式在監聽連接埠");
                return result;
            }
            var text = reading.Result;
            foreach (var (pid, port) in ParseLsof(text))
            {
                if (!result.TryGetValue(pid, out var ports))
                    result[pid] = ports = new List<int>();
                if (!ports.Contains(port))
                    ((List<int>)ports).Add(port);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            Log.Warn($"讀監聽的連接埠失敗：{ex.Message}");
        }
        return result;
    }

    /// <summary>lsof -F pn 的輸出：p＝PID、n＝位址:連接埠</summary>
    internal static IEnumerable<(int Pid, int Port)> ParseLsof(string text)
    {
        var pid = 0;
        foreach (var line in text.Split('\n'))
        {
            if (line.Length < 2)
                continue;
            if (line[0] == 'p')
                _ = int.TryParse(line.AsSpan(1), out pid);
            else if (line[0] == 'n' && pid > 0 && line.LastIndexOf(':') is var colon and > 0 && int.TryParse(line.AsSpan(colon + 1), out var port))
                yield return (pid, port);
        }
    }
}
