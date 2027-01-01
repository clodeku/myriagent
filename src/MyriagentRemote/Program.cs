using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyriagentRemote;

/// <summary>
/// myriagent-remote：在其他已配對的電腦執行主控台指令（docs/sync-protocol.md 14.11；2026-10-25 擁有者要求）。只能在 Clode Myriagent 的對話裡執行：
/// 對話的 CLI 從環境變數拿到這台 app 的本機管道（MYRIAGENT_REMOTE_PIPE）、這個對話的權杖（MYRIAGENT_REMOTE_TOKEN）與對話 id（MYRIAGENT_AGENT_CONVERSATION）。
/// 那台的輸出照樣寫到標準輸出／錯誤，結束碼對齊那台的程式（另見 <see cref="ExitCodes"/>）
/// </summary>
internal static class Program
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static int Main(string[] args)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };
        var stderr = new StreamWriter(Console.OpenStandardError(), Utf8) { AutoFlush = true };
        var parsed = CliArgs.Parse(args);
        if (parsed.Help)
        {
            stdout.Write(CliArgs.Usage);
            return 0;
        }

        if (parsed.Error is { } usage)
        {
            stderr.WriteLine("myriagent-remote：" + usage);
            stderr.WriteLine("用法見 myriagent-remote --help");
            return ExitCodes.Usage;
        }

        if (parsed.ReadStdin)
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Utf8);
            parsed = parsed with { Command = input.ReadToEnd().TrimEnd('\r', '\n') };
            if (string.IsNullOrWhiteSpace(parsed.Command))
            {
                stderr.WriteLine(parsed.Op == CliArgs.OpSend ? "myriagent-remote：--stdin 讀到的訊息是空的" : "myriagent-remote：--stdin 讀到的指令是空的");
                return ExitCodes.Usage;
            }
        }

        var pipe = Environment.GetEnvironmentVariable("MYRIAGENT_REMOTE_PIPE");
        var token = Environment.GetEnvironmentVariable("MYRIAGENT_REMOTE_TOKEN");
        var conversation = Environment.GetEnvironmentVariable("MYRIAGENT_AGENT_CONVERSATION");
        if (string.IsNullOrEmpty(pipe) || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(conversation))
        {
            stderr.WriteLine("myriagent-remote：只能在 Clode Myriagent 的對話裡執行（找不到 MYRIAGENT_REMOTE_PIPE、MYRIAGENT_REMOTE_TOKEN 或 MYRIAGENT_AGENT_CONVERSATION；"
                             + "app 剛更新或剛配對時，讓對話重新開始一輪再試）");
            return ExitCodes.NotSent;
        }

        var connection = PipeConnection.TryOpen(pipe, 5000, out var problem);
        if (connection is null)
        {
            stderr.WriteLine($"myriagent-remote：連不上這台的 Clode Myriagent（{problem}）；app 要開著，而且是在它的對話裡執行");
            return ExitCodes.NotSent;
        }

        if (!TrySendRequest(connection.Writer, CliArgs.Request(parsed, conversation, token), stderr))
            return ExitCodes.NotSent;

        var cancelSent = false;
        var cancelled = false;
        Console.CancelKeyPress += (_, e) =>
        {
            // 第一次 Ctrl+C：請那台停止、等結束碼；第二次直接結束
            if (cancelSent || parsed.Op != CliArgs.OpRun)
                return;
            e.Cancel = true;
            cancelSent = true;
            cancelled = true;
            stderr.WriteLine("[myriagent-remote] 已要求那台停止，等它結束…");
            SendCancel(connection);
        };

        var printer = new ReplyPrinter(stdout, stderr, parsed.Json);
        while (true)
        {
            if (ReadReplies(connection.Reader, printer) is { } exit)
                return cancelled && exit == ExitCodes.Cancelled ? ExitCodes.Cancelled : exit;
            if (parsed.Op == CliArgs.OpList && printer.Listed)
                return 0;
            if (parsed.Op != CliArgs.OpRun || printer.CommandId is not { } commandId)
                break;

            // 指令已經送到那台、還沒結束：這台的 app 正在換版，等新版起來接著收（那台的指令照跑）
            stderr.WriteLine("[myriagent-remote] 這台的 Clode Myriagent 正在重新啟動，等它回來接著收輸出…");
            connection.Dispose();
            var (next, failure) = Reattach(pipe, () => CliArgs.AttachRequest(commandId, printer.NextSeq, parsed.TimeoutSeconds, conversation, token), ReattachLimit, ReattachInterval);
            if (next is null)
            {
                stderr.WriteLine($"[myriagent-remote] 接不回這台的 Clode Myriagent（{failure}），不知道指令有沒有執行完");
                return ExitCodes.Unknown;
            }

            connection = next;
            stderr.WriteLine("[myriagent-remote] 已接回，繼續");
            if (cancelSent)
                SendCancel(connection);
        }

        stderr.WriteLine("[myriagent-remote] 和這台的 Clode Myriagent 的連線中斷，不知道指令有沒有執行完");
        return ExitCodes.Unknown;
    }

    /// <summary>app 重新啟動時最多等多久（換版平常十幾秒到一分鐘）</summary>
    private static readonly TimeSpan ReattachLimit = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan ReattachInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>一行一行印到最後一行：回結束碼；連線先斷了回 null</summary>
    private static int? ReadReplies(TextReader reader, ReplyPrinter printer)
    {
        try
        {
            while (reader.ReadLine() is { } line)
            {
                if (printer.Handle(line) is { } exit)
                    return exit;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        return null;
    }

    private static void SendCancel(PipeConnection connection)
    {
        try
        {
            connection.Writer.WriteLine("{\"op\":\"cancel\"}");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// 接到重新啟動之後的 app，接著收一個已經送出的 run：連不上、連上又斷的一直試到 <paramref name="limit"/>；app 回錯誤（不認得、權杖對不上）就不再試
    /// </summary>
    internal static (PipeConnection? Connection, string? Failure) Reattach(string pipe, Func<string> request, TimeSpan limit, TimeSpan interval)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var failure = "等太久";
        while (watch.Elapsed < limit)
        {
            Thread.Sleep(interval);
            if (PipeConnection.TryOpen(pipe, 1000, out var problem) is not { } connection)
            {
                failure = problem ?? failure;
                continue;
            }

            string? line;
            try
            {
                connection.Writer.WriteLine(request());
                line = connection.Reader.ReadLine();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                failure = ex.Message;
                line = null;
            }

            if (line is not null && ReplyPrinter.IsAttached(line))
                return (connection, null);
            connection.Dispose();
            if (line is not null)
                return (null, ReplyPrinter.ErrorMessage(line) ?? "回應看不懂");
        }

        return (null, failure);
    }

    /// <summary>
    /// 送出第一行的要求。連上之後、送出之前 app 關掉了管道（換版交棒的那一秒；以前以未處理的 IOException「Pipe is broken」當掉）時
    /// 說明並回 false：要求沒有送到 app，照「沒有送出」回報（<see cref="ExitCodes.NotSent"/>），代理稍後再試就好
    /// </summary>
    internal static bool TrySendRequest(TextWriter writer, string request, TextWriter stderr)
    {
        try
        {
            writer.WriteLine(request);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            stderr.WriteLine($"myriagent-remote：沒有送出，這台的 Clode Myriagent 關掉了連線（{ex.Message}）；app 可能正在重新啟動（例如換版），等幾秒再試");
            return false;
        }
    }
}

/// <summary>和這台的 app 的一條本機管道連線</summary>
internal sealed class PipeConnection : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly NamedPipeClientStream client;

    private PipeConnection(NamedPipeClientStream client)
    {
        this.client = client;
        Reader = new StreamReader(client, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Writer = new StreamWriter(client, Utf8, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    }

    public StreamReader Reader { get; }

    public StreamWriter Writer { get; }

    public static PipeConnection? TryOpen(string pipe, int timeoutMs, out string? problem)
    {
        var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            client.Connect(timeoutMs);
            problem = null;
            return new PipeConnection(client);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            client.Dispose();
            problem = ex.Message;
            return null;
        }
    }

    public void Dispose() => client.Dispose();
}

/// <summary>myriagent-remote 的結束碼：正常結束時是那台程式的結束碼，其他照下面（同 GNU timeout、docker run 的慣例）</summary>
internal static class ExitCodes
{
    /// <summary>參數不對</summary>
    public const int Usage = 2;

    /// <summary>超過 --timeout，那台已停止</summary>
    public const int Timeout = 124;

    /// <summary>沒有送出或被拒絕（不在對話裡、沒配對、那台離線或沒開放、版本太舊…），指令沒有執行</summary>
    public const int NotSent = 125;

    /// <summary>那台的人拒絕了高風險的指令（或時間內沒人同意），沒有執行</summary>
    public const int Denied = 126;

    /// <summary>按了 Ctrl+C（或發起的一方要求停止）</summary>
    public const int Cancelled = 130;

    /// <summary>結果不明（連線中斷、那台的 app 結束、伺服器不再轉送）</summary>
    public const int Unknown = 255;
}

/// <summary>解析後的參數</summary>
internal sealed record CliArgs(string Op, string? Device, string? Shell, string? Cwd, int? TimeoutSeconds, string? Command, bool ReadStdin, bool Json, bool Help, string? Error)
{
    public const string OpList = "list";

    public const string OpRun = "run";

    /// <summary>列出找得到的對話與對話 ID（2026-11-15：對話之間互送訊息）</summary>
    public const string OpConversations = "conversations";

    /// <summary>把訊息送進某台電腦的某個對話（<see cref="Command"/> 是訊息）</summary>
    public const string OpSend = "send";

    /// <summary>send 的對話（對話 ID 或標題）</summary>
    public string? Target { get; init; }

    /// <summary>把這台的檔或資料夾傳到另一台（2026-11-15：代理在電腦之間傳檔案）</summary>
    public const string OpPush = "push";

    /// <summary>把另一台的檔或資料夾傳回這台</summary>
    public const string OpPull = "pull";

    /// <summary>push、pull 的路徑（push 已轉成這台的完整路徑；pull 是那台的路徑）</summary>
    public IReadOnlyList<string>? Paths { get; init; }

    /// <summary>push 是那台的資料夾；pull 是這台的資料夾（已轉成完整路徑，沒給是目前的資料夾）</summary>
    public string? To { get; init; }

    public const string Usage =
        "myriagent-remote：在其他已配對的電腦執行主控台指令（只能在 Clode Myriagent 的對話裡用）\n" +
        "\n" +
        "用法：\n" +
        "  myriagent-remote list [--json]\n" +
        "      列出已配對的電腦：在不在線、能不能在那台執行指令\n" +
        "  myriagent-remote run <電腦> [--shell <殼層>] [--cwd <資料夾>] [--timeout <秒>] [--] <指令…>\n" +
        "  myriagent-remote run <電腦> [選項] --stdin      （指令從標準輸入讀，適合多行的腳本）\n" +
        "      在那台以登入的使用者、一般權限執行，輸出照樣傳回。<電腦> 是名稱、名稱的開頭或 id\n" +
        "      --shell    Windows：powershell（預設，5.1）、cmd；Mac：zsh（預設）、bash；兩邊都有 pwsh（要那台裝了 PowerShell 7）\n" +
        "      --cwd      那台的工作資料夾（預設是那台使用者的家目錄）\n" +
        "      --timeout  上限秒數（預設 600、最多 86400），超過就停止\n" +
        "  myriagent-remote conversations [<電腦>] [--json]\n" +
        "      列出找得到的對話：在哪台電腦、對話 ID（每台電腦都一樣）、狀態、標題；<電腦> 寫「這台」只列這台的\n" +
        "  myriagent-remote send <電腦> <對話> [--] <訊息…>\n" +
        "  myriagent-remote send <電腦> <對話> --stdin     （訊息從標準輸入讀）\n" +
        "      把訊息送進那台電腦的那個對話，交給它的代理（前面會註明是哪台、哪個對話送的，與怎麼回覆）。\n" +
        "      <對話> 是對話 ID 或完整的標題；<電腦> 寫「這台」是這台。那台要開「可以對話」；對話執行中時插進那一輪或排隊\n" +
        "  myriagent-remote push <電腦> <這台的檔案或資料夾…> --to <那台的資料夾>\n" +
        "      把這台的檔案（資料夾連子資料夾一起）傳到那台的資料夾，等那台存好才結束；同名的自動改名、不覆寫\n" +
        "  myriagent-remote pull <電腦> <那台的檔案或資料夾…> [--to <這台的資料夾>]\n" +
        "      把那台的檔案或資料夾傳回這台（預設放在目前的資料夾）。兩者都要那台開「可以操作」、每個檔不超過 1 GB\n" +
        "\n" +
        "高風險的指令（關機、格式化、改系統設定、要系統管理員權限…）要那台電腦的人按同意才會執行；\n" +
        "需要系統管理員的操作，Windows 另外會在那台跳出 UAC、Mac 的 sudo 沒有人能輸入密碼會失敗。那台要在設定頁開啟「允許其他電腦的代理在這台執行指令」。\n" +
        "\n" +
        "結束碼：那台程式的結束碼；124 逾時、125 沒有送出或被拒、126 那台的人拒絕、130 已停止、255 結果不明、2 參數不對\n";

    public static CliArgs Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return Fail("少了 list、run、conversations、send、push 或 pull");
        var first = args[0];
        if (first is "-h" or "--help" or "help" or "/?")
            return new CliArgs(string.Empty, null, null, null, null, null, false, false, true, null);
        if (first == OpList)
        {
            var json = false;
            foreach (var a in args.Skip(1))
            {
                if (a == "--json")
                    json = true;
                else if (a is "-h" or "--help")
                    return new CliArgs(OpList, null, null, null, null, null, false, false, true, null);
                else
                    return Fail($"list 不認得參數 {a}");
            }

            return new CliArgs(OpList, null, null, null, null, null, false, json, false, null);
        }

        if (first == OpConversations)
            return ParseConversations(args);
        if (first == OpSend)
            return ParseSend(args);
        if (first is OpPush or OpPull)
            return ParseFiles(first, args);
        if (first != OpRun)
            return Fail($"不認得的操作 {first}（只有 list、run、conversations、send、push、pull）");

        string? device = null, shell = null, cwd = null;
        int? timeout = null;
        var stdin = false;
        var json2 = false;
        var command = new List<string>();
        var i = 1;
        for (; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--")
            {
                i++;
                break;
            }

            if (device is not null && !a.StartsWith("--", StringComparison.Ordinal))
                break;
            switch (a)
            {
                case "--shell":
                    if (++i >= args.Count)
                        return Fail("--shell 後面要接 powershell、pwsh、cmd（Windows）或 zsh、bash（Mac）");
                    shell = args[i].ToLowerInvariant();
                    if (shell is not ("powershell" or "pwsh" or "cmd" or "zsh" or "bash"))
                        return Fail("--shell 只能是 powershell、pwsh、cmd（Windows）或 zsh、bash（Mac）");
                    break;
                case "--cwd":
                    if (++i >= args.Count)
                        return Fail("--cwd 後面要接資料夾");
                    cwd = args[i];
                    break;
                case "--timeout":
                    if (++i >= args.Count || !int.TryParse(args[i], out var seconds) || seconds is < 1 or > 86_400)
                        return Fail("--timeout 要是 1～86400 秒");
                    timeout = seconds;
                    break;
                case "--stdin":
                    stdin = true;
                    break;
                case "--json":
                    json2 = true;
                    break;
                case "-h":
                case "--help":
                    return new CliArgs(OpRun, null, null, null, null, null, false, false, true, null);
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal))
                        return Fail($"不認得的選項 {a}");
                    device = a;
                    break;
            }
        }

        for (; i < args.Count; i++)
            command.Add(args[i]);
        if (device is null)
            return Fail("少了要執行的電腦（myriagent-remote list 列出已配對的電腦）");
        var text = string.Join(' ', command);
        if (stdin && text.Length > 0)
            return Fail("--stdin 和指令只能擇一");
        if (!stdin && string.IsNullOrWhiteSpace(text))
            return Fail("少了要執行的指令");
        if (text.Length > 8000)
            return Fail("指令超過 8000 字（長的腳本改用 --stdin，或先寫成檔案）");
        return new CliArgs(OpRun, device, shell, cwd, timeout, stdin ? null : text, stdin, json2, false, null);
    }

    private static CliArgs ParseConversations(IReadOnlyList<string> args)
    {
        string? device = null;
        var json = false;
        foreach (var a in args.Skip(1))
        {
            if (a == "--json")
                json = true;
            else if (a is "-h" or "--help")
                return new CliArgs(OpConversations, null, null, null, null, null, false, false, true, null);
            else if (a.StartsWith("--", StringComparison.Ordinal))
                return Fail($"conversations 不認得選項 {a}");
            else if (device is null)
                device = a;
            else
                return Fail($"conversations 只收一台電腦（多了 {a}）");
        }

        return new CliArgs(OpConversations, device, null, null, null, null, false, json, false, null);
    }

    private static CliArgs ParseSend(IReadOnlyList<string> args)
    {
        string? device = null, target = null;
        var stdin = false;
        var json = false;
        var words = new List<string>();
        var i = 1;
        for (; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--")
            {
                i++;
                break;
            }

            if (target is not null && !a.StartsWith("--", StringComparison.Ordinal))
                break;
            switch (a)
            {
                case "--stdin":
                    stdin = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "-h":
                case "--help":
                    return new CliArgs(OpSend, null, null, null, null, null, false, false, true, null);
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal))
                        return Fail($"send 不認得選項 {a}");
                    if (device is null)
                        device = a;
                    else
                        target = a;
                    break;
            }
        }

        for (; i < args.Count; i++)
            words.Add(args[i]);
        if (device is null)
            return Fail("少了要送的電腦（「這台」或 myriagent-remote list 列出的電腦）");
        if (target is null)
            return Fail("少了要送的對話（對話 ID 或標題；myriagent-remote conversations 列出）");
        var text = string.Join(" ", words);
        if (stdin && text.Length > 0)
            return Fail("--stdin 和訊息只能擇一");
        if (!stdin && string.IsNullOrWhiteSpace(text))
            return Fail("少了要送的訊息");
        if (text.Length > 15_000)
            return Fail("訊息超過 15000 字（長的內容先寫成檔案，再告訴對方檔案在哪）");
        return new CliArgs(OpSend, device, null, null, null, stdin ? null : text, stdin, json, false, null) { Target = target };
    }

    private static CliArgs ParseFiles(string op, IReadOnlyList<string> args)
    {
        string? device = null, to = null;
        var json = false;
        var paths = new List<string>();
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--to":
                    if (++i >= args.Count)
                        return Fail("--to 後面要接資料夾");
                    to = args[i];
                    break;
                case "--json":
                    json = true;
                    break;
                case "-h":
                case "--help":
                    return new CliArgs(op, null, null, null, null, null, false, false, true, null);
                case "--":
                    paths.AddRange(args.Skip(i + 1));
                    i = args.Count;
                    break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal))
                        return Fail($"{op} 不認得選項 {a}");
                    if (device is null)
                        device = a;
                    else
                        paths.Add(a);
                    break;
            }
        }

        if (device is null)
            return Fail("少了另一台電腦（myriagent-remote list 列出已配對的電腦）");
        if (paths.Count == 0)
            return Fail(op == OpPush ? "少了要傳的這台的檔案或資料夾" : "少了要傳回來的那台的檔案或資料夾");
        if (paths.Count > 100)
            return Fail("一次最多 100 個路徑");
        if (op == OpPush)
        {
            if (string.IsNullOrWhiteSpace(to))
                return Fail("少了那台要放檔案的資料夾（--to）");
            // 這台的路徑轉成完整路徑（相對於目前的資料夾）
            for (var i = 0; i < paths.Count; i++)
                paths[i] = Path.GetFullPath(paths[i]);
        }
        else
        {
            to = Path.GetFullPath(string.IsNullOrWhiteSpace(to) ? Environment.CurrentDirectory : to);
        }

        return new CliArgs(op, device, null, null, null, null, false, json, false, null) { Paths = paths, To = to };
    }

    /// <summary>送給 app 的第一行</summary>
    public static string Request(CliArgs a, string conversation, string token)
    {
        var o = new JsonObject
        {
            ["v"] = 1,
            ["op"] = a.Op,
            ["conversation"] = conversation,
            ["token"] = token,
        };
        if (a.Op == OpRun)
        {
            o["device"] = a.Device;
            o["command"] = a.Command;
            if (a.Shell is not null)
                o["shell"] = a.Shell;
            if (a.Cwd is not null)
                o["cwd"] = a.Cwd;
            if (a.TimeoutSeconds is { } t)
                o["timeoutSec"] = t;
        }
        else if (a.Op == OpConversations)
        {
            if (a.Device is not null)
                o["device"] = a.Device;
        }
        else if (a.Op == OpSend)
        {
            o["device"] = a.Device;
            o["target"] = a.Target;
            o["command"] = a.Command;
        }
        else if (a.Op is OpPush or OpPull)
        {
            o["device"] = a.Device;
            o["paths"] = new JsonArray((a.Paths ?? []).Select(p => (JsonNode?)JsonValue.Create(p)).ToArray());
            o["to"] = a.To;
        }

        return o.ToJsonString();
    }

    /// <summary>app 重新啟動之後接著收一個已經送出的 run（第一行）：<paramref name="nextSeq"/> 是收過的最後一段加一</summary>
    public static string AttachRequest(string commandId, long nextSeq, int? timeoutSeconds, string conversation, string token)
    {
        var o = new JsonObject
        {
            ["v"] = 1,
            ["op"] = "attach",
            ["conversation"] = conversation,
            ["token"] = token,
            ["commandId"] = commandId,
            ["nextSeq"] = nextSeq,
        };
        if (timeoutSeconds is { } t)
            o["timeoutSec"] = t;
        return o.ToJsonString();
    }

    private static CliArgs Fail(string error) => new(string.Empty, null, null, null, null, null, false, false, false, error);
}

