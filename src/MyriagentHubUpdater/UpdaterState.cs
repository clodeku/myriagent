using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyriagentHubUpdater;

/// <summary>更新程式目前在做什麼（給人看）</summary>
internal static class UpdatePhases
{
    public const string Idle = "idle";
    public const string Checking = "checking";
    public const string Downloading = "downloading";
    public const string Installing = "installing";
    public const string Failed = "failed";
}

/// <summary>update/status.json：更新程式寫、Hub 讀（只加欄位）。時間是 Unix 毫秒</summary>
internal sealed record UpdaterState
{
    public int Schema { get; init; } = 1;

    /// <summary>自動更新：預設開</summary>
    public bool Auto { get; init; } = true;

    /// <summary>目前安裝的版本</summary>
    public string? Current { get; init; }

    /// <summary>上次檢查看到的最新版</summary>
    public string? Latest { get; init; }

    public string Phase { get; init; } = UpdatePhases.Idle;

    /// <summary>上次成功查到最新版的時間</summary>
    public long? CheckedAt { get; init; }

    /// <summary>上次嘗試的時間（含失敗）</summary>
    public long? TriedAt { get; init; }

    /// <summary>最近一次更新的結果</summary>
    public string? Result { get; init; }

    public long? ResultAt { get; init; }

    /// <summary>裝了之後沒通過健康檢查、已經退回的版本：不再自動安裝</summary>
    public IReadOnlyList<string> Bad { get; init; } = [];

    /// <summary>處理過的最後一個要求</summary>
    public string? LastRequest { get; init; }
}

/// <summary>request.json：Hub 寫、更新程式讀</summary>
internal sealed record UpdateRequest(string Id, string Action)
{
    /// <summary>現在就檢查，有新版就更新</summary>
    public const string Now = "now";

    public const string AutoOn = "auto-on";

    public const string AutoOff = "auto-off";
}

internal static class UpdaterFiles
{
    private const int MaxBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>讀不到、壞掉都當成全新的狀態</summary>
    public static UpdaterState LoadState(HubInstall install)
    {
        try
        {
            return Read(install.StateFile) is { } text && JsonSerializer.Deserialize<UpdaterState>(text, Json) is { } state ? state with { Bad = state.Bad ?? [] } : new UpdaterState();
        }
        catch (JsonException)
        {
            return new UpdaterState();
        }
    }

    public static void SaveState(HubInstall install, UpdaterState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(install.StateFile)!);
        var temp = install.StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, Json), new UTF8Encoding(false));
        File.Move(temp, install.StateFile, overwrite: true);
    }

    /// <summary>還沒處理過的要求；沒有、格式不對、不認得的動作都是 null</summary>
    public static UpdateRequest? LoadRequest(HubInstall install, UpdaterState state)
    {
        try
        {
            if (Read(install.RequestFile) is not { } text || JsonSerializer.Deserialize<UpdateRequest>(text, Json) is not { } request)
                return null;
            return IsId(request.Id) && request.Id != state.LastRequest && request.Action is UpdateRequest.Now or UpdateRequest.AutoOn or UpdateRequest.AutoOff
                ? request
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsId(string? id) => id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static string? Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            // 要求檔在服務寫得到的資料夾裡：連結不跟（指到哪裡都有可能），太大的不讀
            return info.Exists && info.LinkTarget is null && info.Length <= MaxBytes ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
