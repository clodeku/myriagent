using Myriagent.Background;
using Myriagent.Hub;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 背景工作健檢的純規則（BackgroundHealthRules）：把 CLI 回報的背景工作對到程序（指令文字、開始時間、指令開出的程式）、
/// 程序樹與歸不到的程序、由取樣推進狀態（有動靜、伺服器、沒有動靜、程序不在了）、標頭與「詳細」的 health
/// </summary>
public sealed class BackgroundHealthRulesTests
{
    private const string Conv = "conv1";
    private const int Cli = 100;
    private static readonly DateTime Start = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Local);
    private static readonly HashSet<HealthStamp> None = [];

    /// <summary>背景工作開始之後幾秒（FILETIME 刻度）</summary>
    private static long At(double seconds) => Start.AddSeconds(seconds).ToFileTimeUtc();

    private static ProcessRow Row(int pid, int parent, double at, string name, string? commandLine = null, string? marker = Conv)
        => new(pid, parent, At(at), name, marker, true, marker == null ? null : commandLine);

    private static HealthStamp Stamp(ProcessRow row) => new(row.Pid, row.CreatedAt);

    private static HealthWorkTarget Work(string id, string? command, double startedAt = 0, ProcessRow? root = null, bool firm = false, params ProcessRow[] members)
        => new(id, command, At(startedAt), root == null ? null : Stamp(root), members.Select(Stamp).ToList(), firm);

    private static HealthTarget Target(params HealthWorkTarget[] works) => new(Conv, Cli, works);

    [Theory]
    [InlineData("  Node  \"C:\\Tools\\x.mjs\"\n --port 3000 ", "node ctoolsx.mjs --port 3000")]
    [InlineData("node /c/tools/x.mjs --port 3000", "node ctoolsx.mjs --port 3000")]
    [InlineData("pwsh -Command 'npm run `dev`'", "pwsh -command npm run dev")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Fuzzy_小寫_拿掉引號斜線冒號_空白壓成一個(string? text, string expected)
        => BackgroundHealthRules.Fuzzy(text).Should().Be(expected);

    [Fact]
    public void MatchRoot_命令列包含整個指令_取最外層的殼層_是確定的()
    {
        // Codex：codex.exe → pwsh -Command "…" → node
        var pwsh = Row(200, Cli, 1, "pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -Command \"node tools/preview-server.mjs --port 18736\"");
        var node = Row(201, 200, 2, "node.exe", "node tools/preview-server.mjs --port 18736");
        var rows = new[] { Row(Cli, 1, -600, "codex.exe", "codex app-server"), pwsh, node, Row(202, 200, 1, "conhost.exe", "conhost 0x4") };

        var found = BackgroundHealthRules.MatchRoot(rows, Conv, Cli, "node tools/preview-server.mjs --port 18736", At(0), None);

        found!.Value.Root.Should().Be(pwsh);
        found.Value.Firm.Should().BeTrue();
        // 只有 node 帶得到命令列（殼層沒有標記）時從 node 往上走到殼層
        var bare = new[] { rows[0], pwsh with { Marker = null, CommandLine = null }, node };
        BackgroundHealthRules.MatchRoot(bare, Conv, Cli, "node tools/preview-server.mjs --port 18736", At(0), None)!.Value.Root.Pid.Should().Be(200);
        // 別的對話的程序不算
        BackgroundHealthRules.MatchRoot(rows, "other", Cli, "node tools/preview-server.mjs --port 18736", At(0), None).Should().BeNull();
    }

    [Fact]
    public void MatchRoot_說明把幾個動作以雙and接起來_每一段都在就算()
    {
        var pwsh = Row(200, Cli, 1, "pwsh.exe", "pwsh.exe -Command \"Set-Location C:\\repo\\shop; node review-server.mjs\"");
        var rows = new[] { pwsh };

        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, "Set-Location C:\\repo\\shop && node review-server.mjs", At(0), None)!.Value.Should().Be((pwsh, true));
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, "Set-Location C:\\repo\\other && node review-server.mjs", At(500), None).Should().BeNull("有一段不在命令列裡");
    }

    [Fact]
    public void MatchRoot_命令列裡沒有指令_開始時間對得上的唯一殼層_不確定()
    {
        // Claude：claude.exe → bash（命令列裡沒有指令）→ sleep（MSYS 程式沒有標記）
        var bash = Row(300, Cli, 0.5, "bash.exe", "bash -c -l \"eval \\\"$(cat /tmp/cmd)\\\"\"");
        var rows = new List<ProcessRow> { Row(Cli, 1, -600, "claude.exe", "claude -p"), bash, Row(301, 300, 0.6, "sleep.exe", null, marker: null) };
        const string command = "sleep 3600 && echo finished-waiting";

        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, command, At(0), None)!.Value.Should().Be((bash, false));

        // 開始時間對不上（把前景的指令移到背景：回報的時間晚了好幾分鐘）
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, command, At(300), None).Should().BeNull();
        // 時間窗裡有兩個殼層：分不出是哪一個
        rows.Add(Row(310, Cli, 5, "bash.exe", "bash -c -l \"eval other\""));
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, command, At(0), None).Should().BeNull();
        // 其中一個被別的背景工作用掉了：剩下的那一個
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, command, At(0), new HashSet<HealthStamp> { Stamp(bash) })!.Value.Root.Pid.Should().Be(310);
        // 很短的指令不比文字，照樣能靠時間
        rows.RemoveAt(rows.Count - 1);
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, "wait", At(0), None)!.Value.Root.Should().Be(bash);
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, null, At(0), None).Should().BeNull("不是指令（子代理、計時器）");
    }

    [Fact]
    public void MatchRoot_指令開出的程式_往上走到最外層的殼層_是確定的()
    {
        // 殼層比回報的開始時間早很多、命令列裡沒有指令；python 的命令列出現在指令裡
        var bash = Row(300, Cli, -200, "bash.exe", "bash -c -l \"eval x\"");
        var inner = Row(301, 300, -199, "bash.exe", null, marker: null);
        var python = Row(302, 301, -198, "python.exe", "\"C:\\Python313\\python.exe\" train.py --epochs 50");
        var rows = new[] { bash, inner, python, Row(303, Cli, -150, "node.exe", "node") };

        var found = BackgroundHealthRules.MatchRoot(rows, Conv, Cli, "cd /c/repo/ml && python train.py --epochs 50", At(0), None);

        found!.Value.Should().Be((bash, true));
        // 只有執行檔名（沒有參數）的不拿來比：太容易誤配
        BackgroundHealthRules.MatchRoot(rows, Conv, Cli, "cd /c/repo && node && echo done", At(0), None).Should().BeNull();
    }

    [Fact]
    public void Resolve_兩個同樣指令的背景工作各對到各的_開始得早的先找()
    {
        var first = Row(200, Cli, 1, "pwsh.exe", "pwsh -Command \"npm run watch:css\"");
        var second = Row(210, Cli, 100, "pwsh.exe", "pwsh -Command \"npm run watch:css\"");
        var rows = new[] { second, first, Row(211, 210, 101, "node.exe", "node npm-cli.js run watch:css") };

        var result = BackgroundHealthRules.Resolve(rows, Target(Work("late", "npm run watch:css", 99), Work("early", "npm run watch:css", 0)));

        result.Select(m => (m.Id, m.Root!.Value.Pid, m.Firm)).Should().Equal(("late", 210, true), ("early", 200, true));
        result[0].Tree.Select(r => r.Pid).Should().Equal(210, 211);
        result[1].Tree.Select(r => r.Pid).Should().Equal(200);
        result[0].RootName.Should().Be("pwsh.exe");
    }

    [Fact]
    public void Resolve_上次的根還在就沿用_根結束了靠上次的成員接著認_都不在就留著根()
    {
        var root = Row(200, Cli, 1, "pwsh.exe", "pwsh -Command \"x\"");
        var child = Row(201, 200, 2, "node.exe", "node server.mjs");
        var grand = Row(202, 201, 3, "node.exe", "node worker.mjs");

        // 根還在：不必再比指令（指令給 null 也沿用），確定與否照上次的
        var kept = BackgroundHealthRules.Resolve([root, child, grand], Target(Work("w", null, 0, root, firm: true, root, child)))[0];
        kept.Root.Should().Be(Stamp(root));
        kept.Firm.Should().BeTrue();
        kept.Tree.Select(r => r.Pid).Should().BeEquivalentTo([200, 201, 202]);

        // 根結束了、子程序還在：根留著（名稱讀不到了），樹是還在的成員與它們的子孫
        var orphaned = BackgroundHealthRules.Resolve([child, grand], Target(Work("w", "zzzzzzzzzzzz", 0, root, firm: true, root, child)))[0];
        orphaned.Root.Should().Be(Stamp(root));
        orphaned.RootName.Should().BeNull();
        orphaned.Firm.Should().BeTrue();
        orphaned.Tree.Select(r => r.Pid).Should().Equal(201, 202);

        // 都不在了：樹是空的
        var gone = BackgroundHealthRules.Resolve([Row(900, 1, 50, "node.exe", "node other.mjs")], Target(Work("w", "zzzzzzzzzzzz", 0, root, firm: true, root, child)))[0];
        gone.Root.Should().Be(Stamp(root));
        gone.Tree.Should().BeEmpty();

        // PID 被別的程序重複使用（建立時間不同）：不算還在
        var reused = BackgroundHealthRules.Resolve([root with { CreatedAt = At(500), CommandLine = "pwsh -Command \"other\"" }], Target(Work("w", "zzzzzzzzzzzz", 0, root, firm: true, root)))[0];
        reused.Tree.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_探針確認已經結束的程序當成不在()
    {
        var root = Row(200, Cli, 1, "pwsh.exe", "pwsh -Command \"node build.mjs --all\"");
        var child = Row(201, 200, 2, "node.exe", "node build.mjs --all");
        var rows = new[] { root, child };

        var result = BackgroundHealthRules.Resolve(rows, Target(Work("w", "node build.mjs --all", 0, root, firm: true, root, child)), new HashSet<HealthStamp> { Stamp(root), Stamp(child) })[0];

        result.Root.Should().Be(Stamp(root), "結束了但還有人握著 handle 的程序仍在程序表裡");
        result.Tree.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_歸不到背景工作的程序算動靜_開始之前就在的與CLI自己不算_沒對到根的沒有()
    {
        var bash = Row(300, Cli, 0.5, "bash.exe", "bash -c -l \"eval x\"");
        // MSYS 的 fork＋exec 讓父子關係斷掉：在做事的程式看起來不在殼層底下
        var worker = Row(400, 998, 30, "ffmpeg.exe", "ffmpeg -i in.mp4 out.mp4");
        var mcp = Row(401, Cli, -600, "node.exe", "node mcp-server.js");
        var rows = new[] { Row(Cli, 1, -700, "claude.exe", "claude -p"), bash, worker, mcp, Row(402, 300, 1, "conhost.exe", "conhost"), Row(403, 1, 40, "node.exe", "node x.js", marker: "other") };

        var result = BackgroundHealthRules.Resolve(rows, Target(Work("timed", "bash scripts/encode-all.sh", 0), Work("agent", null, 0)));

        result[0].Root.Should().Be(Stamp(bash));
        result[0].Firm.Should().BeFalse();
        result[0].Loose.Select(r => r.Pid).Should().Equal(400);
        result[1].Root.Should().BeNull("不是指令：對不到程序");
        result[1].Tree.Should().BeEmpty();
        result[1].Loose.Should().BeEmpty("沒有根就是看不出來，不拿別的程式湊");
    }

    [Fact]
    public void Resolve_指令開出的程式父子關係斷了也算進樹裡()
    {
        var bash = Row(300, Cli, 0.5, "bash.exe", "bash -c -l \"eval x\"");
        var node = Row(500, 997, 20, "node.exe", "node build.mjs --all");
        var child = Row(501, 500, 21, "esbuild.exe", "esbuild --service");

        var result = BackgroundHealthRules.Resolve([bash, node, child], Target(Work("w", "timeout 600 node build.mjs --all", 0)))[0];

        // 殼層的命令列看不出指令：先以開始時間對到那個殼層（不確定）；node 以「命令列出現在指令裡」加進樹，不算歸不到的
        result.Root.Should().Be(Stamp(bash));
        result.Firm.Should().BeFalse();
        result.Tree.Select(r => r.Pid).Should().BeEquivalentTo([300, 500, 501]);
        result.Loose.Should().BeEmpty();

        // 殼層不在開始的那段時間裡：以程式的命令列對到 node（確定），往上沒有殼層，根就是 node
        var early = bash with { CreatedAt = At(-200) };
        var direct = BackgroundHealthRules.Resolve([early, node, child], Target(Work("w", "timeout 600 node build.mjs --all", 0)))[0];
        direct.Root.Should().Be(Stamp(node));
        direct.Firm.Should().BeTrue();
        direct.Tree.Select(r => r.Pid).Should().Equal(500, 501);

        // 根是之前對到的殼層：node 以「命令列出現在指令裡」加進樹，不算歸不到的
        var kept = BackgroundHealthRules.Resolve([bash, node, child], Target(Work("w", "timeout 600 node build.mjs --all", 0, bash, firm: false, bash)))[0];
        kept.Root.Should().Be(Stamp(bash));
        kept.Tree.Select(r => r.Pid).Should().BeEquivalentTo([300, 500, 501]);
        kept.Loose.Should().BeEmpty();
    }

    [Fact]
    public void Tree_種子與子孫_建立得比父程序早的不算_建立時間對不上的種子不算()
    {
        var a = Row(10, 1, 0, "a.exe");
        var b = Row(11, 10, 1, "b.exe");
        var c = Row(12, 11, 2, "c.exe");
        var stale = Row(13, 10, -5, "old.exe");
        var self = Row(14, 14, 3, "self.exe");
        var rows = new[] { a, b, c, stale, self };

        BackgroundHealthRules.Tree(rows, [Stamp(a)]).Select(r => r.Pid).Should().Equal(10, 11, 12);
        BackgroundHealthRules.Tree(rows, [new HealthStamp(10, At(99))]).Should().BeEmpty();
        BackgroundHealthRules.Tree(rows, [Stamp(self), Stamp(self), Stamp(c)]).Select(r => r.Pid).Should().Equal(14, 12);
    }

    private static HealthReading Reading(HealthStamp? root, IEnumerable<(int Pid, ulong Cycles)> alive, IEnumerable<(int Pid, ulong Cycles)>? loose = null,
        IEnumerable<int>? ports = null, bool firm = true)
        => new("w", root, root == null ? null : "pwsh.exe", alive.Select(p => new HealthProcess(p.Pid, At(p.Pid), p.Cycles)).ToList(),
            (loose ?? []).Select(p => new HealthProcess(p.Pid, At(p.Pid), p.Cycles)).ToList(), (ports ?? []).ToList(), firm);

    private static readonly HealthStamp Root = new(200, At(200));

    [Fact]
    public void Advance_對不到程序是看不出來_第一次對到算有動靜()
    {
        var unknown = BackgroundHealthRules.Advance(null, Reading(null, []), Start);
        unknown.State.Should().Be(BackgroundHealthState.Unknown);
        unknown.Root.Should().BeNull();
        BackgroundHealthRules.Advance(unknown, Reading(null, []), Start.AddMinutes(5)).Since.Should().Be(Start);

        var active = BackgroundHealthRules.Advance(unknown, Reading(Root, [(200, 5_000), (201, 9_000)]), Start.AddMinutes(6));
        active.State.Should().Be(BackgroundHealthState.Active);
        active.Since.Should().Be(Start.AddMinutes(6));
        active.ActiveAt.Should().Be(Start.AddMinutes(6));
        active.Root.Should().Be(Root);
        active.RootName.Should().Be("pwsh.exe");
        active.Firm.Should().BeTrue();
        active.Members.Select(m => m.Pid).Should().Equal(200, 201);
        active.Cycles.Should().HaveCount(2);
    }

    [Fact]
    public void Advance_CPU用量到門檻或開了新的程序才算有動靜_十分鐘沒有就是沒有動靜()
    {
        var t = Start;
        var h = BackgroundHealthRules.Advance(null, Reading(Root, [(200, 1_000_000)]), t);

        // 閒著的執行環境每分鐘用掉的一點點不算
        for (int i = 1; i <= 9; i++)
            h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 1_000_000 + (ulong)i * 900_000)]), t.AddMinutes(i));
        h.State.Should().Be(BackgroundHealthState.Active, "還不到十分鐘");
        h.ActiveAt.Should().Be(t);
        h.Since.Should().Be(t);

        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 10_000_000)]), t.AddMinutes(10));
        h.State.Should().Be(BackgroundHealthState.Quiet);
        h.Since.Should().Be(t, "沒有動靜從最後一次有動靜算起");

        // 真的做了事：回到有動靜
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 10_000_000 + BackgroundHealthRules.ActiveCycles)]), t.AddMinutes(11));
        h.State.Should().Be(BackgroundHealthState.Active);
        h.ActiveAt.Should().Be(t.AddMinutes(11));
        h.Since.Should().Be(t.AddMinutes(11));

        // 開了新的程序也算（一串指令走到下一步）；歸不到的程序的用量也算
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 20_000_000), (205, 10)]), t.AddMinutes(30));
        h.State.Should().Be(BackgroundHealthState.Active);
        h.ActiveAt.Should().Be(t.AddMinutes(30));
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 20_000_000), (205, 10)], loose: [(400, 1)]), t.AddMinutes(45));
        h.ActiveAt.Should().Be(t.AddMinutes(45), "歸不到的程序是新出現的");
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 20_000_000), (205, 10)], loose: [(400, 50_000_000)]), t.AddMinutes(60));
        h.State.Should().Be(BackgroundHealthState.Active);
        h.ActiveAt.Should().Be(t.AddMinutes(60));
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 20_000_000), (205, 10)], loose: [(400, 50_000_000)]), t.AddMinutes(75));
        h.State.Should().Be(BackgroundHealthState.Quiet);
        h.Since.Should().Be(t.AddMinutes(60));
        // 用量的數字變小（讀不到時是 0）不算
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 0), (205, 0)], loose: [(400, 0)]), t.AddMinutes(76));
        h.State.Should().Be(BackgroundHealthState.Quiet);
    }

    [Fact]
    public void Advance_在監聽連接埠的是伺服器_閒著也是()
    {
        var h = BackgroundHealthRules.Advance(null, Reading(Root, [(200, 1), (201, 1)], ports: [18737, 18736, 18736]), Start);
        h.State.Should().Be(BackgroundHealthState.Server);
        h.Ports.Should().Equal(18736, 18737);

        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 1), (201, 1)], ports: [18736]), Start.AddHours(14));
        h.State.Should().Be(BackgroundHealthState.Server, "伺服器閒著是正常的");
        h.Since.Should().Be(Start);

        // 不再監聽了：照動靜算（14 小時沒有動靜）
        h = BackgroundHealthRules.Advance(h, Reading(Root, [(200, 1), (201, 1)]), Start.AddHours(14).AddMinutes(1));
        h.State.Should().Be(BackgroundHealthState.Quiet);
        h.Since.Should().Be(Start);
    }

    [Fact]
    public void Advance_程序都不在了_確定的根才算不在了_只靠時間對到的回到看不出來()
    {
        var active = BackgroundHealthRules.Advance(null, Reading(Root, [(200, 1)]), Start);

        var gone = BackgroundHealthRules.Advance(active, Reading(Root, []), Start.AddMinutes(5));
        gone.State.Should().Be(BackgroundHealthState.Gone);
        gone.Since.Should().Be(Start.AddMinutes(5));
        gone.Root.Should().Be(Root, "根留著：下次沿著它認，也讓標頭寫得出是哪個程序");
        gone.Firm.Should().BeTrue();
        gone.Members.Should().BeEmpty();
        BackgroundHealthRules.Advance(gone, Reading(Root, []), Start.AddMinutes(9)).Since.Should().Be(Start.AddMinutes(5));

        // 還有歸不到的程序在跑：不能說不在了
        BackgroundHealthRules.Advance(active, Reading(Root, [], loose: [(400, 1)]), Start.AddMinutes(5)).State.Should().Be(BackgroundHealthState.Active);

        // 之後又對到新的程序：從頭算
        var back = BackgroundHealthRules.Advance(gone, Reading(new HealthStamp(300, At(300)), [(300, 1)]), Start.AddMinutes(10));
        back.State.Should().Be(BackgroundHealthState.Active);
        back.ActiveAt.Should().Be(Start.AddMinutes(10));

        // 只靠開始時間對到的殼層結束了：可能其實是另一個指令的殼層，不說不在了
        var loose = BackgroundHealthRules.Advance(null, Reading(Root, [(200, 1)], firm: false), Start);
        loose.Firm.Should().BeFalse();
        var unknown = BackgroundHealthRules.Advance(loose, Reading(Root, [], firm: false), Start.AddMinutes(5));
        unknown.State.Should().Be(BackgroundHealthState.Unknown);
        unknown.Root.Should().BeNull("下次重新找");
    }

    [Fact]
    public void View_標頭只放狀態變了才會變的欄位_詳細多了程序與最後有動靜的時間()
    {
        BackgroundHealthRules.View(null).Should().BeNull();
        BackgroundHealthRules.View(new WorkHealth { State = BackgroundHealthState.Unknown, Since = Start }).Should().BeNull();

        var server = new WorkHealth
        {
            State = BackgroundHealthState.Server, Since = Start, ActiveAt = Start.AddMinutes(3), Root = Root, RootName = "pwsh.exe",
            Members = [Root, new HealthStamp(201, 1)], Ports = [1, 2, 3, 4, 5],
        };
        var since = new DateTimeOffset(Start).ToUnixTimeMilliseconds();
        JToken.DeepEquals(BackgroundHealthRules.View(server), new JObject { ["state"] = "server", ["since"] = since, ["ports"] = new JArray(1, 2, 3, 4), ["pid"] = 200 })
            .Should().BeTrue(BackgroundHealthRules.View(server)!.ToString());
        var detail = BackgroundHealthRules.DetailView(server)!;
        detail.Value<long>("activeAt").Should().Be(new DateTimeOffset(Start.AddMinutes(3)).ToUnixTimeMilliseconds());
        detail.Value<int>("procs").Should().Be(2);
        detail.Value<string>("program").Should().Be("pwsh.exe");

        var gone = new WorkHealth { State = BackgroundHealthState.Gone, Since = Start, Root = Root };
        BackgroundHealthRules.View(gone)!.Properties().Select(p => p.Name).Should().Equal("state", "since", "pid");
        BackgroundHealthRules.DetailView(gone)!["procs"].Should().BeNull("不在了：沒有還在跑的程序");
        BackgroundHealthRules.View(new WorkHealth { State = BackgroundHealthState.Quiet, Since = Start })!.Value<string>("state").Should().Be("quiet");
        BackgroundHealthRules.View(new WorkHealth { State = BackgroundHealthState.Active, Since = Start })!.Value<string>("state").Should().Be("active");
    }

    [Fact]
    public void Mark與Worst_把狀態加到標頭的那幾列_同樣說明的取最需要注意的()
    {
        var quiet = new WorkHealth { State = BackgroundHealthState.Quiet, Since = Start };
        var background = new JObject
        {
            ["count"] = 3,
            ["tasks"] = new JArray(new JObject { ["key"] = "t1", ["tool"] = "執行指令" }, new JObject { ["key"] = "t2" }, new JObject { ["tool"] = "子代理" },
                new JObject { ["key"] = "t1", ["carried"] = "Claude 主帳戶" }),
        };

        BackgroundHealthRules.Mark(background, new Dictionary<string, WorkHealth> { ["t1"] = quiet, ["t9"] = quiet, ["t2"] = new WorkHealth { State = BackgroundHealthState.Unknown } });

        background["tasks"]![0]!["health"]!.Value<string>("state").Should().Be("quiet");
        background["tasks"]![1]!["health"].Should().BeNull("看不出來的不放");
        background["tasks"]![2]!["health"].Should().BeNull();
        background["tasks"]![3]!["health"].Should().BeNull("留在原帳戶的程序裡跑的不是目前的會話的");
        BackgroundHealthRules.Mark(null, new Dictionary<string, WorkHealth> { ["t1"] = quiet });
        BackgroundHealthRules.Mark(new JObject { ["count"] = 1 }, new Dictionary<string, WorkHealth> { ["t1"] = quiet });

        WorkHealth Of(BackgroundHealthState state) => new() { State = state };
        BackgroundHealthRules.Worst([Of(BackgroundHealthState.Server), null, Of(BackgroundHealthState.Quiet), Of(BackgroundHealthState.Active)])!.State.Should().Be(BackgroundHealthState.Quiet);
        BackgroundHealthRules.Worst([Of(BackgroundHealthState.Quiet), Of(BackgroundHealthState.Gone)])!.State.Should().Be(BackgroundHealthState.Gone);
        BackgroundHealthRules.Worst([Of(BackgroundHealthState.Unknown), Of(BackgroundHealthState.Server)])!.State.Should().Be(BackgroundHealthState.Server);
        BackgroundHealthRules.Worst([null]).Should().BeNull();
    }

    [Fact]
    public void 瀏覽器監聽的除錯埠不算伺服器_殼層的名稱()
    {
        foreach (var name in new[] { "chrome.exe", "MSEDGE.EXE", "chrome-headless-shell.exe", "msedgewebview2.exe", "chromedriver.exe" })
            BackgroundHealthRules.CountsAsServer(name).Should().BeFalse(name);
        foreach (var name in new[] { "node.exe", "python.exe", "dotnet.exe", "MyriagentHub.exe" })
            BackgroundHealthRules.CountsAsServer(name).Should().BeTrue(name);
        foreach (var name in new[] { "bash.exe", "PWSH.EXE", "powershell.exe", "cmd.exe", "sh.exe" })
            BackgroundHealthRules.IsShell(name).Should().BeTrue(name);
        BackgroundHealthRules.IsShell("node.exe").Should().BeFalse();
    }
}