/// <summary>把 app 回的每一行轉成輸出；遇到最後一行時回結束碼</summary>
internal sealed class ReplyPrinter(TextWriter stdout, TextWriter stderr, bool json)
{
    /// <summary>list 已經印出來了</summary>
    public bool Listed { get; private set; }

    /// <summary>run 已經送出時 app 給的 id（app 重新啟動後以它接著收；舊版的 app 沒有給）</summary>
    public string? CommandId { get; private set; }

    /// <summary>下一段的 seq（收過的最後一段加一）</summary>
    public long NextSeq { get; private set; }

    /// <summary>這一行是 attach 成功的回應</summary>
    public static bool IsAttached(string line) => Parse(line) is { } o && Str(o, "t") == "attached";

    /// <summary>這一行是錯誤時的說明；不是錯誤回 null</summary>
    public static string? ErrorMessage(string line) => Parse(line) is { } o && Str(o, "t") == "error" ? Str(o, "message") ?? "失敗" : null;

    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>處理一行；這是最後一行時回 myriagent-remote 的結束碼，否則 null</summary>
    public int? Handle(string line)
    {
        if (Parse(line) is not { } o)
            return null;
        if (o["seq"] is JsonValue s && s.TryGetValue<long>(out var seq) && seq >= NextSeq)
            NextSeq = seq + 1;
        var t = Str(o, "t");
        switch (t)
        {
            case "devices":
                PrintDevices(o);
                Listed = true;
                return 0;
            case "conversations":
                PrintConversations(o);
                Listed = true;
                return 0;
            case "files":
                return PrintFiles(o);
            case "sent":
                if (json)
                    stdout.WriteLine(o.ToJsonString());
                else
                    stdout.WriteLine($"已送到「{Str(o, "device")}」的對話「{Str(o, "title")}」（{Str(o, "conversation")}）"
                                     + (Bool(o, "queued") ? "：它正在執行，會插進這一輪或等這一輪結束" : string.Empty));
                return 0;
            case "accepted":
                CommandId = Str(o, "commandId");
                stderr.WriteLine($"[myriagent-remote] 已送到「{Str(o, "device")}」");
                return null;
            case "status":
                if (Str(o, "text") is { Length: > 0 } status)
                    stderr.WriteLine("[myriagent-remote] " + status);
                return null;
            case "out":
                stdout.Write(Str(o, "text"));
                return null;
            case "err":
                stderr.Write(Str(o, "text"));
                return null;
            case "gap":
                stderr.WriteLine("\n[myriagent-remote] （中間有一段輸出沒收到：連線曾經中斷）");
                return null;
            case "exit":
                return Exit(o);
            case "error":
                stderr.WriteLine("myriagent-remote：" + (Str(o, "message") ?? "失敗"));
                return Str(o, "code") == "unknown" ? ExitCodes.Unknown : ExitCodes.NotSent;
            default:
                return null;
        }
    }

