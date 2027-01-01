using Myriagent.Core;
using Myriagent.Sync;
using Newtonsoft.Json;

namespace Myriagent.RemoteExec;

/// <summary>對話的 myriagent-remote 正在等的一個遠端指令（<paramref name="CommandId"/> 是發起時的 id）</summary>
internal sealed record RemoteExecRun(string CommandId, string Conversation);

/// <summary>
/// app 換版而且留著對話的 CLI 程序時，把正在等的遠端指令交給新版（<c>&lt;資料根目錄&gt;\host\remote-runs.json</c>，和
/// <see cref="RemoteExecSecretStore"/> 一起存、一樣讀走就刪）：新版只讓這些接回、時間到了沒有人接的請那台停止。
/// 2027-01-01 以前只靠「接回之前有沒有輸出」判斷，沒有輸出的長時間運算沒有人接也沒有人停。檔案裡只有 id，沒有指令內容
/// </summary>
internal static class RemoteExecRunStore
{
    private const int MaxRuns = 256;

    public static string PathFor(string dataRoot) => Path.Combine(dataRoot, "host", "remote-runs.json");

    /// <summary>存（沒有在等的也存一份空的：新版才知道「沒有」而不是「不知道」）；寫不了只記警告</summary>
    public static void Save(string dataRoot, IReadOnlyList<RemoteExecRun> runs)
    {
        try
        {
            var path = PathFor(dataRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonConvert.SerializeObject(runs.Take(MaxRuns)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"交棒正在等的遠端指令失敗：{ex.Message}");
        }
    }

    /// <summary>讀走上一版留下的；沒有、讀不懂回 null（不知道）</summary>
    public static IReadOnlyList<RemoteExecRun>? Take(string dataRoot)
    {
        var path = PathFor(dataRoot);
        try
        {
            if (!File.Exists(path))
                return null;
            var text = File.ReadAllText(path);
            File.Delete(path);
            return JsonConvert.DeserializeObject<List<RemoteExecRun?>>(text)?.OfType<RemoteExecRun>()
                .Where(r => SyncIds.IsUlid(r.CommandId) && !string.IsNullOrEmpty(r.Conversation)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"讀不到上一版交棒的遠端指令：{ex.Message}");
            return null;
        }
    }
}
