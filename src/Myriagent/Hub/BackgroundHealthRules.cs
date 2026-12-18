using System.Text;
using Myriagent.Background;
using Myriagent.Rendering;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 背景工作的健康狀態（2026-12-19 使用者要求：跑了非常久的背景工作看不出是不是壞掉了，要有檢查機制）：
/// 對不到程序（看不出來）、有動靜、伺服器（在監聽連接埠，閒著是正常的）、一陣子沒有動靜、程序已經不在
/// </summary>
internal enum BackgroundHealthState
{
    Unknown,
    Active,
    Server,
    Quiet,
    Gone,
}

/// <summary>一個程序（PID＋建立時間〔FILETIME 的 UTC 刻度〕，分辨 PID 被重複使用）</summary>
internal readonly record struct HealthStamp(int Pid, long CreatedAt);

/// <summary>探針讀到的一個還在跑的程序與它累計用掉的 CPU 週期數（QueryProcessCycleTime）</summary>
internal readonly record struct HealthProcess(int Pid, long CreatedAt, ulong Cycles)
{
    public HealthStamp Stamp => new(Pid, CreatedAt);
}

/// <summary>
/// 要檢查的一個背景工作（中樞在 UI 執行緒組好、探針在背景執行緒用）：<paramref name="Id"/> 是這個對話裡的這一個背景工作；
/// <paramref name="Command"/> 是指令全文（只有指令類的才找得到程序，其他是 null）；<paramref name="StartedAt"/> 是開始的時間（FILETIME 的 UTC 刻度）；
/// <paramref name="Root"/> 與 <paramref name="Members"/> 是上次對到的程序樹（還沒對到過是 null 與空的），<paramref name="Firm"/> 是那個根是不是以指令文字對到的
/// </summary>
internal sealed record HealthWorkTarget(string Id, string? Command, long StartedAt, HealthStamp? Root, IReadOnlyList<HealthStamp> Members, bool Firm = false);

/// <summary>一個對話要檢查的背景工作與它的 CLI 程序</summary>
internal sealed record HealthTarget(string ConversationId, int CliProcessId, IReadOnlyList<HealthWorkTarget> Works);

/// <summary>
/// 一個背景工作對到的程序（<see cref="BackgroundHealthRules.Resolve"/>）：<paramref name="Root"/> 是程序樹的根（對不到是 null；上次的根不在了、
/// 也找不到新的時留著上次的）、<paramref name="Tree"/> 是樹裡的程序、<paramref name="Loose"/> 是這個對話在它開始之後開出、歸不到任何背景工作的程序。
/// <paramref name="Firm"/>：根是以指令文字對到的（確定是它）；只靠開始時間對到的殼層是 false——可能其實是同時開始的另一個指令
/// </summary>
internal sealed record HealthMembers(string Id, HealthStamp? Root, string? RootName, IReadOnlyList<ProcessRow> Tree, IReadOnlyList<ProcessRow> Loose, bool Firm = false);

/// <summary>
/// 探針對一個背景工作讀到的：<paramref name="Root"/> 是它的程序樹的根（對不到是 null）、<paramref name="Alive"/> 是樹裡還在跑的程序、
/// <paramref name="Loose"/> 是歸不到任何背景工作、還在跑的程序（只算動靜，不算連接埠）、<paramref name="Ports"/> 是樹裡的程序在監聽的 TCP 連接埠、
/// <paramref name="Firm"/> 同 <see cref="HealthMembers.Firm"/>
/// </summary>
internal sealed record HealthReading(string Id, HealthStamp? Root, string? RootName, IReadOnlyList<HealthProcess> Alive, IReadOnlyList<HealthProcess> Loose,
    IReadOnlyList<int> Ports, bool Firm = false);

/// <summary>一個背景工作目前的健康狀態（只在記憶體；中樞每次取樣以 <see cref="BackgroundHealthRules.Advance"/> 推進）</summary>
internal sealed record WorkHealth
{
    public BackgroundHealthState State { get; init; }

    /// <summary>進入這個狀態的時間（沒有動靜＝最後一次有動靜的時間）</summary>
    public DateTime Since { get; init; }

    /// <summary>最後一次看到動靜（CPU 有在用、開了新的程序）的時間；還沒對到程序是 null</summary>
    public DateTime? ActiveAt { get; init; }

    public HealthStamp? Root { get; init; }

    public string? RootName { get; init; }

