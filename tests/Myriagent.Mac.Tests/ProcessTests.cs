using System.Collections.Concurrent;
using System.Diagnostics;
using Myriagent.Agents;
using Myriagent.Background;
using Myriagent.Core;
using Myriagent.Launch;
using Myriagent.Platform;
using Myriagent.Remote;
using Myriagent.RemoteExec;
using Myriagent.Sync;
using Xunit;

namespace Myriagent.Mac.Tests;

/// <summary>讀程序、執行列開的程式、別台送來的指令：對真的程序跑</summary>
public sealed class ProcessTests : IDisposable
{
    private readonly TestFolder temp = new();

    public void Dispose() => temp.Dispose();

    private static bool Alive(int pid) => MacProcess.Read(pid) is { Zombie: false };

    /// <summary>腳本把自己開的程序的 PID 寫進檔</summary>
    private async Task<int> PidIn(string file)
    {
        var path = Path.Combine(temp.Root, file);
        Assert.True(await TestFolder.UntilAsync(() => File.Exists(path) && int.TryParse(File.ReadAllText(path), out _)), "腳本沒有寫出 PID");
        return int.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void 讀得到自己與子程序的資料()
    {
        var self = MacProcess.Read(Environment.ProcessId)!.Value;
        Assert.Equal(MacProcess.CurrentUser, self.Uid);
        Assert.InRange(DateTime.UtcNow - new DateTime(self.StartTicks, DateTimeKind.Utc), TimeSpan.Zero, TimeSpan.FromMinutes(5));
        var info = new ProcessStartInfo("/bin/sleep") { ArgumentList = { "30" }, Environment = { ["MYRIAGENT_TEST_MARK"] = "值 1" } };
        using var child = Process.Start(info)!;
        try
        {
            Assert.Equal(Environment.ProcessId, MacProcess.Read(child.Id)!.Value.ParentPid);
            Assert.Equal("/bin/sleep", MacProcess.PathOf(child.Id));
            var arguments = MacProcess.ArgumentsOf(child.Id)!.Value;
            Assert.Equal(["/bin/sleep", "30"], arguments.Arguments);
            // 系統內建的程式（SIP）看不到環境變數：自己開的 CLI 看得到（Mac 實機以假 API 的對話驗過）
            Assert.All(arguments.Environment, e => Assert.Contains('=', e));
            Assert.Contains(MacProcess.ReadAll(), p => p.Pid == child.Id);
        }
        finally
        {
            child.Kill();
        }
    }

    [Fact]
    public async Task 執行列_輸出與結束碼()
    {
        var lines = new ConcurrentQueue<string>();
        using var process = new LaunchProcessStarter().RunAttached(new LaunchCommand("/bin/sh", ["-c", "echo 中文; echo 錯誤 >&2; exit 7"], temp.Root), lines.Enqueue);
        Assert.Equal(7, await process.Exited.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["中文", "錯誤"], lines.Order());
    }

    [Fact]
    public async Task 執行列_暫停繼續與停止整棵樹_中間的程序先結束也找得到()
    {
        // 殼層 → sh（1 秒後結束）→ sleep：sleep 的父程序之後不在了
        using var process = new LaunchProcessStarter().RunAttached(
            new LaunchCommand("/bin/sh", ["-c", "sh -c 'sleep 61 & echo $! > a; sleep 1' & wait; sleep 62"], temp.Root), _ => { });
        var sleeping = await PidIn("a");
        Assert.True(await TestFolder.UntilAsync(() => process.Processes().Count >= 4));
        Assert.True(await TestFolder.UntilAsync(() => MacProcess.Read(sleeping)!.Value.ParentPid == 1), "中間的還沒結束");
        Assert.True(process.Suspend());
        Assert.True(await TestFolder.UntilAsync(() => State(sleeping).StartsWith('T')), State(sleeping));
        // 暫停 app 直接的子程序時，.NET 收子程序的執行緒一直空轉、握著鎖，之後開程序全部卡住
        var used = Environment.CpuUsage.TotalTime;
        var other = Task.Run(() => MacTools("/bin/echo", "好"));
        Assert.Same(other, await Task.WhenAny(other, Task.Delay(5000)));
        await Task.Delay(1000);
        Assert.True((Environment.CpuUsage.TotalTime - used).TotalMilliseconds < 700, "暫停期間 app 在空轉");
        Assert.True(process.Resume());
        Assert.True(await TestFolder.UntilAsync(() => State(sleeping).StartsWith('S')), State(sleeping));
        process.Kill();
        Assert.True(await TestFolder.UntilAsync(() => !Alive(sleeping)));
        await process.Exited.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 執行列_放開之後照樣執行_接回來_停得掉()
    {
        var log = Path.Combine(temp.Root, "out.log");
        IReadOnlyList<LaunchProcessRef> known;
        using (var process = new LaunchProcessStarter().Run(new LaunchCommand("/bin/sh", ["-c", "echo 開始; echo $$ > a; while :; do sleep 0.2; done"], temp.Root), log, _ => { }))
        {
            await PidIn("a");
            known = process.Processes();
        }
        var pid = await PidIn("a");
        await Task.Delay(300);
        Assert.True(Alive(pid), "放開不該結束它");
        var lines = new ConcurrentQueue<string>();
        using var back = new LaunchProcessStarter().Reattach(known, log, lines.Enqueue);
        Assert.NotNull(back);
        Assert.True(await TestFolder.UntilAsync(() => lines.Contains("開始")));
        back.Kill();
        await back.Exited.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Alive(pid));
        Assert.Null(new LaunchProcessStarter().Reattach(known, log, _ => { }));
    }

    [Fact]
    public async Task 執行列_主程序結束時剩下的子程序一起結束_建置的不收()
    {
        var starter = new LaunchProcessStarter();
        using (var app = starter.RunAttached(new LaunchCommand("/bin/sh", ["-c", "sleep 63 & echo $! > a; sleep 2.5"], temp.Root), _ => { }))
        {
            var left = await PidIn("a");
            await app.Exited.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await TestFolder.UntilAsync(() => !Alive(left)), "主程式關了，它開的還占著");
        }
        using var build = starter.Build(new LaunchCommand("/bin/sh", ["-c", "sleep 64 > /dev/null 2>&1 & echo $! > b; sleep 1.5"], temp.Root), _ => { });
        var server = await PidIn("b");
        await build.Exited.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Alive(server), "編譯伺服器留著");
        MacProcess.Signal(server, MacProcess.SignalKill);
    }

    [Fact]
    public async Task 執行列_輸出檔太大時清空_之後的照樣讀得到()
    {
        var log = Path.Combine(temp.Root, "big.log");
        var last = new ConcurrentQueue<string>();
        var command = new LaunchCommand("/bin/sh", ["-c", "yes 0123456789012345678901234567890123456789 | head -c 17000000; echo; sleep 2; echo 後來的; sleep 5"], temp.Root);
        using var process = new LaunchProcessStarter().Run(command, log, line =>
        {
            if (!line.StartsWith('0'))
                last.Enqueue(line);
        });
        Assert.True(await TestFolder.UntilAsync(() => last.Contains("後來的"), 20));
        Assert.InRange(new FileInfo(log).Length, 0, 1_000_000);
        process.Kill();
    }

    [Fact]
    public async Task 上次當掉留下的CLI_啟動時結束_別人的不動()
    {
        AppPaths.Override(temp.Dir("data"));
        try
        {
            using var shell = Process.Start("/bin/sh", ["-c", $"sleep 65 > /dev/null 2>&1 & echo $! > {temp.Root}/a; sleep 66 > /dev/null 2>&1 & echo $! > {temp.Root}/b"])!;
            await shell.WaitForExitAsync(TestContext.Current.CancellationToken);
            int orphan = await PidIn("a"), reused = await PidIn("b");
            using var own = Process.Start("/bin/sleep", ["67"])!;
            ChildProcessJob.TryAssign(own);
            var file = Path.Combine(AppPaths.Root, "run", "cli-roots.txt");
            Assert.Contains($"{own.Id} ", File.ReadAllText(file));
            File.AppendAllLines(file, [$"{orphan} {MacProcess.Read(orphan)!.Value.StartTicks}", $"{reused} 1", "壞掉的一行"]);
            Assert.Equal(1, ChildProcessJob.EndLeftovers());
            Assert.True(await TestFolder.UntilAsync(() => !Alive(orphan)));
            Assert.True(Alive(own.Id), "還有父程序的不是孤兒");
            Assert.True(Alive(reused), "啟動時間對不上：PID 已經是別的程式");
            Assert.False(File.Exists(file));
            Assert.Equal(0, ChildProcessJob.EndLeftovers());
            own.Kill();
            MacProcess.Signal(reused, MacProcess.SignalKill);
        }
        finally
        {
            AppPaths.Override(null);
        }
    }

    [Theory]
    [InlineData("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", true)]
    [InlineData("/opt/homebrew/Cellar/python@3.13/3.13.1/Frameworks/Python.framework/Versions/3.13/Resources/Python.app/Contents/MacOS/Python", false)]
    [InlineData("/Applications/Xcode.app/Contents/Developer/usr/bin/git", false)]
    [InlineData("/opt/homebrew/bin/node", false)]
    public void 命令列程式放在app包裡的不算視窗程式(string path, bool app) => Assert.Equal(app, NativeProcessSnapshot.IsAppProgram(path));

    private static string State(int pid) => MacTools("/bin/ps", "-o", "stat=", "-p", pid.ToString()).Trim();

    private static string MacTools(string file, params string[] arguments)
    {
        try
        {
            return Myriagent.Schedules.MacTool.Run(file, arguments);
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static RemoteExecRequest Request(string script, string? folder = null, int timeout = 30, string? shell = null) => new(shell ?? RemoteExecRules.Zsh, script, folder, timeout, null);

    private async Task<List<ExecChunk>> RunRemoteAsync(RemoteExecRequest request)
    {
        var sent = new ConcurrentQueue<ExecChunk>();
        using var runner = new RemoteExecRunner(sent.Enqueue, new DenyAll(), temp.Dir("scripts"), () => false);
        Assert.Null(runner.Check(request));
        runner.Start("01J9QZ3K8M5R7T2V4W6X8Y0001", request, "電腦「B」");
        Assert.True(await TestFolder.UntilAsync(() => sent.Any(c => c.Kind == RemoteExecRules.KindExit), 40));
        return sent.OrderBy(c => c.Seq).ToList();
    }

    private static string Text(IEnumerable<ExecChunk> chunks, string kind) => string.Concat(chunks.Where(c => c.Kind == kind).Select(c => c.Text));

    [Fact]
    public async Task 遠端指令_中文輸出_結束碼_工作資料夾_最低優先權()
    {
        var folder = temp.Dir("工作 資料夾");
        var chunks = await RunRemoteAsync(Request("pwd\necho 錯誤 >&2\nps -o nice= -p $$\nexit 3", folder));
        Assert.Equal(3, chunks[^1].ExitCode);
        var output = Text(chunks, RemoteExecRules.KindOut).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(folder, output[0]);
        Assert.Equal("20", output[1].Trim());
        Assert.Contains("錯誤", Text(chunks, RemoteExecRules.KindErr));
        Assert.Empty(Directory.EnumerateFiles(temp.Dir("scripts")));
    }

    [Fact]
    public async Task 遠端指令_逾時結束整棵樹()
    {
        var chunks = await RunRemoteAsync(Request($"sleep 62 & echo $! > '{temp.Root}/a'\nwait", timeout: 2));
        Assert.Equal(RemoteExecRules.ExitTimeout, chunks[^1].Code);
        var pid = await PidIn("a");
        Assert.True(await TestFolder.UntilAsync(() => !Alive(pid)), "子程序還在");
    }

    [Fact]
    public async Task 遠端指令_高風險的沒有人同意就不執行()
    {
        var marker = Path.Combine(temp.Root, "ran");
        var chunks = await RunRemoteAsync(Request($"touch '{marker}'; sudo shutdown -h now"));
        Assert.Equal(RemoteExecRules.ExitDenied, chunks[^1].Code);
        Assert.False(File.Exists(marker));
    }

    private sealed class DenyAll : IRemoteExecConfirmer
    {
        public Task<RemoteExecConfirmResult> ConfirmAsync(RemoteExecConfirmation confirmation, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(RemoteExecConfirmResult.Denied);
    }
}
