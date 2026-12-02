using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Myriagent.Remote;
using Myriagent.RemoteDesk;
using Myriagent.Update;
using MyriagentDesk;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.RemoteDesk;

/// <summary>
/// 鎖定畫面支援的「伺服器模式」（伺服器那台的遠端桌面，2026-12-03；docs/plans/2026-12-03-hub-remote-desk.md）：
/// 服務 SID 的算法、hub.json、誰算伺服器用戶端（工作階段 0＋那個服務 SID）、服務替它開主控台工作階段的幫手、幫手的列螢幕／輸入／放開／游標與標籤、
/// 一般的用戶端用不了伺服器的要求、管道的存取控制清單放行伺服器。管道是真的（暫時的名稱），用戶端身分、擷取、注入都是假的
/// </summary>
public sealed class DeskHubModeTests
{
    /// <summary><c>sc.exe showsid MyriagentHub</c> 的結果（服務 SID 只由服務名稱算出，每台電腦都一樣）</summary>
    private const string HubServiceSid = "S-1-5-80-1292775347-4041047319-1651635457-46276452-2052702453";

    private const string Me = "S-1-5-21-1-2-3-1001";

    private static readonly ReleaseIdentity Version = new(new ReleaseVersion(0, 2, 990), "abc1234");

    private static readonly DeskServiceHubClient Hub = DeskServiceRules.HubClientOf("MyriagentHub")!;

    private static readonly DeskServiceClientInfo HubClient = new(0, Hub.Sid, null);

    // ---- 規則 ----

    [Fact]
    public void 服務SID_和Windows算的一樣()
    {
        DeskServiceRules.ServiceSidOf("MyriagentHub").Should().Be(HubServiceSid);
        DeskServiceRules.ServiceSidOf("myriagenthub").Should().Be(HubServiceSid, "Windows 先轉大寫");
        Hub.Should().Be(new DeskServiceHubClient("MyriagentHub", HubServiceSid));
    }