    /// <summary>根是以指令文字對到的（<see cref="HealthMembers.Firm"/>）</summary>
    public bool Firm { get; init; }

    /// <summary>樹裡還在跑的程序（下一次取樣沿著它們認，根結束了也認得子程序）</summary>
    public IReadOnlyList<HealthStamp> Members { get; init; } = [];

    /// <summary>還在跑的程序（樹裡的與歸不到背景工作的）上次的 CPU 週期數</summary>
    public IReadOnlyDictionary<HealthStamp, ulong> Cycles { get; init; } = new Dictionary<HealthStamp, ulong>();

    public IReadOnlyList<int> Ports { get; init; } = [];
}

/// <summary>
/// 背景工作健檢的純規則（AgentHub.BackgroundHealth.cs、Background/BackgroundHealthProbe.cs）：
/// 把 CLI 回報的背景工作對到作業系統的程序（<see cref="Resolve"/>）、由每次取樣推進狀態（<see cref="Advance"/>）、
/// 標頭與「詳細」的 health（<see cref="View"/>）。什麼時候請代理檢查在 <see cref="BackgroundWatchRules"/>。
/// 判斷只是證據，不是結論：沒有動靜的可能在等很久才會來的東西、有動靜的也可能在空轉，所以真的可疑時交給代理確認
/// </summary>
internal static class BackgroundHealthRules
{
    /// <summary>
    /// 一次取樣（約 1 分鐘）裡用掉的 CPU 週期數到這個量才算有動靜（約幾毫秒的 CPU）。2026-12-19 實測：閒著的 node 伺服器每分鐘約 100 萬
    /// （執行環境自己的例行工作），在 sleep 的指令與等子程序的殼層是 0；真的做了事（一次輪詢、一次請求）遠超過這個量
    /// </summary>
    internal const ulong ActiveCycles = 10_000_000;

    /// <summary>這麼久沒有動靜就算「沒有動靜」（標頭開始顯示）</summary>
    internal static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 以開始時間找殼層（指令文字對不上時）：殼層的建立時間在背景工作的開始時間之前這麼久、到之後 <see cref="StartLag"/> 之內。
    /// 開始時間是工具卡建立或會話回報的時間：卡片建立之後還要等核准（自動模式的檢查要幾秒）才開程序，會話回報則在程序開了之後
    /// </summary>
    internal static readonly TimeSpan StartLead = TimeSpan.FromSeconds(20);

    internal static readonly TimeSpan StartLag = TimeSpan.FromSeconds(60);

    /// <summary>以指令文字比對時，正規化後至少要這麼長（太短的像 wait、ls 到處都對得上）</summary>
    internal const int MinCommandLength = 8;

    /// <summary>標頭與「詳細」最多列幾個連接埠</summary>
    internal const int MaxPorts = 4;

