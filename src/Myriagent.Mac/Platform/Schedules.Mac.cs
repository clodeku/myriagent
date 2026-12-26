using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;
using Myriagent.Core;

namespace Myriagent.Schedules;

/// <summary>
/// 排程頁在 Mac 上讀的是這個使用者的 launchd 工作（~/Library/LaunchAgents 的 plist；Windows 的對應是 TaskSchedulerReader）。
/// 立即執行、停止、啟用、停用經 launchctl。launchd 不記上次執行的時間，只有載入之後跑過幾次與最後的結束碼：
/// 這裡記著每個工作上次看到的次數，變了就以這次讀取的時間當成執行時間（<see cref="LaunchdRunTracker"/>）
/// </summary>
internal sealed class LaunchdReader(IReadOnlyList<string>? workRoots = null) : IScheduleReader
{
    private static string AgentsDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");

    private static string Domain => "gui/" + Myriagent.Platform.MacProcess.CurrentUser;

    private readonly LaunchdRunTracker runs = new();

    public ScheduleScan Scan(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var environment = new ScheduleEnvironment(Environment.UserName, HostName.Value, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), workRoots)
        {
            PosixHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        var tasks = new List<ScheduledTaskInfo>();
        try
        {
            if (!Directory.Exists(AgentsDirectory))
                return new ScheduleScan(DateTime.Now, tasks, null, clock.ElapsedMilliseconds, environment);
            var loaded = LaunchdRules.ParseList(Run("list"));
            var disabled = LaunchdRules.ParseDisabled(Run("print-disabled", Domain));
            var repos = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(AgentsDirectory, "*.plist").Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var label = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var xml = PlistXml(file);
                    var plist = LaunchdRules.ParsePlist(xml);
                    label = plist.TryGetValue("Label", out var l) && l is string { Length: > 0 } name ? name : label;
                    var definition = LaunchdRules.ToDefinition(plist);
                    var enabled = !disabled.GetValueOrDefault(label, plist.TryGetValue("Disabled", out var d) && d is true);
                    var known = loaded.TryGetValue(label, out var status);
                    var seen = runs.Observe(label, known ? LaunchdRules.ParseService(TryRun("print", $"{Domain}/{label}")) : null, status.Pid > 0, DateTime.Now);
                    var paths = definition.Actions.SelectMany(a => new[] { a.WorkingDirectory }.Concat(LaunchdRules.PathsIn(a.Command, a.Arguments))).OfType<string>();
                    tasks.Add(new ScheduledTaskInfo("\\" + label, xml, definition, null,
                        !enabled ? ScheduledTaskState.Disabled : status.Pid > 0 ? ScheduledTaskState.Running : known ? ScheduledTaskState.Ready : ScheduledTaskState.Unknown,
                        enabled, seen.LastRun, status.Pid > 0 ? ScheduleResultRules.Running : known ? LaunchdRules.ResultOf(status.LastExit) : 0,
                        enabled && known ? LaunchdRules.NextRun(definition, DateTime.Now) : null, 0,
                        paths.Select(p => RepoRootOf(p, repos)).FirstOrDefault(r => r != null)) { Ran = seen.Ran });
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or InvalidDataException or FormatException or InvalidOperationException)
                {
                    tasks.Add(new ScheduledTaskInfo("\\" + label, null, null, ex.Message, ScheduledTaskState.Unknown, true, null, 0, null, 0, null));
                }
            }
            return new ScheduleScan(DateTime.Now, tasks, null, clock.ElapsedMilliseconds, environment);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new ScheduleScan(DateTime.Now, tasks, ex.Message, clock.ElapsedMilliseconds, environment);
        }
    }

    void IScheduleReader.Run(string path) => Run("kickstart", $"{Domain}/{path.TrimStart('\\')}");

    public void Stop(string path) => Run("kill", "SIGTERM", $"{Domain}/{path.TrimStart('\\')}");

    public void SetEnabled(string path, bool enabled)
    {
        var label = path.TrimStart('\\');
        Run(enabled ? "enable" : "disable", $"{Domain}/{label}");
        // enable／disable 只記下次登入的狀態：現在就載入或卸下，按了才馬上有作用
        try
        {
            if (!enabled)
                Run("bootout", $"{Domain}/{label}");
            else if (FileOf(label) is { } file)
                Run("bootstrap", Domain, file);
        }
        catch (InvalidOperationException ex)
        {
            // 已經載入、或本來就沒載入的也會回錯誤：狀態已經是要的那樣就沒事，不是的話要說出來
            if ((TryRun("print", $"{Domain}/{label}") != null) != enabled)
                throw;
            Log.Info($"launchctl：{ex.Message}");
        }
    }

    /// <summary>這個工作的 plist：檔名通常就是名稱，不是的話逐一看內容（名稱以檔裡的 Label 為準）</summary>
    private static string? FileOf(string label)
    {
        var same = Path.Combine(AgentsDirectory, label + ".plist");
        return File.Exists(same) && LabelOf(same) == label ? same
            : Directory.Exists(AgentsDirectory) ? Directory.EnumerateFiles(AgentsDirectory, "*.plist").FirstOrDefault(f => LabelOf(f) == label) : null;
    }

    private static string? LabelOf(string file)
    {
        try
        {
            return LaunchdRules.ParsePlist(PlistXml(file)).GetValueOrDefault("Label") as string ?? Path.GetFileNameWithoutExtension(file);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or InvalidDataException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>同 <see cref="Run(string[])"/>，失敗回 null（那個工作沒有載入）</summary>
    private static string? TryRun(params string[] arguments)
    {
        try
        {
            return Run(arguments);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string Run(params string[] arguments) => MacTool.Run("/bin/launchctl", arguments);

    private static string PlistXml(string file)
    {
        var text = File.ReadAllText(file);
        return text.StartsWith("bplist", StringComparison.Ordinal) ? MacTool.Run("/usr/bin/plutil", "-convert", "xml1", "-o", "-", file) : text;
    }

    internal static string? RepoRootOf(string path, Dictionary<string, string?> cache)
    {
        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        var visited = new List<string>();
        string? root = null;
        while (!string.IsNullOrEmpty(dir) && dir.Length > 1)
        {
            if (cache.TryGetValue(dir, out root))
                break;
            visited.Add(dir);
            var git = Path.Combine(dir, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                root = dir;
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }
        foreach (var v in visited)
            cache[v] = root;
        return root;
    }
}

/// <summary>launchctl print 一個工作：載入之後開始過幾次、有沒有結束過</summary>
internal readonly record struct LaunchdService(int Runs, bool Exited);

/// <summary>
/// 從「載入之後開始過幾次」推出上次執行的時間：第一次看到只記次數（跑過但不知道什麼時候），之後次數變了就是兩次讀取之間執行過。
/// 重新載入的工作次數從頭算，所以比的是「不一樣」不是「變多」
/// </summary>
internal sealed class LaunchdRunTracker
{
    private readonly Dictionary<string, (int Runs, DateTime? At)> last = new(StringComparer.Ordinal);

    public (DateTime? LastRun, bool Ran) Observe(string label, LaunchdService? service, bool running, DateTime now)
    {
        if (service is not { } s)
        {
            // 沒有載入：之後載入的次數從 0 開始
            last[label] = (0, last.TryGetValue(label, out var gone) ? gone.At : null);
            return (last[label].At, last[label].At != null);
        }
        var known = last.TryGetValue(label, out var before);
        var at = known && s.Runs > 0 && s.Runs != before.Runs ? now : before.At;
        last[label] = (s.Runs, at);
        return (at, at != null || s.Exited || running);
    }
}

/// <summary>launchd 的純函式規則：plist → 排程頁的定義、launchctl 的輸出</summary>
internal static class LaunchdRules
{
    /// <summary>launchctl print 的輸出（沒有載入時是 null）：第一層的 runs 與 last exit code（沒結束過是「(never exited)」）</summary>
    public static LaunchdService? ParseService(string? text)
    {
        if (text == null)
            return null;
        int runs = 0;
        var exited = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("\truns = ", StringComparison.Ordinal))
                _ = int.TryParse(line.AsSpan(8), System.Globalization.CultureInfo.InvariantCulture, out runs);
            else if (line.StartsWith("\tlast exit code = ", StringComparison.Ordinal))
                exited = !line.Contains("never exited", StringComparison.Ordinal);
        }
        return new LaunchdService(runs, exited);
    }

    /// <summary>
    /// launchctl list 的狀態 → 排程頁的結果：負數是被哪個訊號結束的。要求停下的那幾種是「被停止」，其他（當掉）照殼層的寫法 128＋訊號
    /// </summary>
    public static int ResultOf(int status) => status switch
    {
        >= 0 => status,
        -1 or -2 or -9 or -15 => ScheduleResultRules.Terminated,
        > -128 => 128 - status,
        _ => status,
    };

    public static Dictionary<string, object?> ParsePlist(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var root = XDocument.Load(reader).Root?.Elements().FirstOrDefault();
        return Value(root) as Dictionary<string, object?> ?? throw new InvalidDataException("不是字典格式的 plist");
    }

    private static object? Value(XElement? e)
    {
        switch (e?.Name.LocalName)
        {
            case "string" or "date" or "data":
                return e.Value;
            case "integer":
                return long.Parse(e.Value, System.Globalization.CultureInfo.InvariantCulture);
            case "real":
                return double.Parse(e.Value, System.Globalization.CultureInfo.InvariantCulture);
            case "true":
                return true;
            case "false":
                return false;
            case "array":
                return e.Elements().Select(Value).ToList();
            case "dict":
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                var children = e.Elements().ToList();
                for (var i = 0; i + 1 < children.Count; i += 2)
                    result[children[i].Value] = Value(children[i + 1]);
                return result;
            default:
                return null;
        }
    }

    public static ScheduleDefinition ToDefinition(Dictionary<string, object?> plist)
    {
        var arguments = (plist.GetValueOrDefault("ProgramArguments") as List<object?> ?? []).OfType<string>().ToList();
        var program = plist.GetValueOrDefault("Program") as string ?? arguments.FirstOrDefault();
        var rest = string.Join(' ', arguments.Skip(1).Select(a => a.Any(char.IsWhiteSpace) ? $"\"{a}\"" : a));
        var triggers = new List<ScheduleTrigger>();
        if (plist.GetValueOrDefault("StartInterval") is long seconds and > 0)
            triggers.Add(new ScheduleTrigger { Kind = ScheduleTriggerKind.Once, RepeatInterval = TimeSpan.FromSeconds(seconds) });
        foreach (var item in plist.GetValueOrDefault("StartCalendarInterval") switch
                 {
                     Dictionary<string, object?> one => [one],
                     List<object?> many => many.OfType<Dictionary<string, object?>>().ToList(),
                     _ => new List<Dictionary<string, object?>>(),
                 })
            triggers.AddRange(Calendar(item));
        if (plist.GetValueOrDefault("RunAtLoad") is true || plist.GetValueOrDefault("KeepAlive") is true or Dictionary<string, object?>)
            triggers.Add(new ScheduleTrigger { Kind = ScheduleTriggerKind.Logon });
        return new ScheduleDefinition
        {
            Actions = program == null ? [] : [new ScheduleAction("Exec", program, rest, plist.GetValueOrDefault("WorkingDirectory") as string)],
            Triggers = triggers,
            Enabled = plist.GetValueOrDefault("Disabled") is not true,
            RunAs = plist.GetValueOrDefault("UserName") as string,
        };
    }

    /// <summary>
    /// 下次執行：launchd 不說，從 StartCalendarInterval 推算（一年內）。每隔幾秒一次的（StartInterval）從載入時起算、不知道基準，不猜
    /// </summary>
    public static DateTime? NextRun(ScheduleDefinition definition, DateTime now)
    {
        foreach (var days in (int[])[1, 32, 366])
            if (ScheduleTriggerRules.Occurrences(definition.Triggers, now, now.AddDays(days), 1) is [var next, ..])
                return next;
        return null;
    }

    /// <summary>StartCalendarInterval 的一筆：沒寫的欄位是「每一個」（只寫 Hour 的那一小時每分鐘都跑）；Day 與 Weekday 都寫的是任一個符合就跑</summary>
    private static IEnumerable<ScheduleTrigger> Calendar(Dictionary<string, object?> o)
    {
        int? Get(string key) => o.GetValueOrDefault(key) is long v ? (int)v : null;
        var today = DateTime.Today;
        var hour = Get("Hour");
        var minute = Get("Minute");
        var start = today.AddHours(hour ?? 0).AddMinutes(minute ?? 0);
        var repeat = minute == null ? TimeSpan.FromMinutes(1) : hour == null ? TimeSpan.FromHours(1) : (TimeSpan?)null;
        var duration = minute == null && hour != null ? TimeSpan.FromHours(1) : (TimeSpan?)null;
        var (weekday, day) = (Get("Weekday"), Get("Day"));
        if (weekday is { } w)
            yield return new ScheduleTrigger { Kind = ScheduleTriggerKind.Weekly, Start = start, DaysOfWeek = [(DayOfWeek)(w % 7)], RepeatInterval = repeat, RepeatDuration = duration };
        if (day is { } d)
            yield return new ScheduleTrigger { Kind = ScheduleTriggerKind.Monthly, Start = start, DaysOfMonth = [d], Months = Get("Month") is { } m ? [m] : Enumerable.Range(1, 12).ToList(), RepeatInterval = repeat, RepeatDuration = duration };
        if (weekday == null && day == null)
            yield return new ScheduleTrigger { Kind = ScheduleTriggerKind.Daily, Start = start, RepeatInterval = repeat, RepeatDuration = duration };
    }

    /// <summary>launchctl list：PID、最後的結束碼、名稱（以 tab 分隔）</summary>
    public static Dictionary<string, (int Pid, int LastExit)> ParseList(string text)
    {
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n').Skip(1))
        {
            var parts = line.Split('\t');
            if (parts.Length == 3)
                result[parts[2].Trim()] = (int.TryParse(parts[0], out var pid) ? pid : 0, int.TryParse(parts[1], out var exit) ? exit : 0);
        }
        return result;
    }

    /// <summary>launchctl print-disabled：每行 "名稱" => disabled／enabled（舊版是 true／false）</summary>
    public static Dictionary<string, bool> ParseDisabled(string text)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split("=>");
            if (parts.Length == 2)
                result[parts[0].Trim().Trim('"')] = parts[1].Trim().TrimEnd(',') is "disabled" or "true";
        }
        return result;
    }

    public static IEnumerable<string> PathsIn(string? command, string? arguments)
    {
        if (command is { Length: > 1 } && command[0] == '/')
            yield return command;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(arguments ?? string.Empty, "\"(/[^\"]+)\"|(?<=^|\\s)(/[^\\s\"']+)"))
            yield return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }
}

/// <summary>執行系統內建的小工具並取輸出（背景執行緒）；結束碼不是 0 丟例外（訊息給使用者看）</summary>
internal static class MacTool
{
    public static string Run(string file, params string[] arguments)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"開不了 {file}");
        // 兩條都不擋著讀：卡住的工具讀不到結尾，要靠時限結束它
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(15000) || !Task.WaitAll([output, error], 5000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            throw new InvalidOperationException($"{Path.GetFileName(file)} 沒有回應");
        }
        return process.ExitCode == 0 ? output.Result : throw new InvalidOperationException($"{Path.GetFileName(file)}：{(error.Result.Trim() is { Length: > 0 } e ? e : "結束碼 " + process.ExitCode)}");
    }
}
