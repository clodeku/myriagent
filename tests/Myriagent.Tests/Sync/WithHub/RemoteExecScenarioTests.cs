using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Myriagent.Agents;
using Myriagent.Remote;
using Myriagent.RemoteExec;
using Myriagent.Sync;
using Myriagent.Tests.Sync.LongRun;
using Myriagent.Tests.TestSupport;
using FakeDevice;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;
using LongRunGate = Myriagent.Tests.Sync.LongRun.LongRun;

namespace Myriagent.Tests.Sync.WithHub;

/// <summary>
/// 遠端執行指令的端到端（docs/sync-protocol.md 14.11）：兩台整條桌面（tools/fake-device 的 DeviceRuntime，接上 RemoteExecService）配對到同一棵樹的 MyriagentHub 子程序，
/// 由真的 myriagent-remote.exe（測試輸出裡的那支）經 A 的本機管道下指令 → A 送 PeerCmd → 伺服器簽信封 → B 驗章、閘門、真的執行 cmd 與 PowerShell → 輸出經 ExecReply 回到 myriagent-remote。
/// 另驗高風險被 B 拒絕、myriagent-remote 中途被砍時 B 停止、B 關掉開關之後被拒、B 的遠端操作紀錄
/// </summary>
[Collection(MyriagentHubCollection.Name)]
public sealed class RemoteExecScenarioTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private const string Conversation = "5f3a0c1d2e3f4a5b6c7d8e9f0a1b2c3d";

    private static readonly FakeAccountSpec AccountA = LongRunDevice.Account("exec-a", AgentProvider.Claude, "exec-a@example.test", "org-exec-a");

    private static readonly FakeAccountSpec AccountB = LongRunDevice.Account("exec-b", AgentProvider.Claude, "exec-b@example.test", "org-exec-b");

    [EnvFact(LongRunGate.Gate, "遠端執行指令的端到端：myriagent-remote → 桌面 A → 同一棵樹的 MyriagentHub → 桌面 B 真的執行 → 輸出回 myriagent-remote")]
    public async Task 代理經myriagent_remote在另一台執行指令()
    {
        var keysBefore = UserKeyStore.FilesCreatedByTestHub();
        var hub = await MyriagentHubProcess.StartAsync(publicOriginIsBaseAddress: true);
        try
        {
            await ScenarioAsync(hub);
        }
        finally
        {
            await hub.DisposeAsync();
        }

        hub.ForcedKill.Should().BeFalse("MyriagentHub 要能正常停止（強制結束會留下孤兒金鑰檔）");
        UserKeyStore.FilesCreatedByTestHub().Except(keysBefore).Should().BeEmpty("正常停止的 MyriagentHub 不留下金鑰檔");
    }

    private async Task ScenarioAsync(MyriagentHubProcess hub)
    {
        using var owner = await OwnerClient.LoginAsync(hub);
        var confirmerB = new ScriptedConfirmer();
        var (dirA, pairedA) = await LongRunDevice.PairAsync(hub, owner, "exec-a");
        await using var a = await LongRunDevice.StartPairedAsync(dirA, pairedA, "exec-a", [AccountA], HubEngine.FastBackoff(0.2, 0.5, 1),
            remoteExecConfirmer: new ScriptedConfirmer(), systemMonitor: new StaticMonitor());
        var (dirB, pairedB) = await LongRunDevice.PairAsync(hub, owner, "exec-b");
        await using var b = await LongRunDevice.StartPairedAsync(dirB, pairedB, "exec-b", [AccountB], HubEngine.FastBackoff(0.2, 0.5, 1),
            remoteExecConfirmer: confirmerB, systemMonitor: new StaticMonitor());
        await a.WaitUntilAsync(v => v.State == SyncEngineState.Live && v.Features.Contains(DeviceFeatureRules.Exec1), Wait, "A 連上、協商出 exec1");
        await b.WaitUntilAsync(v => v.State == SyncEngineState.Live && v.Features.Contains(DeviceFeatureRules.Exec1), Wait, "B 連上、協商出 exec1");

        // 0. B 還沒開放：myriagent-remote 在送出之前就說明
        await WaitForCliAsync(a, r => r.ExitCode == 125 && r.Stderr.Contains("允許其他電腦的代理在這台執行指令"), "B 沒開放時 run 回 125",
            "run", "exec-b", "--shell", "cmd", "--", "echo nope");

        // B 允許遠端操作與遠端執行指令（預設都關）
        var generation = await b.Inspect(v => v.ConnectionGeneration);
        await b.Runtime.CommandAsync("syncSetPolicy", new JObject { ["remoteControlLevel"] = "Control", ["allowRemoteExec"] = true });
        await b.WaitUntilAsync(v => v.State == SyncEngineState.Live && v.ConnectionGeneration > generation && v.Features.Contains(DeviceFeatureRules.Exec1), Wait,
            "B 以新的政策重新連上");
        var listed = await WaitForCliAsync(a, r => r.ExitCode == 0 && ListedAllowed(r.Stdout, "exec-b"), "A 的 list 看到 B 可以執行", "list", "--json");
        output.WriteLine("myriagent-remote list：" + listed.Stdout);

        // 1. cmd：輸出與結束碼
        var cmd = await RunCliAsync(a, "run", "exec-b", "--shell", "cmd", "--", "echo hello-from-b& echo warn-from-b 1>&2& exit /b 3");
        output.WriteLine($"cmd：exit={cmd.ExitCode} stdout={cmd.Stdout} stderr={cmd.Stderr}");
        cmd.ExitCode.Should().Be(3, cmd.Stderr);
        cmd.Stdout.Should().Contain("hello-from-b");
        cmd.Stderr.Should().Contain("warn-from-b").And.Contain("已送到「exec-b」");

        // 2. PowerShell（預設殼層）：中文輸出
        var ps = await RunCliAsync(a, "run", "exec-b", "--", "Write-Output ('中文' + '輸出 ' + (1 + 2))");
        ps.ExitCode.Should().Be(0, ps.Stderr);
        ps.Stdout.Should().Contain("中文輸出 3");

        // 3. 高風險：B 的人拒絕 → 126，沒有執行
        confirmerB.Answer = RemoteExecConfirmResult.Denied;
        var marker = Path.Combine(dirB.Root, "ran.txt");
        var denied = await RunCliAsync(a, "run", "exec-b", "--shell", "cmd", "--", $"echo shutdown > \"{marker}\"");
        denied.ExitCode.Should().Be(126, denied.Stderr);
        denied.Stderr.Should().Contain("等待這台電腦的人").And.Contain("拒絕");
        File.Exists(marker).Should().BeFalse("拒絕了就不執行");
        confirmerB.Asked.Should().ContainSingle().Which.IssuerLabel.Should().Be("電腦「exec-a」");

        // 4. myriagent-remote 中途被砍（代理的工具逾時）：B 停止那個指令
        using (var running = StartCli(a, "run", "exec-b", "--shell", "cmd", "--", "ping -n 120 127.0.0.1"))
        {
            await WaitAsync(() => b.Runtime.RemoteExec!.Runner.RunningCount == 1, "B 開始執行 ping");
            running.Kill(entireProcessTree: true);
            await WaitAsync(() => b.Runtime.RemoteExec!.Runner.RunningCount == 0, "myriagent-remote 被砍之後 B 停止 ping");
        }

        // 4b. 指令執行到一半伺服器重新啟動（部署；2027-01-01：以前那台會把指令停掉，myriagent-remote 等不到結果）：輸出一段不少、結束碼照樣回來
        var runs = 15;
        var acrossRestart = RunCliAsync(a, "run", "exec-b", "--", $"1..{runs} | ForEach-Object {{ \"tick-$_.\"; Start-Sleep -Seconds 1 }}; exit 5");
        await WaitAsync(() => b.Runtime.RemoteExec!.Runner.RunningCount == 1, "B 開始執行");
        await Task.Delay(2000);
        await hub.RestartAsync();
        var ticked = await acrossRestart;
        output.WriteLine($"伺服器重新啟動：exit={ticked.ExitCode} stdout={ticked.Stdout} stderr={ticked.Stderr}");
        ticked.ExitCode.Should().Be(5, ticked.Stderr);
        for (var i = 1; i <= runs; i++)
            ticked.Stdout.Should().Contain($"tick-{i}.");
        ticked.Stderr.Should().NotContain("沒收到");
        await a.WaitUntilAsync(v => v.State == SyncEngineState.Live, Wait, "A 重新連上");
        await b.WaitUntilAsync(v => v.State == SyncEngineState.Live, Wait, "B 重新連上");

        // B 的遠端操作紀錄：發起者是「電腦「exec-a」」
        var audit = await ((ISyncEngineCommands)await b.EngineAsync()).LoadRemoteAuditAsync(null, 20, CancellationToken.None);
        foreach (var entry in audit)
            output.WriteLine($"B 的 remote_audit：{entry.Cmd} {entry.State} {entry.Code} step={entry.Step} issuer={entry.IssuerLabel}");
        audit.Count(e => e.Cmd == RemoteCommandCatalog.RemoteExec && e.State == RemoteResultStates.Done && e.IssuerLabel == "電腦「exec-a」")
            .Should().BeGreaterThanOrEqualTo(4);

        // 對話之間互送訊息（2026-11-15）：B 開一個對話，A 的 myriagent-remote conversations 列得出它（在 exec-b、對話 ID），send 送進去，B 的代理收到並註明來源
        var b1 = (await b.Runtime.ChatAsync(new ChatSpec("通知對象", AccountB.Alias, "開始", [], null, Wait))).ConversationId;
        var wire = b1.ToLowerInvariant();
        var convs = await WaitForCliAsync(a, r => r.ExitCode == 0 && r.Stdout.Contains(wire), "A 的 conversations 列出 B 的對話",
            "conversations", "exec-b", "--json");
        JArray.Parse(convs.Stdout).OfType<JObject>().Should().Contain(c => c.Value<string>("id") == wire && c.Value<string>("device") == "exec-b");
        var sent = await RunCliAsync(a, "send", "exec-b", wire, "--", "報表做好了，請接著部署");
        output.WriteLine($"send：exit={sent.ExitCode} stdout={sent.Stdout} stderr={sent.Stderr}");
        sent.ExitCode.Should().Be(0, sent.Stderr);
        sent.Stdout.Should().Contain("已送到「exec-b」");
        await WaitAsync(() => b.Runtime.OnUi(() => b.Runtime.Hub.GetItems(b1).Any(i => i.Text.Contains("【其他對話送來的訊息】") && i.Text.Contains("電腦「exec-a」")
            && i.Text.EndsWith("報表做好了，請接著部署", StringComparison.Ordinal))).GetAwaiter().GetResult(), "B 的對話收到 A 送的訊息");
        var wrongDevice = await RunCliAsync(a, "send", "這台", wire, "--", "x");
        wrongDevice.ExitCode.Should().Be(125);
        wrongDevice.Stderr.Should().Contain("在「exec-b」");

        // 在電腦之間傳檔案（2026-11-15）：A 把一個檔與一個資料夾 push 到 B 的資料夾（等 B 存好才結束），再把 B 的檔與資料夾 pull 回 A
        var srcA = Path.Combine(dirA.Root, "push-src");
        Directory.CreateDirectory(Path.Combine(srcA, "相簿", "2024"));
        File.WriteAllText(Path.Combine(srcA, "報表.txt"), "報表內容");
        File.WriteAllText(Path.Combine(srcA, "相簿", "a.txt"), "a");
        File.WriteAllText(Path.Combine(srcA, "相簿", "2024", "b.txt"), "bb");
        var inboxB = Path.Combine(dirB.Root, "inbox");
        Directory.CreateDirectory(inboxB);
        var pushed = await RunCliAsync(a, "push", "exec-b", Path.Combine(srcA, "報表.txt"), Path.Combine(srcA, "相簿"), "--to", inboxB);
        output.WriteLine($"push：exit={pushed.ExitCode} stdout={pushed.Stdout} stderr={pushed.Stderr}");
        pushed.ExitCode.Should().Be(0, pushed.Stdout + pushed.Stderr);
        File.ReadAllText(Path.Combine(inboxB, "報表.txt")).Should().Be("報表內容");
        File.ReadAllText(Path.Combine(inboxB, "相簿", "2024", "b.txt")).Should().Be("bb");
        var inboxA = Path.Combine(dirA.Root, "pulled");
        var pulled = await RunCliAsync(a, "pull", "exec-b", Path.Combine(inboxB, "報表.txt"), Path.Combine(inboxB, "相簿"), "--to", inboxA);
        output.WriteLine($"pull：exit={pulled.ExitCode} stdout={pulled.Stdout} stderr={pulled.Stderr}");
        pulled.ExitCode.Should().Be(0, pulled.Stdout + pulled.Stderr);
        File.ReadAllText(Path.Combine(inboxA, "報表.txt")).Should().Be("報表內容");
        File.ReadAllText(Path.Combine(inboxA, "相簿", "a.txt")).Should().Be("a");
        File.ReadAllText(Path.Combine(inboxA, "相簿", "2024", "b.txt")).Should().Be("bb");

        // 很多小檔（2027-01-02 起分組同時傳）：全部存好、內容對，時間不再是每個檔等一次狀態回報
        var many = Path.Combine(srcA, "很多");
        for (var i = 0; i < 120; i++)
        {
            var sub = Path.Combine(many, $"第{i / 50}批");
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, $"{i:000}.txt"), $"內容 {i} " + new string('x', 20_000));
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var pushedMany = await RunCliAsync(a, "push", "exec-b", many, "--to", inboxB);
        output.WriteLine($"push 120 個檔：{watch.Elapsed.TotalSeconds:0.0} 秒，exit={pushedMany.ExitCode} stderr={pushedMany.Stderr}");
        pushedMany.ExitCode.Should().Be(0, pushedMany.Stdout + pushedMany.Stderr);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60), "以前一個檔要等一次狀態回報（約 2 秒）");
        for (var i = 0; i < 120; i++)
            File.ReadAllText(Path.Combine(inboxB, "很多", $"第{i / 50}批", $"{i:000}.txt")).Should().StartWith($"內容 {i} x");
        watch.Restart();
        var pulledMany = await RunCliAsync(a, "pull", "exec-b", Path.Combine(inboxB, "很多"), "--to", inboxA);
        output.WriteLine($"pull 120 個檔：{watch.Elapsed.TotalSeconds:0.0} 秒，exit={pulledMany.ExitCode}");
        pulledMany.ExitCode.Should().Be(0, pulledMany.Stdout + pulledMany.Stderr);
        for (var i = 0; i < 120; i++)
            File.ReadAllText(Path.Combine(inboxA, "很多", $"第{i / 50}批", $"{i:000}.txt")).Should().StartWith($"內容 {i} x");

        var missing = await RunCliAsync(a, "pull", "exec-b", Path.Combine(inboxB, "沒有這個.txt"), "--to", inboxA);
        missing.ExitCode.Should().Be(1, missing.Stdout);
        missing.Stdout.Should().Contain("失敗");

        // 5. B 關掉開關：之後被拒（A 看到新的政策之前由 B 的閘門拒絕，之後在送出前就擋）
        generation = await b.Inspect(v => v.ConnectionGeneration);
        await b.Runtime.CommandAsync("syncSetPolicy", new JObject { ["allowRemoteExec"] = false });
        await b.WaitUntilAsync(v => v.State == SyncEngineState.Live && v.ConnectionGeneration > generation, Wait, "B 以新的政策重新連上");
        // B 重新連線的那一下，A 可能先看到 B 離線（也是 125）：等到說明是「沒開放」
        var refused = await WaitForCliAsync(a, r => r.ExitCode == 125 && r.Stderr.Contains("允許其他電腦的代理在這台執行指令"), "B 關掉之後 run 回 125",
            "run", "exec-b", "--shell", "cmd", "--", "echo nope");
        refused.Stdout.Should().NotContain("nope");
    }

    /// <summary>固定的電腦狀態（B 才會送電腦狀態，push 等的「存好了」在裡面的 xfers）：每次取都是新的一份</summary>
    private sealed class StaticMonitor : Myriagent.SystemStatus.ISystemMonitor
    {
        private long seq;

        public bool Active { get; set; }

        public event Action<Myriagent.SystemStatus.SystemSample>? Sampled { add { } remove { } }

        public Myriagent.SystemStatus.SystemSample? Latest => null;

        public Myriagent.SystemStatus.SystemSample Current(TimeSpan maxAge)
            => new(Interlocked.Increment(ref seq), Stopwatch.GetTimestamp(), new DeviceStats(10, 4L << 30, 16L << 30, [new DiskStats("C:", 100L << 30, 500L << 30)], 0, 0));
    }

    private static bool ListedAllowed(string json, string name)
    {
        try
        {
            return JArray.Parse(json).OfType<JObject>().Any(d => d.Value<string>("name") == name && d.Value<bool>("online") && d.Value<bool>("exec") && d.Value<bool>("allowExec"));
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return false;
        }
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);

    private static Process StartCli(LongRunDevice device, params string[] args)
    {
        var service = device.Runtime.RemoteExec ?? throw new InvalidOperationException("沒有接上遠端執行指令");
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "myriagent-remote.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment[RemoteExecPipeRules.PipeVariable] = service.PipeName;
        psi.Environment[RemoteExecPipeRules.TokenVariable] = service.TokenFor(Conversation);
        psi.Environment["MYRIAGENT_AGENT_CONVERSATION"] = Conversation;
        return Process.Start(psi) ?? throw new InvalidOperationException("myriagent-remote 沒有啟動");
    }

    private static async Task<CliResult> RunCliAsync(LongRunDevice device, params string[] args)
    {
        using var process = StartCli(device, args);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(Wait);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("myriagent-remote " + string.Join(' ', args) + " 沒有結束");
        }

        return new CliResult(process.ExitCode, await stdout, await stderr);
    }

    private static async Task<CliResult> WaitForCliAsync(LongRunDevice device, Func<CliResult, bool> condition, string because, params string[] args)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var result = await RunCliAsync(device, args);
            if (condition(result))
                return result;
            if (watch.Elapsed > Wait)
                throw new TimeoutException($"等不到「{because}」：最後一次 exit={result.ExitCode} stdout={result.Stdout} stderr={result.Stderr}");
            await Task.Delay(500);
        }
    }

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > Wait)
                throw new TimeoutException($"等不到「{because}」");
            await Task.Delay(100);
        }
    }

    private sealed class ScriptedConfirmer : IRemoteExecConfirmer
    {
        private readonly ConcurrentQueue<RemoteExecConfirmation> asked = new();

        public RemoteExecConfirmResult Answer { get; set; } = RemoteExecConfirmResult.Denied;

        public IReadOnlyList<RemoteExecConfirmation> Asked => asked.ToList();

        public Task<RemoteExecConfirmResult> ConfirmAsync(RemoteExecConfirmation confirmation, TimeSpan timeout, CancellationToken cancellationToken)
        {
            asked.Enqueue(confirmation);
            return Task.FromResult(Answer);
        }
    }
}