    /// <summary>往上找父程序最多幾層（防環）</summary>
    private const int MaxDepth = 64;

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash.exe", "sh.exe", "zsh.exe", "dash.exe", "pwsh.exe", "powershell.exe", "cmd.exe",
    };

    private static readonly HashSet<string> ConsoleHosts = new(StringComparer.OrdinalIgnoreCase) { "conhost.exe", "openconsole.exe" };

    /// <summary>
    /// 瀏覽器（自動化腳本開的）：它們監聽的是除錯用的連接埠，不代表這個背景工作是伺服器——
    /// 卡住的 Playwright 腳本（browser.close() 不返回）正是要抓的那一種，不能因為 Chrome 開著除錯埠就當成伺服器不檢查
    /// </summary>
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "chromium.exe", "headless_shell.exe", "chrome-headless-shell.exe", "msedgewebview2.exe",
        "chromedriver.exe", "msedgedriver.exe", "geckodriver.exe", "brave.exe", "opera.exe",
    };

    /// <summary>殼層（代理的指令多半包在一層殼層裡執行：Claude 的 bash -c、Codex 的 pwsh -Command）</summary>
    public static bool IsShell(string name) => Shells.Contains(name);

    /// <summary>這個程序監聽的連接埠算不算「這個背景工作是伺服器」（瀏覽器的不算）</summary>
    public static bool CountsAsServer(string name) => !Browsers.Contains(name);

    /// <summary>
    /// 比對指令文字用的寬鬆正規化：小寫，拿掉引號、反斜線、斜線、冒號與反引號（殼層之間跳脫的寫法不同：Codex 傳給 pwsh 的引號前面多了反斜線，
    /// Git Bash 的 /c/x 與 C:\x 是同一個路徑），空白（含換行）壓成一個
    /// </summary>
    public static string Fuzzy(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool space = false;
        foreach (var ch in text)
        {
            if (ch is '"' or '\'' or '\\' or '/' or ':' or '`')
                continue;
            if (char.IsWhiteSpace(ch))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
                sb.Append(' ');
            space = false;
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 把一個對話的背景工作對到程序。上次的根還在的沿用；其他的重新找（<see cref="MatchRoot"/>，開始得早的先找，一個根只給一個背景工作）；
    /// 找不到新的就留著上次的根（樹空了＝程序不在了）。每個背景工作的樹是根、上次的成員、命令列出現在指令裡的程式，與它們的子孫
    /// （<see cref="Tree"/>）；這個對話在它開始之後開出、歸不到任何背景工作的程序列在 Loose——Git Bash 經 timeout、env、bash -c 開的程式
    /// 和殼層的父子關係會斷掉（MSYS 的 fork＋exec），真正在做事的程式可能不在樹裡，它的動靜要算，不然忙著的工作會被當成沒有動靜。
    /// <paramref name="dead"/> 是探針確認已經結束的程序（結束了但還有人握著 handle 的仍在程序表裡）
    /// </summary>
    public static List<HealthMembers> Resolve(IReadOnlyList<ProcessRow> rows, HealthTarget target, IReadOnlySet<HealthStamp>? dead = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(target);
        if (dead is { Count: > 0 })
            rows = rows.Where(r => !dead.Contains(new HealthStamp(r.Pid, r.CreatedAt))).ToList();
        var byPid = Index(rows);
        var works = target.Works;
        var roots = new ProcessRow?[works.Count];
        var firm = new bool[works.Count];
        var taken = new HashSet<HealthStamp>();
        for (int i = 0; i < works.Count; i++)
        {
            firm[i] = works[i].Firm;
            if (works[i].Root is { } root && byPid.TryGetValue(root.Pid, out var row) && row.CreatedAt == root.CreatedAt && taken.Add(root))
                roots[i] = row;
        }
        foreach (int i in Enumerable.Range(0, works.Count).Where(i => roots[i] == null).OrderBy(i => works[i].StartedAt).ToList())
        {
            if (MatchRoot(rows, target.ConversationId, target.CliProcessId, works[i].Command, works[i].StartedAt, taken) is { } found)
            {
                roots[i] = found.Root;
                firm[i] = found.Firm;
                taken.Add(new HealthStamp(found.Root.Pid, found.Root.CreatedAt));
            }
        }

        var candidates = Candidates(rows, target.ConversationId, target.CliProcessId);
        var trees = new List<ProcessRow>[works.Count];
        var inTree = new HashSet<int>();
        for (int i = 0; i < works.Count; i++)
        {
            var seeds = new List<HealthStamp>(works[i].Members);
            if (roots[i] is { } root)
                seeds.Add(new HealthStamp(root.Pid, root.CreatedAt));
            // 還沒對到過程序的不加：沒有根就是看不出來，不拿別的程式湊
            if (roots[i] != null || works[i].Root != null)
            {
                var wanted = Fuzzy(works[i].Command);
                if (wanted.Length >= MinCommandLength)
                    seeds.AddRange(candidates.Where(r => !IsShell(r.Name) && InCommand(r, wanted)).Select(r => new HealthStamp(r.Pid, r.CreatedAt)));
            }
            trees[i] = Tree(rows, seeds);
            foreach (var row in trees[i])
                inTree.Add(row.Pid);
        }

        var result = new List<HealthMembers>(works.Count);
        long lead = StartLead.Ticks;
        for (int i = 0; i < works.Count; i++)
        {
            var work = works[i];
            HealthStamp? rootStamp = roots[i] is { } r ? new HealthStamp(r.Pid, r.CreatedAt) : work.Root;
            List<ProcessRow> loose = rootStamp == null
                ? []
                : candidates.Where(c => !inTree.Contains(c.Pid) && c.CreatedAt >= work.StartedAt - lead).ToList();
            result.Add(new HealthMembers(work.Id, rootStamp, roots[i]?.Name, trees[i], loose, firm[i]));
        }
        return result;
    }

    /// <summary>這個對話的程序（帶它的標記）裡可能是背景工作的：不是 CLI 自己、不是主控台視窗的宿主</summary>
    private static List<ProcessRow> Candidates(IReadOnlyList<ProcessRow> rows, string conversationId, int cliProcessId)
        => rows.Where(r => r.Marker == conversationId && r.Pid != cliProcessId && !ConsoleHosts.Contains(r.Name)).ToList();

    /// <summary>
    /// 找一個背景工作的程序樹的根。候選是帶這個對話標記（<see cref="ProcessRow.Marker"/>）、不是 CLI 自己的程序，依序試：
    /// 一、程序的命令列包含整個指令（Codex：pwsh -Command "…指令…"）；二、建立時間和背景工作的開始時間對得上（<see cref="StartLead"/>、
    /// <see cref="StartLag"/>）、而且只有一個的最外層殼層（Claude 的殼層命令列裡沒有指令）；三、指令裡包含那個程序的命令列
    /// （執行檔名加參數：指令開出的程式）。對到的程序往上走到最外層的殼層當根——一串指令的每一步是不同的程式，殼層才是整個工作。
    /// 文字對得上好幾個時取建立時間最接近開始時間的；<paramref name="taken"/> 是別的背景工作已經用掉的根。對不到回 null（之後的取樣再試）。
    /// Firm：以指令文字對到的（一、三）；只靠開始時間的（二）不夠確定——Claude 把前景的指令移到背景時回報的開始時間比程序晚很多，
    /// 那個時間窗裡的殼層可能是接著執行的另一個指令，它結束了不能就說這個背景工作的程序不在了（<see cref="Advance"/>）
    /// </summary>
    public static (ProcessRow Root, bool Firm)? MatchRoot(IReadOnlyList<ProcessRow> rows, string conversationId, int cliProcessId, string? command, long startedAt,
        IReadOnlySet<HealthStamp> taken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(taken);
        var wanted = Fuzzy(command);
        if (wanted.Length == 0)
            return null;
        var byPid = Index(rows);
        var candidates = Candidates(rows, conversationId, cliProcessId);
        long Distance(ProcessRow r) => Math.Abs(r.CreatedAt - startedAt);
        bool Free(ProcessRow root) => !taken.Contains(new HealthStamp(root.Pid, root.CreatedAt));
        bool textual = wanted.Length >= MinCommandLength;

        if (textual)
        {
            // 一、命令列包含整個指令（Codex 的說明把幾個動作以 && 接起來，原本的指令不一定這樣寫：每一段都在就算）
            var parts = wanted.Split(" && ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var row in candidates.Where(r => ContainsAll(Fuzzy(r.CommandLine), parts)).OrderBy(Distance))
            {
                var root = Outermost(row, byPid, cliProcessId);
                if (Free(root))
                    return (root, true);
            }
        }
        // 二、開始時間對得上的最外層殼層，而且只有一個
        var timed = candidates.Where(r => IsShell(r.Name) && r.CreatedAt >= startedAt - StartLead.Ticks && r.CreatedAt <= startedAt + StartLag.Ticks
            && ReferenceEquals(Outermost(r, byPid, cliProcessId), r) && Free(r)).ToList();
        if (timed.Count == 1)
            return (timed[0], false);
        if (textual)
        {
            // 三、指令裡包含這個程式的命令列（有參數的才比：只有執行檔名太容易誤配）
            foreach (var row in candidates.Where(r => !IsShell(r.Name) && InCommand(r, wanted)).OrderBy(Distance))
            {
                var root = Outermost(row, byPid, cliProcessId);
                if (Free(root))
                    return (root, true);
            }
        }
        return null;
    }

    private static bool ContainsAll(string commandLine, string[] parts)
        => commandLine.Length > 0 && parts.Length > 0 && parts.All(p => commandLine.Contains(p, StringComparison.Ordinal));

    private static bool InCommand(ProcessRow row, string wanted)
    {
        var program = Fuzzy(BackgroundProgramRules.ShortCommand(row.CommandLine, row.Name, int.MaxValue));
        return program.Length >= MinCommandLength && program.Contains(' ') && wanted.Contains(program, StringComparison.Ordinal);
    }

    /// <summary>往上走到最外層的殼層：父程序還在（建立得不比它晚）、是殼層、不是 CLI 自己就繼續往上</summary>
    private static ProcessRow Outermost(ProcessRow row, IReadOnlyDictionary<int, ProcessRow> byPid, int cliProcessId)
    {
        var current = row;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (current.ParentPid == current.Pid || current.ParentPid == cliProcessId || !byPid.TryGetValue(current.ParentPid, out var parent)
                || parent.CreatedAt > current.CreatedAt || !IsShell(parent.Name))
                break;
            current = parent;
        }
        return current;
    }

    /// <summary>
    /// 一棵程序樹：<paramref name="seeds"/> 裡還在程序表裡的（PID 與建立時間都對得上），加上它們的子孫（父 PID 對得上、建立得不比父程序早）。
    /// 根結束了、子程序還在時靠上次的成員接著認
    /// </summary>
    public static List<ProcessRow> Tree(IReadOnlyList<ProcessRow> rows, IEnumerable<HealthStamp> seeds)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(seeds);
        var byPid = Index(rows);
        var children = rows.Where(r => r.ParentPid != r.Pid).ToLookup(r => r.ParentPid);
        var result = new List<ProcessRow>();
        var seen = new HashSet<int>();
        var queue = new Queue<ProcessRow>();
        foreach (var seed in seeds)
        {
            if (byPid.TryGetValue(seed.Pid, out var row) && row.CreatedAt == seed.CreatedAt && seen.Add(row.Pid))
                queue.Enqueue(row);
        }
        while (queue.Count > 0)
        {
            var row = queue.Dequeue();
            result.Add(row);
            foreach (var child in children[row.Pid])
            {
                if (child.CreatedAt >= row.CreatedAt && seen.Add(child.Pid))
                    queue.Enqueue(child);
            }
        }
        return result;
    }

    private static Dictionary<int, ProcessRow> Index(IReadOnlyList<ProcessRow> rows)
    {
        var byPid = new Dictionary<int, ProcessRow>(rows.Count);
        foreach (var row in rows)
            byPid.TryAdd(row.Pid, row);
        return byPid;
    }

    /// <summary>
    /// 由一次取樣推進狀態：對不到程序＝看不出來；對到過、樹裡與歸不到的程序都不在＝不在了（只靠開始時間對到的不算：回到看不出來、
    /// 下次重新找）；樹裡有程序在監聽連接埠＝伺服器；其他看動靜——
    /// 這次用掉的 CPU 週期數到 <see cref="ActiveCycles"/>、或開了新的程序就算有動靜（第一次對到也算），
    /// 超過 <see cref="QuietAfter"/> 沒有動靜是「沒有動靜」（<see cref="WorkHealth.Since"/> 是最後一次有動靜的時間）
    /// </summary>
    public static WorkHealth Advance(WorkHealth? previous, HealthReading reading, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (reading.Root is not { } root)
            return new WorkHealth { State = BackgroundHealthState.Unknown, Since = previous is { State: BackgroundHealthState.Unknown } ? previous.Since : now };
        if (reading.Alive.Count == 0 && reading.Loose.Count == 0)
        {
            if (!reading.Firm)
                return new WorkHealth { State = BackgroundHealthState.Unknown, Since = now };
            return new WorkHealth
            {
                State = BackgroundHealthState.Gone,
                Since = previous is { State: BackgroundHealthState.Gone } ? previous.Since : now,
                ActiveAt = previous?.ActiveAt,
                Root = root,
                RootName = reading.RootName ?? previous?.RootName,
                Firm = true,
            };
        }
        bool first = previous == null || previous.State is BackgroundHealthState.Unknown or BackgroundHealthState.Gone;
        ulong delta = 0;
        bool spawned = false;
        var cycles = new Dictionary<HealthStamp, ulong>(reading.Alive.Count + reading.Loose.Count);
        foreach (var process in reading.Alive.Concat(reading.Loose))
        {
            cycles[process.Stamp] = process.Cycles;
            if (first)
                continue;
            if (previous!.Cycles.TryGetValue(process.Stamp, out var last))
                delta += process.Cycles > last ? process.Cycles - last : 0;
            else
                spawned = true;
        }
        var activeAt = first || spawned || delta >= ActiveCycles ? now : previous!.ActiveAt ?? now;
        var ports = reading.Ports.Distinct().OrderBy(p => p).ToList();
        var state = ports.Count > 0 ? BackgroundHealthState.Server
            : now - activeAt >= QuietAfter ? BackgroundHealthState.Quiet
            : BackgroundHealthState.Active;
        return new WorkHealth
        {
            State = state,
            Since = state == BackgroundHealthState.Quiet ? activeAt : previous != null && previous.State == state ? previous.Since : now,
            ActiveAt = activeAt,
            Root = root,
            RootName = reading.RootName ?? previous?.RootName,
            Firm = reading.Firm,
            Members = reading.Alive.Select(p => p.Stamp).ToList(),
            Cycles = cycles,
            Ports = ports,
        };
    }

    /// <summary>協定裡的狀態名稱（標頭與 taskDetail 的 health.state）；看不出來的是 null（不送）</summary>
    public static string? StateName(BackgroundHealthState state) => state switch
    {
        BackgroundHealthState.Unknown => null,
        BackgroundHealthState.Active => "active",
        BackgroundHealthState.Server => "server",
        BackgroundHealthState.Quiet => "quiet",
        BackgroundHealthState.Gone => "gone",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>同一個說明有好幾個背景工作時標頭只列一次：取最需要注意的（不在了＞沒有動靜＞有動靜＞伺服器＞看不出來）</summary>
    public static int Severity(BackgroundHealthState state) => state switch
    {
        BackgroundHealthState.Gone => 4,
        BackgroundHealthState.Quiet => 3,
        BackgroundHealthState.Active => 2,
        BackgroundHealthState.Server => 1,
        BackgroundHealthState.Unknown => 0,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>
    /// 標頭 <c>background.tasks[].health</c>（docs/web-protocol.md）：<c>{state, since, ports?, pid?}</c>。只放狀態變了才會變的欄位
    /// （每次取樣都變的「最後有動靜的時間」不放：標頭不必每分鐘重送；「詳細」的 <see cref="DetailView"/> 才有）。看不出來的回 null
    /// </summary>
    public static JObject? View(WorkHealth? health)
    {
        if (health == null || StateName(health.State) is not { } state)
            return null;
        var view = new JObject
        {
            ["state"] = state,
            ["since"] = ProtocolValues.ToUnixMs(health.Since),
        };
        if (health.Ports.Count > 0)
            view["ports"] = new JArray(health.Ports.Take(MaxPorts));
        if (health.Root is { } root)
            view["pid"] = root.Pid;
        return view;
    }

    /// <summary>「詳細」的 health：<see cref="View"/> 再加 <c>activeAt</c>（最後有動靜的時間）、<c>procs</c>（還在跑的程序數）、<c>program</c>（根程序的名稱）</summary>
    public static JObject? DetailView(WorkHealth? health)
    {
        if (View(health) is not { } view)
            return null;
        if (health!.ActiveAt is { } at)
            view["activeAt"] = ProtocolValues.ToUnixMs(at);
        if (health.State != BackgroundHealthState.Gone)
            view["procs"] = health.Members.Count;
        if (!string.IsNullOrEmpty(health.RootName))
            view["program"] = health.RootName;
        return view;
    }

    /// <summary>
    /// 把健康狀態加進標頭的 background（BackgroundWorkRules.View 組好的）：<paramref name="byKey"/> 是 tasks[].key → 那個說明的背景工作裡
    /// 最需要注意的那一個的狀態。沒有狀態的那幾列不動；換帳戶時留在原帳戶的程序裡跑的（帶 carried）不是目前的會話的，不標
    /// </summary>
    public static void Mark(JObject? background, IReadOnlyDictionary<string, WorkHealth> byKey)
    {
        ArgumentNullException.ThrowIfNull(byKey);
        if (background?["tasks"] is not JArray tasks || byKey.Count == 0)
            return;
        foreach (var task in tasks.OfType<JObject>())
        {
            if (task["carried"] is { Type: not JTokenType.Null })
                continue;
            if (task.Value<string>("key") is { } key && byKey.TryGetValue(key, out var health) && View(health) is { } view)
                task["health"] = view;
        }
    }

    /// <summary>同一個 key 的幾個背景工作裡最需要注意的那一個（<see cref="Severity"/>）</summary>
    public static WorkHealth? Worst(IEnumerable<WorkHealth?> healths)
    {
        ArgumentNullException.ThrowIfNull(healths);
        WorkHealth? worst = null;
        foreach (var health in healths)
        {
            if (health != null && (worst == null || Severity(health.State) > Severity(worst.State)))
                worst = health;
        }
        return worst;
    }
}