    [Theory]
    [InlineData("MyriagentHub", true)]
    [InlineData("Hub_2.test-1", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("1Hub", false)]
    [InlineData("My Hub", false)]
    [InlineData("Hub\\x", false)]
    [InlineData("Hub\"", false)]
    public void 服務名稱_只收單純的名稱(string? name, bool ok)
    {
        DeskServiceRules.IsHubServiceName(name).Should().Be(ok);
        (DeskServiceRules.HubClientOf(name) is not null).Should().Be(ok);
    }

    [Fact]
    public void hub_json_來回一致_SID不是那個名稱算出來的不認()
    {
        DeskServiceRules.ParseHubClient(DeskServiceRules.SerializeHubClient(Hub)).Should().Be(Hub);
        DeskServiceRules.ParseHubClient("""{"schema":1,"service":"MyriagentHub","sid":"S-1-5-80-1-2-3-4-5"}""").Should().BeNull("SID 一律以名稱算");
        DeskServiceRules.ParseHubClient("""{"schema":1,"service":"Bad Name","sid":"S-1-5-80-1-2-3-4-5"}""").Should().BeNull();
        DeskServiceRules.ParseHubClient("not json").Should().BeNull();
        DeskServiceRules.ParseHubClient(null).Should().BeNull();
    }

    [Fact]
    public void 伺服器用戶端_要在工作階段0而且是那個服務SID_沒裝伺服器模式一律不算()
    {
        DeskServiceRules.IsHubClient(HubClient, Hub).Should().BeTrue();
        DeskServiceRules.IsHubClient(HubClient with { SessionId = 1 }, Hub).Should().BeFalse("服務都在工作階段 0");
        DeskServiceRules.IsHubClient(HubClient with { UserSid = Me }, Hub).Should().BeFalse();
        DeskServiceRules.IsHubClient(HubClient, null).Should().BeFalse("沒有 hub.json");

        DeskServiceRules.AdmitService(HubClient, serviceIsSystem: true, Hub).Should().BeNull();
        DeskServiceRules.AdmitService(HubClient, serviceIsSystem: true, null).Should().NotBeNull("沒有伺服器模式時工作階段 0 的程序一律不收");
        DeskServiceRules.AdmitService(new DeskServiceClientInfo(1, Me, Me), serviceIsSystem: true, Hub).Should().BeNull("一般的用戶端照舊");
        DeskServiceRules.AdmitHelperOrHub(HubClient, helperSession: 1, helperIsSystem: true, Hub).Should().BeNull("伺服器不在幫手的工作階段也收");
        DeskServiceRules.AdmitHelperOrHub(HubClient, helperSession: 1, helperIsSystem: true, null).Should().NotBeNull();
        DeskServiceRules.AdmitHelperOrHub(new DeskServiceClientInfo(2, Me, Me), helperSession: 1, helperIsSystem: true, Hub).Should().NotBeNull("別的工作階段的人照舊不收");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    public void 伺服器看的是主控台的工作階段_切換中與0不算(int console, int? expected)
        => DeskServiceRules.HubTargetSession(console).Should().Be(expected);

    [Fact]
    public void 游標的位置與大小_照擷取範圍縮放_完全在範圍外不畫()
    {
        // 第二個螢幕（1920 起）縮成一半
        var request = new DeskServiceCaptureRequest(1920, 0, 1920, 1080, 960, 540, false, Cursor: true);
        DeskServiceRules.CursorPlacement(request, 2020, 100, 0, 0, 32, 32).Should().Be(new DeskRect(50, 50, 16, 16));
        DeskServiceRules.CursorPlacement(request, 2020, 100, 10, 10, 32, 32).Should().Be(new DeskRect(45, 45, 16, 16), "熱點對齊游標的位置");
        DeskServiceRules.CursorPlacement(request, 1910, 100, 0, 0, 32, 32).Should().Be(new DeskRect(-5, 50, 16, 16), "跨在邊上的照畫");
        DeskServiceRules.CursorPlacement(request, 100, 100, 0, 0, 32, 32).Should().BeNull("在另一個螢幕");
        DeskServiceRules.CursorPlacement(request, 2020, 2000, 0, 0, 32, 32).Should().BeNull();
        DeskServiceRules.CursorPlacement(request, 2020, 100, 0, 0, 0, 32).Should().BeNull();
    }

    [Fact]
    public void 擷取的要求_游標與標籤讀得回來_標籤拿掉控制字元()
    {
        var request = new DeskServiceCaptureRequest(0, 0, 1920, 1080, 960, 540, true, Cursor: true, Label: "書房");
        DeskServiceRules.TryParseRequest(DeskServiceRules.CaptureRequest(request), out _, out var parsed).Should().BeTrue();
        DeskServiceRules.ParseCaptureRequest(parsed!).Should().Be(request);
        var plain = request with { Cursor = false, Label = null };
        DeskServiceRules.TryParseRequest(DeskServiceRules.CaptureRequest(plain), out _, out var parsedPlain).Should().BeTrue();
        DeskServiceRules.ParseCaptureRequest(parsedPlain!).Should().Be(plain);
        DeskServiceRules.CleanLabel(" 書\u0007房 ").Should().Be("書房");
        DeskServiceRules.CleanLabel("\u0001").Should().BeNull();
        DeskServiceRules.CleanLabel(new string('字', 100))!.Length.Should().Be(DeskServiceRules.MaxLabelChars);
    }

    [Fact]
    public void 列螢幕與輸入的協定_來回一致_不合理的不收()
    {
        var screens = new DeskServiceScreens(
            [new DeskScreenInfo("螢幕 1", new DeskRect(0, 0, 1920, 1080), true), new DeskScreenInfo("螢幕 2", new DeskRect(-1280, 0, 1280, 1024), false)],
            new DeskRect(-1280, 0, 3200, 1080));
        DeskServiceRules.ParseScreens(DeskServiceRules.ScreensReply(screens)).Should().BeEquivalentTo(screens);
        DeskServiceRules.ParseScreens(DeskServiceRules.ErrorReply(DeskServiceRules.CodeFailed, "x")).Should().BeNull();
        DeskServiceRules.ParseScreens("""{"ok":true,"screens":[{"name":"a","x":0,"y":0,"w":0,"h":10}],"virtual":{"x":0,"y":0,"w":10,"h":10}}""").Should().BeNull("寬度 0");

        IReadOnlyList<DeskInputEvent> events = DeskRules.ParseInput(JObject.Parse("""
            {"events":[{"t":"mm","x":0.5,"y":0.25},{"t":"md","x":0.5,"y":0.25,"b":0},{"t":"mu","x":0.5,"y":0.25,"b":0},
                       {"t":"wh","dy":-120},{"t":"kd","k":65},{"t":"ku","k":65},{"t":"tx","s":"你好"}]}
            """))!;
        events.Should().HaveCount(7);
        var input = new DeskServiceHubInput(events, new DeskRect(0, 0, 1920, 1080));
        DeskServiceRules.TryParseRequest(DeskServiceRules.InputRequest(input), out var op, out var request).Should().BeTrue();
        op.Should().Be(DeskServiceRules.OpInput);
        DeskServiceRules.ParseInputRequest(request!).Should().BeEquivalentTo(input);
        DeskServiceRules.ParseInputRequest(JObject.Parse("""{"op":"input","events":[],"screen":{"x":0,"y":0,"w":10,"h":10}}""")).Should().BeNull("沒有事件");
        DeskServiceRules.ParseInputRequest(JObject.Parse("""{"op":"input","events":[{"t":"kd","k":65}]}""")).Should().BeNull("沒有螢幕");
        DeskServiceRules.ParseInputReply(DeskServiceRules.InputReply(3)).Should().Be(3);
        DeskServiceRules.ParseInputReply(DeskServiceRules.ErrorReply(DeskServiceRules.CodeDenied, "x")).Should().BeNull();
    }

    [Fact]
    public void 命令列_install可以帶hub_service_只收合格的名稱_別的模式不收()
    {
        DeskServiceArgs.Parse(["install", "--hub-service", "MyriagentHub"]).HubClient.Should().Be(Hub);
        DeskServiceArgs.Parse(["install"]).HubClient.Should().BeNull();
        DeskServiceArgs.Parse(["install", "--hub-service", "Bad Name"]).Mode.Should().Be(DeskServiceMode.Usage);
        DeskServiceArgs.Parse(["install", "--hub-service"]).Mode.Should().Be(DeskServiceMode.Usage);
        DeskServiceArgs.Parse(["uninstall", "--hub-service", "MyriagentHub"]).Mode.Should().Be(DeskServiceMode.Usage);
    }

    // ---- 管道：服務 ----

    private sealed class FakeIdentifier(DeskServiceClientInfo info) : IDeskClientIdentifier
    {
        public DeskServiceClientInfo Identify(NamedPipeServerStream pipe) => info;
    }

    private sealed class FakeProbe : IDeskSessionProbe
    {
        public List<int> Sessions { get; } = new();

        public DeskServiceProbe Probe(int sessionId)
        {
            lock (Sessions)
                Sessions.Add(sessionId);
            return new DeskServiceProbe(sessionId, "Default", false, 0, ["Default"]);
        }
    }

    private sealed class FakeAgents : ISessionAgents
    {
        public List<int> Opened { get; } = new();

        public string Open(int sessionId)
        {
            lock (Opened)
                Opened.Add(sessionId);
            return DeskServiceRules.HelperPipeName(DeskServiceRules.ServiceName, sessionId, new string('a', 32));
        }
    }

    private static string NewPipe() => DeskServiceRules.TestServicePrefix + Guid.NewGuid().ToString("N")[..8];

    private static async Task<DeskPipeServer> StartAsync(string pipe, DeskServiceClientInfo client, IDeskPipeHandler handler, bool system = false, string? hubSid = null)
    {
        var server = new DeskPipeServer(pipe, system, new FakeIdentifier(client), handler, hubSid);
        server.Start();
        await server.Listening.WaitAsync(TimeSpan.FromSeconds(10));
        return server;
    }

    [Fact]
    public async Task 服務_伺服器用戶端的open與probe都對主控台的工作階段_hello帶hub_不能自己更新()
    {
        var pipe = NewPipe();
        var probe = new FakeProbe();
        var agents = new FakeAgents();
        using var server = await StartAsync(pipe, HubClient, new ServicePipeHandler(Version, system: false, probe, agents, hub: Hub, consoleSession: () => 3));

        using var client = DeskServiceClient.Connect(pipe, TimeSpan.FromSeconds(5));
        var hello = client.Hello();
        hello.Features.Should().Contain(DeskServiceRules.FeatureHub);
        hello.Session.Should().Be(3);
        client.Probe().Session.Should().Be(3);
        client.Open().Should().Contain("-s3-", "主控台的工作階段");
        probe.Sessions.Should().Equal(3);
        agents.Opened.Should().Equal(3);
        DeskServiceRules.ErrorOf(client.Call(DeskServiceRules.UpdateApplyRequest("x")))!.Code.Should().Be(DeskServiceRules.CodeUnsupported, "伺服器不能叫服務自己更新");
    }

    [Fact]
    public async Task 服務_主控台正在切換_回failed()
    {
        var pipe = NewPipe();
        var agents = new FakeAgents();
        using var server = await StartAsync(pipe, HubClient, new ServicePipeHandler(Version, system: false, new FakeProbe(), agents, hub: Hub, consoleSession: () => -1));

        using var client = DeskServiceClient.Connect(pipe, TimeSpan.FromSeconds(5));
        FluentActions.Invoking(() => client.Open()).Should().Throw<InvalidOperationException>().WithMessage("*failed*");
        agents.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task 服務_沒有伺服器模式時同一個身分照一般的規則_工作階段0不收()
    {
        var pipe = NewPipe();
        using var server = await StartAsync(pipe, HubClient, new ServicePipeHandler(Version, system: true, new FakeProbe(), new FakeAgents()));

        using var client = DeskServiceClient.Connect(pipe, TimeSpan.FromSeconds(5));
        FluentActions.Invoking(() => client.Hello()).Should().Throw<InvalidOperationException>().WithMessage("*denied*");
    }

    [Fact]
    public async Task 系統權限用的存取控制_伺服器模式多放行那個服務SID_只能讀寫()
    {
        var pipe = NewPipe();
        using var server = await StartAsync(pipe, new DeskServiceClientInfo(1, Me, Me),
            new ServicePipeHandler(Version, system: true, new FakeProbe(), new FakeAgents(), hub: Hub, consoleSession: () => 1), system: true, hubSid: Hub.Sid);

        using var raw = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        raw.Connect(5000);
        var rules = raw.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var hubRule = rules.Single(r => r.IdentityReference.Value == Hub.Sid);
        hubRule.AccessControlType.Should().Be(AccessControlType.Allow);
        hubRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance).Should().BeFalse("不能冒充服務再開一個同名的管道");
        hubRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadData).Should().BeTrue();
        hubRule.PipeAccessRights.HasFlag(PipeAccessRights.WriteData).Should().BeTrue();
        rules.Should().Contain(r => r.IdentityReference.Value == new SecurityIdentifier(WellKnownSidType.NetworkSid, null).Value && r.AccessControlType == AccessControlType.Deny);
    }

    // ---- 管道：幫手 ----

    private sealed class FakeCapturer : IDesktopCapturer
    {
        public List<DeskServiceCaptureRequest> Requests { get; } = new();

        public string Desktop { get; set; } = "Default";

        public DeskServiceCaptureHeader Capture(DeskServiceCaptureRequest request, byte[] buffer)
        {
            lock (Requests)
                Requests.Add(request);
            var bytes = DeskServiceRules.CaptureBytes(request.OutW, request.OutH);
            buffer.AsSpan(0, bytes).Fill((byte)Requests.Count);
            return new DeskServiceCaptureHeader(DeskServiceRules.CaptureOk, bytes, Desktop, DeskServiceRules.IsSecureDesktop(Desktop), 0);
        }
    }

    private sealed class FakeHubDesktop : IHubDesktop
    {
        public List<(IReadOnlyList<DeskInputEvent> Events, DeskRect Screen)> Injected { get; } = new();

        public int Released;

        public DeskServiceScreens? Screens() => new([new DeskScreenInfo("螢幕 1", new DeskRect(0, 0, 2560, 1440), true)], new DeskRect(0, 0, 2560, 1440));

        public bool InjectAnyDesktop(IReadOnlyList<DeskInputEvent> events, DeskRect screen)
        {
            lock (Injected)
                Injected.Add((events, screen));
            return true;
        }

        public void ReleaseAnyDesktop() => Interlocked.Increment(ref Released);
    }

    private sealed class FakeBanner : IDeskBanner
    {
        public List<string> Shown { get; } = new();

        public void Show(string text)
        {
            lock (Shown)
                Shown.Add(text);
        }
    }

    [Fact]
    public async Task 幫手_伺服器用戶端_列螢幕_任何桌面注入_放開_擷取帶游標與標籤_提示列寫出是誰()
    {
        var pipe = DeskServiceRules.HelperPipeName(NewPipe(), 1, Guid.NewGuid().ToString("N"));
        var capturer = new FakeCapturer();
        var desktop = new FakeHubDesktop();
        var hubBanner = new FakeBanner();
        var secureBanner = new FakeBanner();
        using var server = await StartAsync(pipe, HubClient,
            new AgentPipeHandler(Version, system: false, 1, capturer, banner: secureBanner, hubDesk: new HubDeskOptions(Hub, desktop, hubBanner)));

        using var client = DeskServiceClient.Connect(pipe, TimeSpan.FromSeconds(5));
        client.Hello().Features.Should().Contain(DeskServiceRules.FeatureHub);
        client.Screens().Screens.Single().Bounds.Should().Be(new DeskRect(0, 0, 2560, 1440));

        var events = DeskRules.ParseInput(JObject.Parse("""{"events":[{"t":"kd","k":65},{"t":"ku","k":65}]}"""))!;
        client.Input(new DeskServiceHubInput(events, new DeskRect(0, 0, 2560, 1440))).Should().Be(2);
        desktop.Injected.Single().Screen.Should().Be(new DeskRect(0, 0, 2560, 1440));
        client.Release();
        desktop.Released.Should().Be(1);

        var request = new DeskServiceCaptureRequest(0, 0, 2560, 1440, 1280, 720, true, Cursor: true, Label: "書房");
        var buffer = new byte[DeskServiceRules.CaptureBytes(1280, 720)];
        client.Capture(request, buffer).Result.Should().Be(DeskServiceRules.CaptureOk);
        capturer.Requests.Single().Should().Be(request, "游標與標籤照伺服器的要求交給擷取");
        hubBanner.Shown.Should().ContainSingle().Which.Should().Contain("書房");
        secureBanner.Shown.Should().BeEmpty("使用者的桌面：安全桌面的提示列不出來，伺服器的那一個出來");
    }

    [Fact]
    public async Task 幫手_一般的用戶端不能用伺服器的要求_游標與標籤被拿掉()
    {
        var pipe = DeskServiceRules.HelperPipeName(NewPipe(), 1, Guid.NewGuid().ToString("N"));
        var capturer = new FakeCapturer();
        var desktop = new FakeHubDesktop();
        using var server = await StartAsync(pipe, new DeskServiceClientInfo(1, Me, Me),
            new AgentPipeHandler(Version, system: false, 1, capturer, hubDesk: new HubDeskOptions(Hub, desktop, new FakeBanner())));

        using var client = DeskServiceClient.Connect(pipe, TimeSpan.FromSeconds(5));
        client.Hello().Features.Should().NotContain(DeskServiceRules.FeatureHub);
        FluentActions.Invoking(() => client.Screens()).Should().Throw<InvalidOperationException>().WithMessage("*unsupported*");
        var events = DeskRules.ParseInput(JObject.Parse("""{"events":[{"t":"kd","k":65}]}"""))!;
        FluentActions.Invoking(() => client.Input(new DeskServiceHubInput(events, new DeskRect(0, 0, 10, 10)))).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => client.Release()).Should().Throw<InvalidOperationException>();
        desktop.Injected.Should().BeEmpty();
        desktop.Released.Should().Be(0);

        var buffer = new byte[DeskServiceRules.CaptureBytes(100, 100)];
        client.Capture(new DeskServiceCaptureRequest(0, 0, 100, 100, 100, 100, true, Cursor: true, Label: "x"), buffer);
        capturer.Requests.Single().Should().Be(new DeskServiceCaptureRequest(0, 0, 100, 100, 100, 100, true), "app 的擷取不畫游標、不帶標籤");
    }

    [Fact]
    public async Task 幫手_別的工作階段的人照舊不收_伺服器模式只多收伺服器()
    {
        var pipe = DeskServiceRules.HelperPipeName(NewPipe(), 1, Guid.NewGuid().ToString("N"));
        using var server = await StartAsync(pipe, new DeskServiceClientInfo(2, Me, Me),
            new AgentPipeHandler(Version, system: false, 1, new FakeCapturer(), hubDesk: new HubDeskOptions(Hub, new FakeHubDesktop(), null)));

        using var client = DeskServiceClient.Connect(pipe, TimeSpan.FromSeconds(5));
        FluentActions.Invoking(() => client.Hello()).Should().Throw<InvalidOperationException>().WithMessage("*denied*");
    }
}
