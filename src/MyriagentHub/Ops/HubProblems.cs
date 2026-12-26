using System.Globalization;
using System.Net.Mime;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Myriagent.Diagnostics;
using MyriagentHub.Auth;
using MyriagentHub.Hosting;
using MyriagentHub.Sync;
using Microsoft.Extensions.Options;

namespace MyriagentHub.Ops;

/// <summary><c>GET /api/v1/problems</c>：保留幾天、有沒有「回報問題」（這份組建知道公開的專案在哪裡才有）</summary>
internal sealed record HubProblemsView(int Days, bool CanReport);

/// <summary>
/// Hub 的使用問題記錄（docs/problem-log.md）：擁有者在版本頁下載。內容從伺服器自己的記錄（<c>diag\myriagenthub-*.log</c> 的警告、錯誤，
/// 含網頁版與電腦回報的）與更新程式的記錄（<c>安裝資料夾\logs\updater-*.log</c> 的失敗）整理出來：同一個問題合成一筆、
/// 換掉網址、信箱、IP、路徑、電腦與協作人的名稱。只在按下時讀檔、不另外存一份，也不自動送出
/// </summary>
internal sealed class HubProblems
{
    /// <summary>更新程式失敗時，附上失敗之前的幾行</summary>
    private const int UpdaterContextLines = 12;

    /// <summary>細節（呼叫堆疊）先截短再留著：真正的上限在寫進報告時</summary>
    private const int KeepDetail = ProblemLogRules.MaxDetailLength * 2;

    private readonly HubPaths paths;
    private readonly TimeProvider time;
    private readonly IOptions<HubOptions> options;
    private readonly DeviceDirectory devices;
    private readonly CollaboratorDirectory collaborators;
    private readonly SemaphoreSlim reading = new(1, 1);

