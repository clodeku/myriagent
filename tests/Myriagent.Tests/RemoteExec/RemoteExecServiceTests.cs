using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Myriagent.Hub;
using Myriagent.Remote;
using Myriagent.RemoteExec;
using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.RemoteExec;

/// <summary>
/// 發起的一方的本機管道（真的具名管道、假的同步）：權杖、list、run 送出 remoteExec 並把結果與段落一行一行寫回、缺漏與重複、
/// myriagent-remote 送 cancel 或中途斷線時要求那台停止、被拒的結果
/// </summary>
public sealed class RemoteExecServiceTests : IDisposable
{
    private const string Conversation = "c0fb12cac6b5403eb81eafe1f32cb2f8";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly FakeTransport transport = new();

    private readonly RemoteExecService service;

    public RemoteExecServiceTests()
    {
        service = new RemoteExecService(transport, new NeverConfirmer(), Path.Combine(Path.GetTempPath(), "myriagent-rexec-svc"),
            "myriagent-agent-remote-test-" + Guid.NewGuid().ToString("N")[..12], _ => Task.FromResult<string?>("整理磁碟"), isElevated: () => false);
        service.StartPipe();
    }

    public void Dispose() => service.Dispose();

    [Fact]
    public async Task 權杖對不上就拒絕()
    {
        await using var client = await ConnectAsync();
        await client.SendAsync(new JObject { ["v"] = 1, ["op"] = "list", ["conversation"] = Conversation, ["token"] = new string('0', 64) });
        var line = await client.ReadAsync();
        line.Value<string>("t").Should().Be("error");
        line.Value<string>("code").Should().Be(RemoteExecPipeRules.ErrorToken);
    }

