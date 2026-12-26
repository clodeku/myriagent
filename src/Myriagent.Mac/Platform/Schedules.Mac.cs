using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;
using Myriagent.Core;

namespace Myriagent.Schedules;

/// <summary>
/// 排程頁在 Mac 上讀的是這個使用者的 launchd 工作（~/Library/LaunchAgents 的 plist；Windows 的對應是 TaskSchedulerReader）。
/// 立即執行、停止、啟用、停用經 launchctl。launchd 不記上次執行的時間，只有最後的結束碼
/// </summary>
internal sealed class LaunchdReader(IReadOnlyList<string>? workRoots = null) : IScheduleReader
{
    private static string AgentsDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");

    private static string Domain => "gui/" + Myriagent.Platform.MacProcess.CurrentUser;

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
                    var paths = definition.Actions.SelectMany(a => new[] { a.WorkingDirectory }.Concat(LaunchdRules.PathsIn(a.Command, a.Arguments))).OfType<string>();
                    tasks.Add(new ScheduledTaskInfo("\\" + label, xml, definition, null,
                        !enabled ? ScheduledTaskState.Disabled : status.Pid > 0 ? ScheduledTaskState.Running : known ? ScheduledTaskState.Ready : ScheduledTaskState.Unknown,
                        enabled, null, known ? status.LastExit : 0, null, 0, paths.Select(p => RepoRootOf(p, repos)).FirstOrDefault(r => r != null)));
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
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
        var file = Path.Combine(AgentsDirectory, label + ".plist");
        // enable／disable 只記下次登入的狀態：現在就載入或卸下，按了才馬上有作用
        try
        {
            if (enabled && File.Exists(file))
                Run("bootstrap", Domain, file);
            else if (!enabled)
                Run("bootout", $"{Domain}/{label}");
        }
        catch (InvalidOperationException ex)
        {
            Log.Info($"launchctl：{ex.Message}");   // 已經載入、或本來就沒載入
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

/// <summary>launchd 的純函式規則：plist → 排程頁的定義、launchctl 的輸出</summary>
internal static class LaunchdRules
{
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
            triggers.Add(Calendar(item));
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

    /// <summary>StartCalendarInterval 的一筆：沒寫的欄位是「每一個」</summary>
    private static ScheduleTrigger Calendar(Dictionary<string, object?> o)
    {
        int? Get(string key) => o.GetValueOrDefault(key) is long v ? (int)v : null;
        var today = DateTime.Today;
        var hour = Get("Hour");
        var start = today.AddHours(hour ?? 0).AddMinutes(Get("Minute") ?? 0);
        var repeat = hour == null ? TimeSpan.FromHours(1) : (TimeSpan?)null;
        if (Get("Weekday") is { } weekday)
            return new ScheduleTrigger { Kind = ScheduleTriggerKind.Weekly, Start = start, DaysOfWeek = [(DayOfWeek)(weekday % 7)], RepeatInterval = repeat };
        if (Get("Day") is { } day)
            return new ScheduleTrigger { Kind = ScheduleTriggerKind.Monthly, Start = start, DaysOfMonth = [day], Months = Get("Month") is { } m ? [m] : Enumerable.Range(1, 12).ToList(), RepeatInterval = repeat };
        return new ScheduleTrigger { Kind = ScheduleTriggerKind.Daily, Start = start, RepeatInterval = repeat };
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
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(15000))
        {
            process.Kill();
            throw new InvalidOperationException($"{Path.GetFileName(file)} 沒有回應");
        }
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{Path.GetFileName(file)}：{(error.Result.Trim() is { Length: > 0 } e ? e : "結束碼 " + process.ExitCode)}");
    }
}
