using Myriagent.Agents;
using Myriagent.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>要上傳的一個本機檔（<see cref="Subfolder"/> 是在那台的資料夾底下要建的子資料夾：上傳整個資料夾時是資料夾名稱加相對路徑）</summary>
internal sealed record CliPushFile(string Path, string Name, string Subfolder, long Size)
{
    /// <summary>給人看的名稱（含子資料夾）</summary>
    public string Shown => Subfolder.Length == 0 ? Name : Subfolder + "\\" + Name;
}

/// <summary>一個檔的結果（myriagent-remote push／pull 的一列）</summary>
/// <param name="Refused">push：檔已經上傳到伺服器，那台卻不收（資料夾不存在或不給放、沒開「可以操作」…）</param>
internal sealed record CliFileOutcome(string Source, string? Saved, string? Error, bool Refused = false);

/// <summary>
/// 代理經 myriagent-remote 在電腦之間傳檔案（push：這台 → 那台的資料夾；pull：那台的檔或資料夾 → 這台的資料夾；2026-11-15 使用者要求
/// 「也要讓對話框 agent 可以直接上傳或下載檔案到另一台電腦」）的規則。走電腦狀態面板的檔案傳輸同一條路（devicePut、deviceFetch、deviceTree、
/// deviceFetchMany，那台照舊要「可以操作」）。純函式，除了 <see cref="ExpandLocal"/> 讀這台的檔案系統
/// </summary>
internal static class CliFileRules
{
    /// <summary>一次最多幾個路徑</summary>
    public const int MaxPaths = 100;

    /// <summary>一次最多幾個檔（資料夾展開之後）</summary>
    public const int MaxFiles = 1000;

    /// <summary>那台存檔的進度多久沒有變化就放棄（等的是那台從伺服器下載、存檔）</summary>
    public static readonly TimeSpan SaveStallLimit = TimeSpan.FromMinutes(3);

    /// <summary>那台以同一個原因連續不收這麼多個檔，剩下的就不傳了</summary>
    public const int RefusedStreakLimit = 2;

    /// <summary>
    /// push 一組最多幾個檔（一次 devicePut 交給那台）。那台的電腦狀態只列最近 <see cref="Sync.DeviceStatsRules.MaxXfers"/> 筆接收，
    /// 存好了還沒看到就被擠掉的話結果不明：同時最多 <see cref="PushUnconfirmedGroups"/> 組沒確認（24 個），其餘留給檔案傳輸視窗的上傳
    /// </summary>
    public const int PushGroupFiles = 8;

    /// <summary>push 一組的合計大小（一個就超過的自己一組）</summary>
    public const long PushGroupBytes = 64L * 1024 * 1024;

    /// <summary>交給那台、還沒確認存好的組最多幾個</summary>
    public const int PushUnconfirmedGroups = 3;

    /// <summary>同時進行幾組（比 <see cref="PushUnconfirmedGroups"/> 多一組：先把下一組上傳好等著）</summary>
    public const int PushWorkers = PushUnconfirmedGroups + 1;

    /// <summary>同時上傳到伺服器幾個檔</summary>
    public const int PushUploads = 4;

    /// <summary>超過這麼大的一次只上傳一個（一條連線就用得滿頻寬）</summary>
    public const long PushLargeFile = 16L * 1024 * 1024;

    /// <summary>pull 整個資料夾時同時下載幾個檔</summary>
    public const int PullDownloads = 4;

    /// <summary>進度最密多久一行（每一行都進到代理的上下文）</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);

    /// <summary>從 <paramref name="start"/> 起分組：連續、同一個子資料夾的檔一組，最多 <see cref="PushGroupFiles"/> 個、合計 <see cref="PushGroupBytes"/></summary>
    public static List<(int Start, int Count)> PushGroups(IReadOnlyList<CliPushFile> files, int start)
    {
        var groups = new List<(int Start, int Count)>();
        var bytes = 0L;
        for (var i = start; i < files.Count; i++)
        {
            var f = files[i];
            if (groups.Count > 0 && groups[^1] is var last && last.Count < PushGroupFiles && files[last.Start].Subfolder == f.Subfolder && bytes + f.Size <= PushGroupBytes)
            {
                groups[^1] = (last.Start, last.Count + 1);
                bytes += f.Size;
                continue;
            }

            groups.Add((i, 1));
            bytes = f.Size;
        }

        return groups;
    }