    private int Exit(JsonObject o)
    {
        var code = Str(o, "code");
        var exitCode = o["exitCode"] is JsonValue v && v.TryGetValue<int>(out var c) ? c : (int?)null;
        if (Str(o, "text") is { Length: > 0 } text)
            stderr.WriteLine("[myriagent-remote] " + text);
        return code switch
        {
            null => exitCode ?? ExitCodes.Unknown,
            "timeout" => ExitCodes.Timeout,
            "cancelled" => ExitCodes.Cancelled,
            "denied" => ExitCodes.Denied,
            "failed" => ExitCodes.NotSent,
            _ => ExitCodes.Unknown,
        };
    }

    private void PrintDevices(JsonObject o)
    {
        var devices = o["devices"] as JsonArray ?? [];
        if (json)
        {
            stdout.WriteLine(devices.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return;
        }

        if (o["live"] is JsonValue live && live.TryGetValue<bool>(out var isLive) && !isLive)
            stderr.WriteLine("[myriagent-remote] 注意：這台目前沒有連上伺服器，暫時不能送出");
        if (devices.Count == 0)
        {
            stdout.WriteLine("（還沒有其他已配對的電腦）");
            return;
        }

        foreach (var d in devices.OfType<JsonObject>())
        {
            var name = Str(d, "name") ?? Str(d, "id") ?? "?";
            var machine = Str(d, "machineName") is { Length: > 0 } m && !string.Equals(m, name, StringComparison.OrdinalIgnoreCase) ? $"（{m}）" : string.Empty;
            string state;
            if (Bool(d, "self"))
                state = "這台";
            else if (!Bool(d, "online"))
                state = "離線";
            else if (!Bool(d, "exec"))
                state = "在線，版本太舊（要先更新那台）";
            else if (!Bool(d, "allowExec"))
                state = "在線，沒有開放（要在那台開「允許其他電腦的代理在這台執行指令」）";
            else
                state = "在線，可以執行";
            // 系統影響指令怎麼寫：Mac 預設 zsh，Windows 預設 PowerShell
            stdout.WriteLine($"{name}{machine}\t{state}\t{(Str(d, "platform") == "mac" ? "Mac" : "Windows")}\t{Str(d, "id")}");
        }
    }

    /// <summary>push、pull 的結果：每個檔一行（成功的存在哪裡、失敗的原因）；全部成功回 0、有失敗回 1</summary>
    private int PrintFiles(JsonObject o)
    {
        if (json)
        {
            stdout.WriteLine(o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        else
        {
            foreach (var item in (o["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Str(item, "error") is { Length: > 0 } error)
                    stdout.WriteLine($"失敗：{Str(item, "source")}：{error}");
                else
                    stdout.WriteLine($"完成：{Str(item, "source")} → {Str(item, "saved")}");
            }
        }

        return Bool(o, "ok") ? 0 : 1;
    }

    private void PrintConversations(JsonObject o)
    {
        var items = o["items"] as JsonArray ?? [];
        if (json)
        {
            stdout.WriteLine(items.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return;
        }

        if (o["paired"] is JsonValue paired && paired.TryGetValue<bool>(out var isPaired) && !isPaired)
            stderr.WriteLine("[myriagent-remote] 這台還沒有配對：只列得出這台的對話");
        if (items.Count == 0)
        {
            stdout.WriteLine("（沒有找得到的對話）");
            return;
        }

        stdout.WriteLine("電腦\t對話 ID\t狀態\t標題");
        foreach (var c in items.OfType<JsonObject>())
        {
            var device = (Str(c, "device") ?? "?") + (Bool(c, "self") ? "（這台）" : string.Empty);
            var state = Bool(c, "current") ? "就是這個對話" : Bool(c, "waiting") ? "等使用者回應" : Bool(c, "running") ? "執行中" : "閒置";
            stdout.WriteLine($"{device}\t{Str(c, "id")}\t{state}\t{Str(c, "title")}");
        }
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