    /// <summary>
    /// app 換版時留下來的 CLI 程序（代理主機 H1）手上的權杖是上一版發的：新版只在上一版交棒了金鑰時才認，發新的權杖一律用自己的
    /// </summary>
    [Fact]
    public async Task 上一版交棒的金鑰_它發的權杖照樣認_沒交棒的不認_金鑰檔讀一次就刪()
    {
        using var root = new TestSupport.TempDirectory("rexec-handoff");
        RemoteExecSecretStore.Take(root.Root).Should().BeEmpty("沒有交棒過");
        var oldToken = service.TokenFor(Conversation);
        RemoteExecSecretStore.Save(root.Root, service.ExportSecrets());
        Convert.ToHexString(File.ReadAllBytes(RemoteExecSecretStore.PathFor(root.Root))).Should().NotContain(Convert.ToHexString(service.ExportSecrets()[0]), "存的是 DPAPI 保護過的");

        var inherited = RemoteExecSecretStore.Take(root.Root);
        inherited.Should().ContainSingle().Which.Should().Equal(service.ExportSecrets()[0]);
        File.Exists(RemoteExecSecretStore.PathFor(root.Root)).Should().BeFalse("只給緊接著的這一次啟動");
        RemoteExecSecretStore.Take(root.Root).Should().BeEmpty();

        using var next = new RemoteExecService(transport, new NeverConfirmer(), Path.Combine(Path.GetTempPath(), "myriagent-rexec-svc"),
            "myriagent-agent-remote-test-" + Guid.NewGuid().ToString("N")[..12], _ => Task.FromResult<string?>("整理磁碟"), isElevated: () => false, inheritedSecrets: inherited);
        next.StartPipe();
        next.TokenFor(Conversation).Should().NotBe(oldToken, "新的權杖用這次執行的亂數");
        next.ExportSecrets().Should().HaveCount(2, "再換版時連上一版的一起帶著");
        transport.Directory = Paired();

        async Task<string?> AskAsync(RemoteExecService target, string token)
        {
            var pipe = new NamedPipeClientStream(".", target.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync((int)Wait.TotalMilliseconds);
            await using var client = new PipeClient(pipe);
            await client.SendAsync(new JObject { ["v"] = 1, ["op"] = "list", ["conversation"] = Conversation, ["token"] = token });
            return (await client.ReadAsync()).Value<string>("t");
        }

        (await AskAsync(next, oldToken)).Should().Be("devices", "上一版發給留下來的程序的權杖");
        (await AskAsync(next, next.TokenFor(Conversation))).Should().Be("devices");
        (await AskAsync(service, next.TokenFor(Conversation))).Should().Be("error", "沒有交棒的金鑰發的不認");

        // 壞掉的檔：當成沒有
        File.WriteAllBytes(RemoteExecSecretStore.PathFor(root.Root), [1, 2, 3]);
        RemoteExecSecretStore.Take(root.Root).Should().BeEmpty();
        File.Exists(RemoteExecSecretStore.PathFor(root.Root)).Should().BeFalse();
    }

    [Fact]
    public void 放進PATH的工具資料夾_受管安裝用current_換版後留下來的程序才找得到()
    {
        var versions = Path.Combine("C:" + Path.DirectorySeparatorChar, "Programs", "App", "versions");
        var current = Path.Combine("C:" + Path.DirectorySeparatorChar, "Programs", "App", "current");
        var running = Path.Combine(versions, "0.2.1-abc1234") + Path.DirectorySeparatorChar;
        bool InCurrent(string path) => path == Path.Combine(current, RemoteExecHubRules.ToolFileName);

        RemoteExecHubRules.StableToolDirectory(running, versions, current, InCurrent).Should().Be(current);
        RemoteExecHubRules.StableToolDirectory(running, versions, current, _ => false).Should().Be(Path.Combine(versions, "0.2.1-abc1234"), "current 裡沒有工具：用自己的資料夾");
        RemoteExecHubRules.StableToolDirectory(current + Path.DirectorySeparatorChar, versions, current, InCurrent).Should().Be(current, "從 current 啟動的本來就是");
        var dev = Path.Combine("C:" + Path.DirectorySeparatorChar, "repo", "bin", "Release") + Path.DirectorySeparatorChar;
        RemoteExecHubRules.StableToolDirectory(dev, versions, current, InCurrent).Should().Be(Path.TrimEndingDirectorySeparator(dev), "不是受管安裝");
    }

    [Fact]
    public async Task 列出電腦_未配對時說明()
    {
        transport.Directory = new RemoteExecDirectory(false, false, null, []);
        await using (var unpaired = await ConnectAsync())
        {
            await unpaired.SendAsync(Request("list"));
            (await unpaired.ReadAsync()).Value<string>("code").Should().Be(RemoteExecPipeRules.ErrorNotPaired);
        }

        transport.Directory = Paired();
        await using var client = await ConnectAsync();
        await client.SendAsync(Request("list"));
        var devices = await client.ReadAsync();
        devices.Value<string>("t").Should().Be("devices");
        devices.Value<string>("self").Should().Be("d_01J9QZ3K8M5R7T2V4W6X8Y0AAA");
        ((JArray)devices["devices"]!).Select(d => d.Value<string>("name")).Should().Equal("A", "B", "C");
        (await client.ReadOrEndAsync()).Should().BeNull("list 回完就關");
    }

    [Fact]
    public async Task 執行_送出remoteExec_結果與段落依序寫回_缺的送gap_重複的丟掉()
    {
        transport.Directory = Paired();
        await using var client = await ConnectAsync();
        var request = Request("run");
        request["device"] = "b";
        request["command"] = "Get-Date";
        request["cwd"] = @"C:\work";
        request["timeoutSec"] = 30;
        await client.SendAsync(request);

        var accepted = await client.ReadAsync();
        accepted.Value<string>("t").Should().Be("accepted");
        accepted.Value<string>("device").Should().Be("B");
        var (commandId, cmd) = await transport.NextSubmitAsync();
        cmd.Value<string>("cmd").Should().Be(RemoteCommandCatalog.RemoteExec);
        cmd.Value<string>("deviceId").Should().Be("d_01J9QZ3K8M5R7T2V4W6X8Y0BBB");
        cmd.Value<string>("label").Should().Be("整理磁碟");
        RemoteCommandShapeRules.Check(cmd).Should().BeNull();

        service.TryDeliverPeerReply(new PeerReply(commandId, new JObject { ["type"] = "commandResult", ["state"] = "done" })).Should().BeTrue();
        service.TryDeliverPeerReply(new PeerReply("01J9QZ3K8M5R7T2V4W6X8Y0ZZZ", new JObject { ["type"] = "commandResult" })).Should().BeFalse("不是這裡送的交給中樞");
        service.DeliverExecReply(new ExecChunk(commandId, 0, RemoteExecRules.KindStatus, "開始", null, RemoteExecRules.StatusStarted));
        service.DeliverExecReply(new ExecChunk(commandId, 1, RemoteExecRules.KindOut, "第一段"));
        service.DeliverExecReply(new ExecChunk(commandId, 1, RemoteExecRules.KindOut, "重複的"));
        service.DeliverExecReply(new ExecChunk(commandId, 3, RemoteExecRules.KindErr, "跳過了一段"));
        service.DeliverExecReply(new ExecChunk(commandId, 4, RemoteExecRules.KindExit, null, 5));

        var lines = new List<JObject>();
        while (await client.ReadOrEndAsync() is { } line)
            lines.Add(line);
        lines.Select(l => l.Value<string>("t")).Should().Equal("status", "out", "gap", "err", "exit");
        lines[1].Value<string>("text").Should().Be("第一段");
        lines[4].Value<int>("exitCode").Should().Be(5);
        transport.Cancels.Should().BeEmpty();
    }

    [Fact]
    public async Task 被拒的結果寫成錯誤()
    {
        transport.Directory = Paired();
        await using var client = await ConnectAsync();
        var request = Request("run");
        request["device"] = "B";
        request["command"] = "dir";
        await client.SendAsync(request);
        await client.ReadAsync();
        var (commandId, _) = await transport.NextSubmitAsync();
        service.TryDeliverPeerReply(new PeerReply(commandId, new JObject
        {
            ["type"] = "commandResult", ["state"] = "rejected", ["code"] = "policy", ["message"] = RemoteExecHubRules.NotAllowedMessage,
        }));
        var error = await client.ReadAsync();
        error.Value<string>("t").Should().Be("error");
        error.Value<string>("code").Should().Be(RemoteExecPipeRules.ErrorRejected);
        error.Value<string>("message").Should().Be(RemoteExecHubRules.NotAllowedMessage);
    }

    [Fact]
    public async Task 送出之前就知道不行的不送()
    {
        transport.Directory = Paired();
        foreach (var (device, code) in new[] { ("A", RemoteExecPipeRules.ErrorInvalid), ("C", RemoteExecPipeRules.ErrorOffline), ("zzz", RemoteExecPipeRules.ErrorUnknownDevice) })
        {
            await using var client = await ConnectAsync();
            var request = Request("run");
            request["device"] = device;
            request["command"] = "dir";
            await client.SendAsync(request);
            (await client.ReadAsync()).Value<string>("code").Should().Be(code, device);
        }

        transport.Directory = Paired() with { Live = false };
        await using (var offline = await ConnectAsync())
        {
            var request = Request("run");
            request["device"] = "B";
            request["command"] = "dir";
            await offline.SendAsync(request);
            (await offline.ReadAsync()).Value<string>("message").Should().Contain("沒有連上");
        }

        transport.Submits.Should().BeEmpty();
    }

    [Fact]
    public async Task 送cancel或中途斷線時要求那台停止()
    {
        transport.Directory = Paired();
        var client = await ConnectAsync();
        var request = Request("run");
        request["device"] = "B";
        request["command"] = "ping -n 100 127.0.0.1";
        await client.SendAsync(request);
        await client.ReadAsync();
        var (first, _) = await transport.NextSubmitAsync();
        await client.SendAsync(new JObject { ["op"] = "cancel" });
        await WaitForAsync(() => transport.Cancels.Contains(first));
        service.DeliverExecReply(new ExecChunk(first, 0, RemoteExecRules.KindExit, "已停止", 1, RemoteExecRules.ExitCancelled));
        (await client.ReadAsync()).Value<string>("code").Should().Be(RemoteExecRules.ExitCancelled);
        await client.DisposeAsync();

        var second = await ConnectAsync();
        await second.SendAsync(request);
        await second.ReadAsync();
        var (commandId, _) = await transport.NextSubmitAsync();
        await second.DisposeAsync();
        await WaitForAsync(() => transport.Cancels.Contains(commandId));
    }

    /// <summary>
    /// app 換版而且留著對話的 CLI 程序（代理主機）：裡面正在等的 myriagent-remote 不算中途結束，接到新版接著收，輸出一段不少
    /// （2027-01-01：以前舊版結束時一律請那台停止，「留著照跑」的背景工作就這樣沒了）
    /// </summary>
    [Fact]
    public async Task 換版交棒_真的myriagent_remote接到新版接著收_那台的指令不停()
    {
        transport.Directory = Paired();
        var conversation = service.TokenFor(Conversation);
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
        foreach (var arg in new[] { "run", "B", "--timeout", "600", "--", "long-job" })
            psi.ArgumentList.Add(arg);
        psi.Environment[RemoteExecPipeRules.PipeVariable] = service.PipeName;
        psi.Environment[RemoteExecPipeRules.TokenVariable] = conversation;
        psi.Environment["MYRIAGENT_AGENT_CONVERSATION"] = Conversation;
        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            var (commandId, _) = await transport.NextSubmitAsync();
            service.DeliverExecReply(new ExecChunk(commandId, 0, RemoteExecRules.KindOut, "一 "));
            service.DeliverExecReply(new ExecChunk(commandId, 1, RemoteExecRules.KindOut, "二 "));
            service.BeginHandoff();
            service.Dispose();

            var nextTransport = new FakeTransport { Directory = Paired() with { Live = false } };
            using var next = new RemoteExecService(nextTransport, new NeverConfirmer(), Path.Combine(Path.GetTempPath(), "myriagent-rexec-svc"),
                service.PipeName, _ => Task.FromResult<string?>("整理磁碟"), isElevated: () => false, inheritedSecrets: service.ExportSecrets());
            next.StartPipe();
            // 有的段落在 myriagent-remote 接上之前就到了，而且重送過一段
            next.DeliverExecReply(new ExecChunk(commandId, 1, RemoteExecRules.KindOut, "二 "));
            next.DeliverExecReply(new ExecChunk(commandId, 2, RemoteExecRules.KindOut, "三 "));
            await WaitForAsync(() => next.SessionCount == 1);
            next.DeliverExecReply(new ExecChunk(commandId, 3, RemoteExecRules.KindOut, "四"));
            next.DeliverExecReply(new ExecChunk(commandId, 4, RemoteExecRules.KindExit, null, 6));

            using var timeout = new CancellationTokenSource(Wait);
            await process.WaitForExitAsync(timeout.Token);
            (await process.StandardOutput.ReadToEndAsync()).Should().Be("一 二 三 四");
            process.ExitCode.Should().Be(6, await stderr);
            (await stderr).Should().Contain("已接回").And.NotContain("沒收到");
            transport.Cancels.Should().BeEmpty("那台的指令照跑");
            nextTransport.Cancels.Should().BeEmpty();
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Fact]
    public async Task 一般的結束_告訴myriagent_remote結果不明_不叫它等新版()
    {
        transport.Directory = Paired();
        await using var client = await ConnectAsync();
        var request = Request("run");
        request["device"] = "B";
        request["command"] = "long-job";
        await client.SendAsync(request);
        var accepted = await client.ReadAsync();
        var (commandId, _) = await transport.NextSubmitAsync();
        accepted.Value<string>("commandId").Should().Be(commandId);
        service.Dispose();
        (await client.ReadAsync()).Value<string>("code").Should().Be(RemoteExecPipeRules.ErrorUnknown);
    }

    [Fact]
    public async Task 接著收_同一個指令只給一個_沒有人接的到時請那台停止()
    {
        var clock = new TestSupport.ManualTimeProvider();
        var nextTransport = new FakeTransport();
        using var next = new RemoteExecService(nextTransport, new NeverConfirmer(), Path.Combine(Path.GetTempPath(), "myriagent-rexec-svc"),
            "myriagent-agent-remote-test-" + Guid.NewGuid().ToString("N")[..12], _ => Task.FromResult<string?>("整理磁碟"), clock, () => false, service.ExportSecrets());
        next.StartPipe();
        const string claimed = "01J9QZ3K8M5R7T2V4W6X8Y0AC1";
        const string orphan = "01J9QZ3K8M5R7T2V4W6X8Y0AC2";
        const string finished = "01J9QZ3K8M5R7T2V4W6X8Y0AC3";
        next.DeliverExecReply(new ExecChunk(claimed, 4, RemoteExecRules.KindOut, "先到的"));
        next.DeliverExecReply(new ExecChunk(orphan, 0, RemoteExecRules.KindOut, "沒有人收"));
        next.DeliverExecReply(new ExecChunk(finished, 0, RemoteExecRules.KindExit, null, 0));

        async Task<PipeClient> AttachAsync()
        {
            var pipe = new NamedPipeClientStream(".", next.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync((int)Wait.TotalMilliseconds);
            var client = new PipeClient(pipe);
            await client.SendAsync(JObject.Parse(MyriagentRemote.CliArgs.AttachRequest(claimed, 4, 60, Conversation, service.TokenFor(Conversation))));
            return client;
        }

        await using var first = await AttachAsync();
        (await first.ReadAsync()).Value<string>("t").Should().Be("attached");
        (await first.ReadAsync()).Value<string>("text").Should().Be("先到的");
        await using var second = await AttachAsync();
        (await second.ReadAsync()).Value<string>("t").Should().Be("error", "已經有別的在收");

        clock.Advance(RemoteExecService.InheritWindow);
        await WaitForAsync(() => !nextTransport.Cancels.IsEmpty);
        nextTransport.Cancels.Should().Equal(orphan);
    }

    /// <summary>上一版交來的清單：沒有輸出的也知道要停；不在清單裡的、別的對話的馬上說明，不讓 myriagent-remote 空等到時限</summary>
    [Fact]
    public async Task 接著收_照上一版交來的清單_安靜的也會停_不認得的馬上回錯誤()
    {
        const string claimed = "01J9QZ3K8M5R7T2V4W6X8Y0AC1";
        const string quiet = "01J9QZ3K8M5R7T2V4W6X8Y0AC2";
        const string finished = "01J9QZ3K8M5R7T2V4W6X8Y0AC3";
        const string foreign = "01J9QZ3K8M5R7T2V4W6X8Y0AC4";
        var clock = new TestSupport.ManualTimeProvider();
        var nextTransport = new FakeTransport();
        using var next = new RemoteExecService(nextTransport, new NeverConfirmer(), Path.Combine(Path.GetTempPath(), "myriagent-rexec-svc"),
            "myriagent-agent-remote-test-" + Guid.NewGuid().ToString("N")[..12], _ => Task.FromResult<string?>("整理磁碟"), clock, () => false, service.ExportSecrets(),
            [new(claimed, Conversation), new(quiet, Conversation), new(finished, Conversation), new(foreign, "別的對話")]);
        next.StartPipe();
        next.DeliverExecReply(new ExecChunk(finished, 0, RemoteExecRules.KindExit, null, 0));
        // 換版途中那台的人按了拒絕：接上之前就到了
        next.TryDeliverPeerReply(new PeerReply(claimed, new JObject { ["type"] = "commandResult", ["state"] = "rejected", ["code"] = "policy", ["message"] = "那台的人拒絕了" }))
            .Should().BeFalse("還沒有人在收");
        next.ExportRuns().Select(r => r.CommandId).Should().BeEquivalentTo(new[] { claimed, quiet, finished, foreign }, "又換一版時照樣交下去");

        async Task<PipeClient> AttachAsync(string commandId)
        {
            var pipe = new NamedPipeClientStream(".", next.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync((int)Wait.TotalMilliseconds);
            var client = new PipeClient(pipe);
            await client.SendAsync(JObject.Parse(MyriagentRemote.CliArgs.AttachRequest(commandId, 0, 60, Conversation, service.TokenFor(Conversation))));
            return client;
        }

        foreach (var unknown in new[] { foreign, "01J9QZ3K8M5R7T2V4W6X8Y0AC9" })
        {
            await using var refused = await AttachAsync(unknown);
            (await refused.ReadAsync()).Value<string>("t").Should().Be("error");
        }

        await using (var client = await AttachAsync(claimed))
        {
            (await client.ReadAsync()).Value<string>("t").Should().Be("attached");
            var rejected = await client.ReadAsync();
            rejected.Value<string>("code").Should().Be(RemoteExecPipeRules.ErrorRejected);
            rejected.Value<string>("message").Should().Be("那台的人拒絕了");
        }

        clock.Advance(RemoteExecService.InheritWindow);
        await WaitForAsync(() => nextTransport.Cancels.Count == 2);
        nextTransport.Cancels.Should().BeEquivalentTo([quiet, foreign]);
    }

    [Fact]
    public async Task 沒有人在收的輸出_要求那台停止一次_結束碼不必()
    {
        const string orphan = "01J9QZ3K8M5R7T2V4W6X8Y0AC2";
        service.DeliverExecReply(new ExecChunk("01J9QZ3K8M5R7T2V4W6X8Y0AC3", 5, RemoteExecRules.KindExit, null, 0));
        transport.Cancels.Should().BeEmpty();
        service.DeliverExecReply(new ExecChunk(orphan, 0, RemoteExecRules.KindOut, "a"));
        service.DeliverExecReply(new ExecChunk(orphan, 1, RemoteExecRules.KindOut, "b"));
        transport.Cancels.Should().Equal(orphan);

        // 一般的結束：正在等的在同步停下之前就要求停止；換版而且留著程序時不停
        transport.Directory = Paired();
        await using var client = await ConnectAsync();
        var request = Request("run");
        request["device"] = "B";
        request["command"] = "long-job";
        await client.SendAsync(request);
        await client.ReadAsync();
        var (commandId, _) = await transport.NextSubmitAsync();
        service.ExportRuns().Should().Equal(new RemoteExecRun(commandId, Conversation));
        service.CancelRuns();
        transport.Cancels.Should().BeEquivalentTo([orphan, commandId]);
        service.BeginHandoff();
        service.CancelRuns();
        transport.Cancels.Should().HaveCount(2);
    }

    [Fact]
    public void 交給新版的清單_讀走就刪_沒有或讀不懂是不知道()
    {
        using var root = new TestSupport.TempDirectory("remote-runs");
        RemoteExecRunStore.Take(root.Root).Should().BeNull();
        RemoteExecRunStore.Save(root.Root, [new("01J9QZ3K8M5R7T2V4W6X8Y0AC1", Conversation), new("bad", Conversation)]);
        RemoteExecRunStore.Take(root.Root).Should().Equal(new RemoteExecRun("01J9QZ3K8M5R7T2V4W6X8Y0AC1", Conversation));
        RemoteExecRunStore.Take(root.Root).Should().BeNull("只給緊接著的那一次啟動");
        RemoteExecRunStore.Save(root.Root, []);
        RemoteExecRunStore.Take(root.Root).Should().BeEmpty();
        File.WriteAllText(RemoteExecRunStore.PathFor(root.Root), "{壞掉");
        RemoteExecRunStore.Take(root.Root).Should().BeNull();
    }

    private static RemoteExecDirectory Paired() => new(true, true, "d_01J9QZ3K8M5R7T2V4W6X8Y0AAA",
    [
        new RemoteExecDevice("d_01J9QZ3K8M5R7T2V4W6X8Y0AAA", "A", null, Self: true, Online: true, false, true, "Off", false),
        new RemoteExecDevice("d_01J9QZ3K8M5R7T2V4W6X8Y0BBB", "B", null, Self: false, Online: true, false, true, "Control", true),
        new RemoteExecDevice("d_01J9QZ3K8M5R7T2V4W6X8Y0CCC", "C", null, Self: false, Online: false, false, true, "Control", true),
    ]);

    private JObject Request(string op) => new()
    {
        ["v"] = 1,
        ["op"] = op,
        ["conversation"] = Conversation,
        ["token"] = service.TokenFor(Conversation),
    };

    private async Task<PipeClient> ConnectAsync()
    {
        var pipe = new NamedPipeClientStream(".", service.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync((int)Wait.TotalMilliseconds);
        return new PipeClient(pipe);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > Wait)
                throw new TimeoutException("等不到條件成立");
            await Task.Delay(20);
        }
    }

    private sealed class PipeClient(NamedPipeClientStream pipe) : IAsyncDisposable
    {
        private readonly StreamReader reader = new(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);

        public async Task SendAsync(JObject message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToString(Newtonsoft.Json.Formatting.None) + "\n");
            await pipe.WriteAsync(bytes);
            await pipe.FlushAsync();
        }

        /// <summary>下一行（連線結束了就失敗）</summary>
        public async Task<JObject> ReadAsync() => await ReadOrEndAsync() ?? throw new InvalidOperationException("連線已經結束");

        /// <summary>下一行；連線結束了回 null</summary>
        public async Task<JObject?> ReadOrEndAsync()
        {
            using var timeout = new CancellationTokenSource(Wait);
            var line = await reader.ReadLineAsync(timeout.Token);
            return line is null ? null : JObject.Parse(line);
        }

        public async ValueTask DisposeAsync()
        {
            reader.Dispose();
            await pipe.DisposeAsync();
        }
    }

    private sealed class FakeTransport : IRemoteExecTransport
    {
        private readonly ConcurrentQueue<(string, JObject)> submits = new();

        public RemoteExecDirectory Directory { get; set; } = new(true, true, null, []);

        public IReadOnlyList<(string CommandId, JObject Cmd)> Submits => submits.ToList();

        public ConcurrentBag<string> Cancels { get; } = [];

        public Task<RemoteExecDirectory> GetDirectoryAsync() => Task.FromResult(Directory);

        public void SubmitPeerCommand(string commandId, JObject cmd) => submits.Enqueue((commandId, cmd));

        public void CancelExec(string commandId) => Cancels.Add(commandId);

        public void SendExecOutput(ExecChunk chunk)
        {
        }

        public async Task<(string CommandId, JObject Cmd)> NextSubmitAsync()
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                if (submits.TryDequeue(out var next))
                    return next;
                if (watch.Elapsed > Wait)
                    throw new TimeoutException("沒有送出 remoteExec");
                await Task.Delay(20);
            }
        }
    }

    private sealed class NeverConfirmer : IRemoteExecConfirmer
    {
        public Task<RemoteExecConfirmResult> ConfirmAsync(RemoteExecConfirmation confirmation, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(RemoteExecConfirmResult.Denied);
    }
}
