using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyriagentHubUpdater;

/// <summary>Hub 的設定檔（DataRoot/config/appsettings.Production.json）：安裝時寫一次，之後只改使用者明確要改的那幾項，其他原樣留著</summary>
internal static partial class HubConfig
{
    public const string LetsEncrypt = "https://acme-v02.api.letsencrypt.org/directory";

    /// <summary>給一般電腦的可用空間下限（服務自己的預設是 40 GB，小一點的磁碟會一開始就不收附件、不備份）</summary>
    public const long DefaultMinFreeBytes = 10L << 30;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>
    /// 網域名稱整理成設定檔的寫法：小寫、去掉 https:// 與結尾的斜線。不是公開的網域名稱（IP、沒有點、localhost、.local）回 null——
    /// 憑證要向 Let's Encrypt 申請，那些都申請不到
    /// </summary>
    public static string? NormalizeDomain(string? text)
    {
        var domain = (text ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "https://", "http://" })
        {
            if (domain.StartsWith(prefix, StringComparison.Ordinal))
                domain = domain[prefix.Length..];
        }
        domain = domain.TrimEnd('/', '.');
        return domain.Length <= 253 && DomainPattern().IsMatch(domain) && !domain.EndsWith(".local", StringComparison.Ordinal) && !domain.EndsWith(".localhost", StringComparison.Ordinal)
            ? domain
            : null;
    }

    public static string UrlOf(string domain, int port) => port == 443 ? $"https://{domain}/" : $"https://{domain}:{port}/";

    /// <summary>選填的電子郵件：空的回空字串，格式不對回 null</summary>
    public static string? NormalizeEmail(string? text)
    {
        var email = (text ?? string.Empty).Trim();
        return email.Length == 0 ? string.Empty : email.Length <= 254 && EmailPattern().IsMatch(email) ? email : null;
    }

    /// <summary>
    /// 設定檔的內容（<paramref name="existing"/> 是原本的，沒有是 null）加上這次給的網域、信箱（null＝不改）。
    /// 原本就有的其他設定不動；第一次安裝才寫連接埠、Let's Encrypt 與可用空間下限，隔離自檢預設不管 SQL Server 的資料夾
    /// （那些資料夾是別人的，權限沒收緊時 Hub 會因此裝不起來）。原本的內容讀不懂丟 <see cref="InvalidDataException"/>（不蓋掉）
    /// </summary>
    public static string Build(string? existing, string? domain, string? email, string dataRoot, int? port = null)
    {
        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(existing) ? [] : JsonNode.Parse(existing, documentOptions: Lenient) as JsonObject ?? throw new InvalidDataException("設定檔不是 JSON 物件");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("設定檔讀不懂（請先修好它）：" + ex.Message);
        }
        var hub = Child(root, "Hub");
        if (domain is not null)
            hub["ServerDomain"] = domain;
        hub["DataDir"] ??= dataRoot;
        if (port is { } p)
            hub["HttpsPort"] = p;
        hub["HttpsPort"] ??= 443;
        var acme = Child(hub, "Acme");
        acme["Enabled"] ??= true;
        acme["Directory"] ??= LetsEncrypt;
        if (email is not null)
            acme["Email"] = email;
        Child(hub, "SelfTest")["IncludeSqlServerFolders"] ??= false;
        if (existing is null)
        {
            Child(hub, "Backup")["MinFreeBytes"] ??= DefaultMinFreeBytes;
            Child(hub, "Media")["MinFreeBytes"] ??= DefaultMinFreeBytes;
        }
        return root.ToJsonString(Indented) + "\n";
    }

    /// <summary>兩份設定的內容一樣嗎（縮排、註解、欄位順序不算）。讀不懂的當成不一樣</summary>
    public static bool SameSettings(string? existing, string config)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(existing) && JsonNode.DeepEquals(JsonNode.Parse(existing, documentOptions: Lenient), JsonNode.Parse(config, documentOptions: Lenient));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>設定檔裡更新程式要用的幾項；讀不到的用預設值</summary>
    public static (string? Domain, int Port, long MinFreeBytes) Read(string? text)
    {
        try
        {
            var hub = (string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text, documentOptions: Lenient))?["Hub"] as JsonObject;
            var domain = NormalizeDomain(Value<string>(hub?["ServerDomain"]));
            var port = Value<int?>(hub?["HttpsPort"]) is { } p and > 0 and <= 65535 ? p : 443;
            var free = Value<long?>((hub?["Backup"] as JsonObject)?["MinFreeBytes"]) is { } f and >= 0 ? f : 40L << 30;
            return (domain, port, free);
        }
        catch (JsonException)
        {
            return (null, 443, 40L << 30);
        }
    }

    private static T? Value<T>(JsonNode? node) => node is JsonValue value && value.TryGetValue<T>(out var result) ? result : default;

    private static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child)
            return child;
        child = [];
        parent[name] = child;
        return child;
    }

    [GeneratedRegex(@"^(?=.*[a-z])(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]\z")]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"^[^@\s""'<>,;]+@[^@\s""'<>,;]+\.[^@\s""'<>,;]+\z")]
    private static partial Regex EmailPattern();
}
