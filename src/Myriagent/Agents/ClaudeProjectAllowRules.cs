using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Agents;

/// <summary>
/// 使用者選的工作資料夾裡，專案設定的允許規則（<c>.claude\settings.json</c>、<c>.claude\settings.local.json</c> 的 <c>permissions.allow</c>）
/// 由 app 在啟動 Claude 時以 <c>--settings</c> 帶進去。
/// <para>
/// 起因：<c>-p</c> 的 CLI 對沒被信任的工作區不算專案設定的允許規則（stderr 一行「Ignoring N permissions.allow entries from …」）——
/// 共用的 settings.json 一律不算，個人的 settings.local.json 被 git 提交進 repo 時也不算（沒被追蹤的照樣算）。
/// 信任只記在 <c>&lt;設定資料夾&gt;\.claude.json</c> 的 <c>projects[路徑].hasTrustDialogAccepted</c>、要在互動介面接受過才有——
/// app 受管的帳戶沒有任何資料夾被信任，使用者在專案裡設好（而且提交了）的允許規則在 app 的對話都不算（預設模式下原本免核准的指令跳核准）。
/// app 不改 CLI 的設定檔（不替使用者寫 hasTrustDialogAccepted：那會連專案的 hooks、env、MCP 一起信任）。
/// </para>
/// <para>
/// 實測 2.1.352：
/// <c>--settings</c> 帶的 allow 沒被信任時算；專案的 deny、ask 規則沒被信任時照樣算，而且優先於帶進去的 allow——所以只帶 allow。
/// 兩個檔都帶、不看有沒有被 git 追蹤：CLI 本來就算的再帶一次只是重複。
/// </para>
/// 只有「使用者選的工作資料夾」才帶（對話自己的工作區不帶：裡面的檔都是代理寫的）；讀的是程序啟動當下的內容，之後改了要等這個對話的程序下次啟動。
/// </summary>
internal static class ClaudeProjectAllowRules
{
    /// <summary>專案設定檔（相對於工作資料夾的 <c>.claude\</c>）：照 CLI 的順序，共用的在前、個人的在後</summary>
    public static readonly IReadOnlyList<string> FileNames = ["settings.json", "settings.local.json"];

    /// <summary>一個設定檔最多讀這麼大（設定檔通常幾 KB；更大的當成不是設定檔）</summary>
    public const int MaxFileBytes = 1024 * 1024;

    /// <summary>最多帶幾條、每條最長幾個字（超過的那一條不帶：正常的規則是一個工具名稱加一段樣式）</summary>
    public const int MaxRules = 2000;
    public const int MaxRuleLength = 4000;

    /// <summary>
    /// <c>--settings</c> 的 JSON 超過這個長度就改寫成檔案、參數帶檔案路徑：Windows 的命令列上限是 32,767 個字，
    /// 同一條命令列還有給代理的說明（--append-system-prompt）
    /// </summary>
    public const int InlineSettingsLimit = 8000;

    /// <summary>超過 <see cref="InlineSettingsLimit"/> 時寫在對話資料夾的檔名（名稱含 .json：遠端讀檔的守門把它當成 app 自己的檔）</summary>
    public const string SettingsFileName = "claude-settings.json";

    /// <summary>一個設定檔的內容 → 它的 <c>permissions.allow</c>（只收字串；不是 JSON、形狀不對一律回空的）</summary>
    public static IReadOnlyList<string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        JObject root;
        try
        {
            if (JToken.Parse(json) is not JObject parsed)
                return [];
            root = parsed;
        }
        catch (JsonException)
        {
            return [];
        }

        if (root["permissions"] is not JObject permissions || permissions["allow"] is not JArray allow)
            return [];
        return allow
            .Where(rule => rule.Type == JTokenType.String)
            .Select(rule => ((string?)rule ?? string.Empty).Trim())
            .Where(rule => rule.Length is > 0 and <= MaxRuleLength)
            .ToList();
    }

    /// <summary>幾個檔的規則接起來：順序照舊、重複的只留第一條、最多 <see cref="MaxRules"/> 條</summary>
    public static IReadOnlyList<string> Merge(IEnumerable<IReadOnlyList<string>> lists)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>();
        foreach (var rule in lists.SelectMany(list => list))
        {
            if (merged.Count >= MaxRules)
                break;
            if (seen.Add(rule))
                merged.Add(rule);
        }

        return merged;
    }

    /// <summary>
    /// 讀工作資料夾的專案允許規則（背景執行緒；讀不到、不是 JSON 都當成沒有——CLI 自己會對壞掉的設定檔提出警告）。
    /// 只看工作資料夾自己的 <c>.claude\</c>（CLI 的專案設定也只看啟動的資料夾，不往上層找）
    /// </summary>
    public static IReadOnlyList<string> Read(string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return [];
        var lists = new List<IReadOnlyList<string>>();
        foreach (var name in FileNames)
        {
            try
            {
                var file = new FileInfo(Path.Combine(workingDirectory, ".claude", name));
                if (!file.Exists || file.Length > MaxFileBytes)
                    continue;
                // File.ReadAllText 會認 BOM；使用者手改的設定檔常帶 BOM
                lists.Add(Parse(File.ReadAllText(file.FullName, Encoding.UTF8)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException)
            {
                // 讀不到就當成沒有：不影響啟動
            }
        }

        return Merge(lists);
    }

    /// <summary>
    /// 參數裡 <c>--settings</c> 的 JSON 太長時要改成檔案：回那份 JSON；不必改（沒有 --settings、夠短、已經是路徑）回 null
    /// </summary>
    public static string? SettingsToSpill(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        int index = SettingsValueIndex(arguments);
        if (index < 0)
            return null;
        var value = arguments[index];
        return value.Length > InlineSettingsLimit && value.StartsWith('{') ? value : null;
    }

    /// <summary>把 <c>--settings</c> 的值換成檔案路徑（沒有 --settings 時原樣回傳）</summary>
    public static List<string> WithSettingsFile(IReadOnlyList<string> arguments, string filePath)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var replaced = arguments.ToList();
        int index = SettingsValueIndex(arguments);
        if (index >= 0)
            replaced[index] = filePath;
        return replaced;
    }

    private static int SettingsValueIndex(IReadOnlyList<string> arguments)
    {
        for (int i = 0; i + 1 < arguments.Count; i++)
        {
            if (string.Equals(arguments[i], "--settings", StringComparison.Ordinal))
                return i + 1;
        }

        return -1;
    }

    /// <summary>
    /// 參數太長時把 <c>--settings</c> 的 JSON 寫成對話資料夾裡的檔、參數改帶路徑（背景執行緒）。寫不了就照原本的參數（通常還是啟動得了）
    /// </summary>
    public static List<string> SpillSettings(IReadOnlyList<string> arguments, string conversationDirectory)
    {
        if (SettingsToSpill(arguments) is not { } json || string.IsNullOrWhiteSpace(conversationDirectory))
            return arguments.ToList();
        try
        {
            Directory.CreateDirectory(conversationDirectory);
            var path = Path.Combine(conversationDirectory, SettingsFileName);
            File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return WithSettingsFile(arguments, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return arguments.ToList();
        }
    }
}