    /// <summary>
    /// push 該不該停下：最後 <see cref="RefusedStreakLimit"/> 個檔都被那台以同一個原因拒絕（目的資料夾不存在、不給放、沒開「可以操作」——
    /// 剩下的檔也會一樣）就回那個原因。每個檔都是先整個上傳到伺服器、那台才說不收：2026-12-03 實機 174 個檔傳到不存在的資料夾，
    /// 逐一上傳後各被拒一次。原因帶檔案自己的資訊（空間不夠要多少）時每個檔不同，不會停
    /// </summary>
    public static string? PushStopReason(IReadOnlyList<CliFileOutcome> items)
    {
        if (items.Count < RefusedStreakLimit)
            return null;
        var last = items[^1];
        if (!last.Refused || string.IsNullOrEmpty(last.Error))
            return null;
        for (var i = 2; i <= RefusedStreakLimit; i++)
        {
            if (items[^i] is not { Refused: true } earlier || earlier.Error != last.Error)
                return null;
        }

        return last.Error;
    }

    /// <summary>
    /// 展開要上傳的本機路徑：檔案照收；資料夾連子資料夾的檔一起（子資料夾以反斜線接在資料夾名稱後面），跳過連結點與符號連結。
    /// 只收這台的本機磁碟（不收 UNC）、每個檔不超過 <see cref="DeviceTransferRules.MaxPutFileBytes"/>、合計不超過 <see cref="MaxFiles"/> 個
    /// </summary>
    public static (List<CliPushFile>? Files, string? Problem) ExpandLocal(IReadOnlyList<string> paths)
    {
        var files = new List<CliPushFile>();
        foreach (var raw in paths)
        {
            var path = raw.Trim();
            if (!Path.IsPathFullyQualified(path) || !AgentAttachmentRules.IsLocalDrivePath(path))
                return (null, $"「{raw}」不是這台本機磁碟上的完整路徑");
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length > DeviceTransferRules.MaxPutFileBytes)
                    return (null, $"「{path}」超過 1 GB，不能經伺服器傳送（請先壓縮或分割）");
                files.Add(new CliPushFile(info.FullName, info.Name, string.Empty, info.Length));
            }
            else if (Directory.Exists(path))
            {
                var root = new DirectoryInfo(path);
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var info in root.EnumerateFiles("*", options))
                {
                    if (info.Length > DeviceTransferRules.MaxPutFileBytes)
                        return (null, $"「{info.FullName}」超過 1 GB，不能經伺服器傳送（請先壓縮或分割）");
                    var relative = Path.GetRelativePath(root.FullName, info.DirectoryName ?? root.FullName);
                    var sub = relative == "." ? root.Name : root.Name + "\\" + relative.Replace('/', '\\');
                    files.Add(new CliPushFile(info.FullName, info.Name, sub, info.Length));
                    if (files.Count > MaxFiles)
                        return (null, $"一次最多傳 {MaxFiles} 個檔");
                }
            }
            else
            {
                return (null, $"找不到「{path}」");
            }

            if (files.Count > MaxFiles)
                return (null, $"一次最多傳 {MaxFiles} 個檔");
        }

        return files.Count == 0 ? (null, "沒有要傳的檔（資料夾是空的）") : (files, null);
    }

    /// <summary>
    /// 上傳到伺服器（E4）的結果 → devicePut 的一筆（<c>{uploadId, name, size, sha256}</c>，同網頁的 <c>liverules.uploadResult</c>）；
    /// 不成功回 null 與原因
    /// </summary>
    public static (JObject? Entry, string? Problem) UploadEntry(int status, string? json, string uploadId, string name)
    {
        if (status is not (200 or 201))
        {
            return (null, status switch
            {
                0 => "上傳到伺服器失敗（沒有連上伺服器）",
                413 => "檔案太大，伺服器不收",
                507 => "伺服器的磁碟空間不夠",
                _ => $"上傳到伺服器失敗（{status}）",
            });
        }

        JObject? o = null;
        try
        {
            o = json is null ? null : JObject.Parse(json);
        }
        catch (JsonException)
        {
        }

        if (o?["uploadId"] is not JValue { Type: JTokenType.String, Value: string id } || id != uploadId
            || o["sha256"] is not JValue { Type: JTokenType.String, Value: string sha } || !BlobIdRules.IsBlobId(sha)
            || o["size"] is not JValue { Type: JTokenType.Integer } size)
            return (null, "伺服器的回應不對，上傳沒有完成");
        return (new JObject { ["uploadId"] = uploadId, ["name"] = name, ["size"] = size.Value<long>(), ["sha256"] = sha }, null);
    }

    /// <summary>整個資料夾下載時一個檔要放的子資料夾：資料夾名稱加上檔案所在的相對資料夾（反斜線）</summary>
    public static string PullSubfolder(string folderName, string relativePath)
    {
        var rel = relativePath.Replace('/', '\\');
        var cut = rel.LastIndexOf('\\');
        return cut <= 0 ? folderName : folderName + "\\" + rel[..cut];
    }

    /// <summary>給代理看的大小</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}
