using System.Text;
using System.Text.Json;
using Myriagent.Update;
using MyriagentHub.Hosting;

namespace MyriagentHub.Ops;

/// <summary>版本頁的「Hub 更新」。<see cref="Supported"/> 是 false 時其他都沒有意義（不是安裝程式裝的：自己建置、用腳本部署）</summary>
/// <param name="Version">執行中的這一份的版本</param>
/// <param name="Latest">上次檢查看到的最新版（給人看的版本，例 0.2.170）</param>
/// <param name="Available">最新版比目前的新</param>
/// <param name="Phase">更新程式在做什麼：idle、checking、downloading、installing、failed</param>
/// <param name="Pending">要求送出了、更新程式還沒開始處理</param>
internal sealed record HubUpdateView(bool Supported, string? Version = null, bool Auto = false, string? Latest = null, bool Available = false, string? Phase = null,
    long? CheckedAt = null, string? Result = null, long? ResultAt = null, bool Pending = false);

internal static class HubUpdateActions
{
    /// <summary>現在就檢查，有新版就更新</summary>
    public const string Now = "now";

    public const string AutoOn = "auto-on";

    public const string AutoOff = "auto-off";

    public static bool IsKnown(string? action) => action is Now or AutoOn or AutoOff;
}

/// <summary>
/// Hub 自己的更新：真正動手的是另一個以系統管理員（root）執行的更新程式（公開版的 MyriagentHubUpdater，系統排程定時叫），服務自己改不了程式資料夾。
/// 這裡只讀它寫的狀態（<c>安裝資料夾\update\status.json</c>）、把擁有者的要求寫給它（<c>資料根\updater\request.json</c>）。
/// 沒有狀態檔就是沒有更新程式，版本頁不顯示這一塊
/// </summary>
internal sealed class HubSelfUpdate(HubPaths paths, TimeProvider time, IReadOnlyList<string> stateFiles)
{
    private const int MaxBytes = 64 * 1024;

    /// <summary>更新程式的狀態檔可能在哪裡：執行檔在 <c>安裝資料夾\current\</c>（Windows 的 junction）或 <c>安裝資料夾/releases/版本/</c>（Mac 會先解開符號連結）</summary>
    public static IReadOnlyList<string> StateFileCandidates(string baseDirectory)
    {
        List<string> files = [];
        for (var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(baseDirectory)).Parent; folder is not null && files.Count < 2; folder = folder.Parent)
            files.Add(Path.Combine(folder.FullName, "update", "status.json"));
        return files;
    }

    public HubUpdateView Read()
    {
        // 每次都找：第一次安裝時，服務比狀態檔早出現
        if (stateFiles.Select(ReadJson).FirstOrDefault(s => s is not null) is not { } state)
            return new HubUpdateView(false);
        var version = BuildInfo.Current.Version;
        var latest = ReleaseIdentity.TryParseRelease(Text(state, "latest"), out var latestId) ? latestId : null;
        var current = ReleaseIdentity.TryParseRelease(Text(state, "current"), out var currentId) ? currentId : null;
        var requested = ReadJson(paths.HubUpdateRequestFile) is { } request ? Text(request, "id") : null;
        return new HubUpdateView(true, current?.Version.ToString() ?? version, state.TryGetProperty("auto", out var auto) && auto.ValueKind == JsonValueKind.True,
            latest?.Version.ToString(), latest is not null && current is not null && latest.Version > current.Version, Text(state, "phase") ?? "idle",
            Number(state, "checkedAt"), Text(state, "result"), Number(state, "resultAt"), requested is not null && requested != Text(state, "lastRequest"));
    }

    /// <summary>寫給更新程式。寫不了丟 <see cref="IOException"/>／<see cref="UnauthorizedAccessException"/></summary>
    public void Request(string action)
    {
        if (!HubUpdateActions.IsKnown(action))
            throw new ArgumentOutOfRangeException(nameof(action), action, null);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.HubUpdateRequestFile)!);
        var temp = paths.HubUpdateRequestFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { id = Guid.NewGuid().ToString("N"), action, at = time.GetUtcNow().ToUnixTimeMilliseconds() }), new UTF8Encoding(false));
        File.Move(temp, paths.HubUpdateRequestFile, overwrite: true);
    }

    private static string? Text(JsonElement json, string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement json, string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;

    private static JsonElement? ReadJson(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length <= MaxBytes && JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path, Encoding.UTF8)) is { ValueKind: JsonValueKind.Object } json ? json : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