    public HubProblems(HubPaths paths, TimeProvider time, IOptions<HubOptions> options, DeviceDirectory devices, CollaboratorDirectory collaborators)
    {
        this.paths = paths;
        this.time = time;
        this.options = options;
        this.devices = devices;
        this.collaborators = collaborators;
        UpdaterLogFolders = HubSelfUpdate.StateFileCandidates(AppContext.BaseDirectory).Select(f => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(f)!)!, "logs")).ToList();
        Repository = typeof(HubProblems).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "ReleaseRepository")?.Value is { Length: > 0 } repository ? repository : null;
    }

    /// <summary>更新程式的記錄可能在哪裡（測試換掉）</summary>
    internal IReadOnlyList<string> UpdaterLogFolders { get; set; }

    /// <summary>公開的 GitHub 專案（建置時的 <c>-p:ReleaseRepository</c>）；自己建置的是 null，沒有「回報問題」（測試換掉）</summary>
    internal string? Repository { get; set; }

    public HubProblemsView View => new(Math.Max(1, options.Value.FileLog.RetainDays), Repository is not null);

    /// <summary>下載的文字檔</summary>
    public async Task<(string FileName, byte[] Content)> ReportAsync(CancellationToken cancellationToken)
    {
        var now = time.GetLocalNow();
        var groups = await ReadAsync(cancellationToken);
        var text = ProblemLogRules.Report("Myriagent Hub 使用問題記錄", Environment(), groups, now, Redactor());
        return ($"MyriagentHub-問題記錄-{now:yyyyMMdd-HHmmss}.txt", [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)]);
    }

    /// <summary>GitHub 新議題的網址（內容先填好，擁有者看過才自己送出）；沒有公開的專案回 null</summary>
    public async Task<string?> IssueUrlAsync(CancellationToken cancellationToken) =>
        Repository is not { } repository ? null
            : ProblemLogRules.IssueUrl(repository, Environment(), await ReadAsync(cancellationToken), Redactor(), "完整的記錄：在 Hub 的「版本」頁按「下載問題記錄」，把那個檔拖進來。");

    internal async Task<IReadOnlyList<ProblemGroup>> ReadAsync(CancellationToken cancellationToken)
    {
        // 記錄檔可能有好幾百 MB：同時只讀一份，不佔請求的執行緒
        await reading.WaitAsync(cancellationToken);
        try
        {
            var since = time.GetLocalNow().AddDays(-View.Days);
            return await Task.Run(() => ProblemLogRules.Group(ServerLog(cancellationToken).Concat(UpdaterLog()).Where(e => e.At >= since)), cancellationToken);
        }
        finally
        {
            reading.Release();
        }
    }

    private IEnumerable<ProblemEntry> ServerLog(CancellationToken cancellationToken)
    {
        foreach (var file in Files(paths.DiagDir, "myriagenthub-*.log"))
        {
            foreach (var line in Lines(file))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ParseServerLine(line) is { } entry)
                    yield return entry;
            }
        }
    }

    /// <summary>伺服器記錄的一行；警告以下的、讀不懂的回 null</summary>
    internal static ProblemEntry? ParseServerLine(string line)
    {
        // 絕大多數的行是一般訊息：先看等級，不必每一行都解析
        var kind = line.Contains("\"l\":\"Warning\"", StringComparison.Ordinal) ? ProblemKinds.Warning
            : line.Contains("\"l\":\"Error\"", StringComparison.Ordinal) ? ProblemKinds.Error
            : line.Contains("\"l\":\"Critical\"", StringComparison.Ordinal) ? ProblemKinds.Crash : null;
        if (kind is null)
            return null;
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "m") is not { Length: > 0 } message
                || !DateTimeOffset.TryParse(Text(root, "t"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                return null;
            var category = Text(root, "c") is { Length: > 0 } c ? c[(c.LastIndexOf('.') + 1)..] + "：" : string.Empty;
            var detail = Text(root, "x");
            return new ProblemEntry(at.ToLocalTime(), Text(root, "v") ?? string.Empty, kind, ProblemLogRules.Clean(category + message, ProblemLogRules.MaxMessageLength),
                detail is null ? null : ProblemLogRules.Clean(detail, KeepDetail, multiline: true));
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement json, string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>更新程式的記錄（一行「yyyy-MM-dd HH:mm:ss 內容」）：只取失敗的那一次（<c>@done fail 原因</c>），細節是之前的幾行</summary>
    private IEnumerable<ProblemEntry> UpdaterLog()
    {
        foreach (var file in UpdaterLogFolders.SelectMany(f => Files(f, "updater-*.log")))
        {
            Queue<string> before = new();
            foreach (var line in Lines(file))
            {
                if (line.Length < 21 || !DateTime.TryParseExact(line[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at))
                    continue;
                var text = line[20..];
                if (text.StartsWith("@done ", StringComparison.Ordinal))
                {
                    if (text.StartsWith("@done fail ", StringComparison.Ordinal))
                        yield return new ProblemEntry(new DateTimeOffset(at), string.Empty, ProblemKinds.Error, ProblemLogRules.Clean("更新程式：" + text["@done fail ".Length..], ProblemLogRules.MaxMessageLength),
                            before.Count == 0 ? null : ProblemLogRules.Clean(string.Join('\n', before), KeepDetail, multiline: true));
                    before.Clear();
                    continue;
                }

                before.Enqueue(text);
                while (before.Count > UpdaterContextLines)
                    before.Dequeue();
            }
        }
    }

    private static List<string> Files(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, pattern).Order(StringComparer.Ordinal)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>一行一行讀正在寫的檔；讀到一半讀不下去就到那裡為止</summary>
    private static IEnumerable<string> Lines(string file)
    {
        StreamReader reader;
        try
        {
            reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024), Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        using (reader)
        {
            while (true)
            {
                string? line;
                try
                {
                    line = reader.ReadLine();
                }
                catch (IOException)
                {
                    yield break;
                }

                if (line is null)
                    yield break;
                yield return line;
            }
        }
    }

    private ProblemRedactor Redactor()
    {
        var install = AppContext.BaseDirectory;
        return new ProblemRedactor(
        [
            (paths.Root, ProblemRedactor.DataMark),
            (paths.BlobsDir, ProblemRedactor.DataMark),
            (install, ProblemRedactor.ProgramMark),
            (Path.GetTempPath(), ProblemRedactor.TempMark),
            (System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ProblemRedactor.HomeMark),
        ],
        [
            System.Environment.MachineName, System.Environment.UserName, options.Value.ServerDomain,
            Uri.TryCreate(HostingRules.PublicOrigin(options.Value), UriKind.Absolute, out var origin) ? origin.Host : null,
            .. devices.Listed.Select(d => d.Name),
            .. collaborators.List().SelectMany(c => new[] { c.UserName, c.DisplayName }),
        ]);
    }

    private IReadOnlyList<(string Name, string Value)> Environment() =>
    [
        ("版本", $"Hub {BuildInfo.Current.Version}（{BuildInfo.Current.Build}）"),
        ("系統", $"{RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）"),
        ("執行環境", RuntimeInformation.FrameworkDescription),
        ("處理器與記憶體", $"{System.Environment.ProcessorCount} 個執行緒、{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024 / 1024:0} GB"),
        ("已配對的電腦", $"{devices.Listed.Count(d => !d.Revoked)} 台"),
        ("範圍", $"最近 {View.Days} 天"),
    ];
}

internal static class HubProblemsEndpoints
{
    /// <summary>擁有者才能用（掛在擁有者的群組底下）。只讀，不寫稽核</summary>
    public static void MapHubProblems(this IEndpointRouteBuilder owner)
    {
        owner.MapGet("/problems", (HubProblems problems) => Results.Ok(problems.View));
        owner.MapGet("/problems/report", async (HubProblems problems, HttpContext http) =>
        {
            var (fileName, content) = await problems.ReportAsync(http.RequestAborted);
            return Results.File(content, MediaTypeNames.Text.Plain + "; charset=utf-8", fileName);
        });
        // 版本頁的「回報問題」是一般的連結：在新分頁轉到 GitHub 的新議題
        owner.MapGet("/problems/issue", async (HubProblems problems, HttpContext http) =>
            await problems.IssueUrlAsync(http.RequestAborted) is { } url ? Results.Redirect(url) : AuthEndpoints.Error(StatusCodes.Status404NotFound, "not_found"));
    }
}
