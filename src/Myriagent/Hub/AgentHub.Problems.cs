using Myriagent.Core;
using Myriagent.Diagnostics;
using Myriagent.Update;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

// 使用問題記錄（docs/problem-log.md；web-protocol 的 problems）：設定頁「使用問題記錄」的清單、匯出、回報與清除。
// 記錄本身在 Core/ProblemLog.cs；這裡只補中樞才知道的來源（顯示給使用者的錯誤提示、代理的一輪失敗、使用者的操作）。
// 不自動送出任何東西：匯出是存成檔案、回報是在瀏覽器打開填好內容的 GitHub 新議題，都由使用者自己看過再送。
// 中樞預設沒掛（不記、不回 problems），只有 AppController 以 AttachProblemLog 接上。只在 UI 執行緒
internal sealed partial class AgentHub
{
    /// <summary>設定頁列出最近幾個問題（全部的在匯出的檔案裡）</summary>
    internal const int ProblemsShown = 20;

    private ProblemLog? problemLog;
    private string? problemRepository;

    /// <summary>測試換成暫存資料夾</summary>
    internal string? ProblemExportFolderForTest { get; set; }

    /// <param name="repository">「回報問題」要開到哪個 GitHub 專案（擁有者/名稱）；null 時沒有這個按鈕</param>
    internal void AttachProblemLog(ProblemLog log, string? repository)
    {
        problemLog = log ?? throw new ArgumentNullException(nameof(log));
        problemRepository = repository;
        log.Enabled = settings.ProblemLog;
    }

    private void RecordProblem(string kind, string? message) => problemLog?.Record(kind, message);

    /// <summary>對話裡的錯誤：只記代理的種類與第一行（錯誤訊息的後面可能是工具的輸出）</summary>
    private void RecordTurnProblem(ConversationState c, string? message)
    {
        if (problemLog == null || c.IsReplica)
            return;
        var first = message?.Split('\n', 2)[0].Trim();
        RecordProblem(ProblemKinds.Turn, $"{c.Meta.Provider}：{(string.IsNullOrEmpty(first) ? "沒有說明" : first)}");
    }

    private bool HandleProblemCommand(IAgentView view, string? cmd)
    {
        switch (cmd)
        {
            case "problems":
                SendProblems(view);
                return true;
            case "problemExport":
                ExportProblems(view);
                return true;
            case "problemReport":
                ReportProblems(view);
                return true;
            case "problemClear":
                ClearProblems(view);
                return true;
            default:
                return false;
        }
    }

    private void SendProblems(IAgentView view)
    {
        if (problemLog is not { } log)
            return;
        ReadProblems(log, RenderProblems, message => Post(view, message));
    }

    /// <summary>
    /// 讀檔與 <paramref name="make"/>（遮蔽、組字、寫檔：對話標題有好幾百個、問題有上千種時要好幾秒）在背景執行緒，
    /// 結果回 UI 執行緒交給 <paramref name="then"/>
    /// </summary>
    private void ReadProblems<T>(ProblemLog log, Func<IReadOnlyList<ProblemGroup>, T> make, Action<T> then) =>
        _ = Task.Run(() => make(log.Read())).ContinueWith(t => host.BeginInvoke(() =>
        {
            if (disposed)
                return;
            if (t.IsCompletedSuccessfully)
                then(t.Result);
            else
                Log.Error("讀使用問題記錄失敗", t.Exception?.GetBaseException());
        }), TaskScheduler.Default);

    internal JObject RenderProblems(IReadOnlyList<ProblemGroup> groups) => new()
    {
        ["type"] = "problems",
        ["total"] = groups.Count,
        ["canReport"] = problemRepository != null,
        ["items"] = new JArray(groups.Take(ProblemsShown).Select(g => new JObject
        {
            ["kind"] = g.Kind,
            ["label"] = ProblemKinds.Label(g.Kind),
            ["message"] = g.Message,
            ["count"] = g.Count,
            ["lastAt"] = g.LastAt.ToUnixTimeMilliseconds(),
        })),
    };

    /// <summary>匯出與回報另外換掉只有中樞知道的名稱：帳戶、對話標題、排程、其他電腦、配對的伺服器</summary>
    private ProblemRedactor ProblemRedactorNow(ProblemLog log) => log.Redactor.WithNames(
        accounts.Accounts.SelectMany(a => new[] { a.Label, a.Email })
            .Concat(conversations.Values.Select(c => c.Meta.Title).Where(t => t is { Length: >= 4 }))
            .Concat((scheduleScan?.Tasks ?? []).Select(t => (string?)t.Name).Where(n => n is { Length: >= 4 }))
            .Concat((sync?.InitRemote()?["devices"] as JArray ?? []).Select(d => (d as JObject)?.Value<string>("name")))
            .Append(Uri.TryCreate((sync?.InitRemote()?["sync"] as JObject)?.Value<string>("server"), UriKind.Absolute, out var server) ? server.Host : null));

    private IReadOnlyList<(string Name, string Value)> ProblemEnvironment() =>
    [
        .. ProblemLog.DescribeEnvironment(AppVersionInfo.Display, AppEdition.IsStandalone ? "單機版" : null),
        ("代理", string.Join("、", accounts.Accounts.GroupBy(a => a.Provider).Select(g => $"{g.Key} {cli.Get(g.Key).Version ?? "未安裝"}（{g.Count()} 個帳戶）"))),
        ("多電腦同步", AppEdition.IsStandalone ? "沒有（單機版）" : sync?.InitRemote() is { } remote ? $"{(remote["devices"] as JArray)?.Count ?? 0} 台電腦" : "沒有配對"),
    ];

    private void ExportProblems(IAgentView view)
    {
        if (problemLog is not { } log)
            return;
        var redactor = ProblemRedactorNow(log);
        var environment = ProblemEnvironment();
        var folder = ProblemExportFolderForTest ?? PeerFileRules.DownloadsFolder();
        ReadProblems(log, groups => WriteProblemReport(folder, environment, groups, redactor), result =>
        {
            if (result.Error is { } error)
            {
                Toast($"匯出失敗：{error}", isError: true, view: view);
                return;
            }

            host.RevealInExplorer(result.Path);
            Toast($"已匯出到「下載」資料夾：{Path.GetFileName(result.Path)}", view: view);
        });
    }

    private static (string Path, string? Error) WriteProblemReport(string folder, IReadOnlyList<(string Name, string Value)> environment, IReadOnlyList<ProblemGroup> groups, ProblemRedactor redactor)
    {
        var now = DateTimeOffset.Now;
        var path = Path.Combine(folder, $"Myriagent-問題記錄-{now:yyyyMMdd-HHmmss}.txt");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, ProblemLogRules.Report("Clode Myriagent 使用問題記錄", environment, groups, now, redactor), new System.Text.UTF8Encoding(true));
            return (path, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (path, ex.Message);
        }
    }

    private void ReportProblems(IAgentView view)
    {
        if (problemLog is not { } log || problemRepository is not { } repository)
            return;
        var redactor = ProblemRedactorNow(log);
        var environment = ProblemEnvironment();
        ReadProblems(log, groups => ProblemLogRules.IssueUrl(repository, environment, groups, redactor,
            "完整的記錄：在 app 的「設定 → 版本與更新 → 使用問題記錄」按「匯出」，把那個檔拖進來。"), url => host.OpenWithShell(url));
    }

    private void ClearProblems(IAgentView view)
    {
        if (problemLog is not { } log)
            return;
        if (!log.Clear())
            Toast("有些記錄檔正被別的程式開著，沒有刪掉", isError: true, view: view);
        SendProblems(view);
    }
}
