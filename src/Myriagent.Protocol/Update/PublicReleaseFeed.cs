using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Myriagent.Update;

/// <summary>公開發佈的一個套件：清單原文位元組（簽章就是對它簽的）與簽章 JSON</summary>
internal sealed record PublicPackage(string Release, byte[] ManifestBytes, string SignatureJson);

/// <summary>暫時拿不到（連不上、GitHub 忙線）：之後再試；<see cref="RetryAfter"/> 是對方要求的間隔（沒有是 null）</summary>
internal sealed class PublicReleaseUnavailableException(string message, TimeSpan? retryAfter = null, Exception? inner = null) : IOException(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// 給所有人下載的發佈放在 GitHub Releases：標籤是 <c>v{release}</c>（例 <c>v0.2.170-1a2b3c4</c>），檔名就是套件的檔名
/// （<see cref="ReleasePackageRules.FileNames"/>）。最新的是哪一版看 <c>/releases/latest</c> 轉到哪裡——不經 API（沒登入每小時只有 60 次）；
/// 所有檔案都上傳好才公開那一版，所以看得到就是齊的
/// </summary>
internal static partial class PublicReleaseRules
{
    /// <summary>GitHub 的「擁有者/專案」</summary>
    public static bool IsRepository(string? text) => text is not null && RepositoryPattern().IsMatch(text);

    public static string TagOf(string release) => "v" + release;

    public static Uri LatestPage(Uri origin, string repository) => new(origin, $"/{repository}/releases/latest");

    public static Uri Asset(Uri origin, string repository, string release, string name) => new(origin, $"/{repository}/releases/download/{TagOf(release)}/{name}");

    /// <summary>
    /// <c>/releases/latest</c> 轉到的網址 → 最新版的 release 名稱。轉到清單頁（還沒有任何發佈）、別的專案、不是我們的標籤一律回 null
    /// </summary>
    public static string? ReleaseOf(Uri? location, Uri origin, string repository)
    {
        if (location is null)
            return null;
        var target = location.IsAbsoluteUri ? location : new Uri(origin, location);
        var prefix = $"/{repository}/releases/tag/v";
        if (target.Host != origin.Host || !target.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var release = Uri.UnescapeDataString(target.AbsolutePath[prefix.Length..]);
        return ReleaseIdentity.TryParseRelease(release, out _) ? release : null;
    }

    /// <summary>下載時可以跟著走的轉址：同一個來源，或 GitHub 放檔案的主機；一律 https（測試用的本機來源除外）</summary>
    public static bool CanFollow(Uri target, Uri origin)
        => target.Host == origin.Host && target.Scheme == origin.Scheme && target.Port == origin.Port
           || target.Scheme == Uri.UriSchemeHttps && target.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}\z")]
    private static partial Regex RepositoryPattern();
}

/// <summary>讀 GitHub Releases 上的發佈（<see cref="PublicReleaseRules"/>）。只負責取得位元組，驗簽章與雜湊是呼叫的一方的事。任何執行緒都可以用</summary>
internal sealed class PublicReleaseFeed(HttpClient http, string repository, Uri? origin = null)
{
    public static readonly Uri GitHub = new("https://github.com/");

    private const int MaxRedirects = 5;
    private const int CopyBufferBytes = 64 * 1024;

    /// <summary>等回應標頭最多多久；本文讀到一半沒有進度超過這麼久也算斷線</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly Uri origin = origin ?? GitHub;

    /// <summary>不自動轉址（最新版要看轉到哪裡，下載時只跟著走得過去的）；不帶任何能認出使用者的資訊</summary>
    public static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Myriagent-Updater/1.0");
        return client;
    }

    /// <summary>目前公開的最新版；還沒有任何發佈回 null</summary>
    public async Task<string?> GetLatestReleaseAsync(CancellationToken ct)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, PublicReleaseRules.LatestPage(origin, repository)), ct).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
            return PublicReleaseRules.ReleaseOf(response.Headers.Location, origin, repository);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        throw Unavailable(response, "查詢最新版");
    }

    /// <summary>一版的清單與簽章；那一版沒有這個程式、這個平台的套件回 null</summary>
    public async Task<PublicPackage?> GetPackageAsync(string release, ReleaseProduct product, string? platform, CancellationToken ct)
    {
        var names = ReleasePackageRules.FileNames(release, platform, product);
        if (await ReadAsync(release, names.Manifest, ReleaseManifestRules.MaxManifestBytes, ct).ConfigureAwait(false) is not { } manifest
            || await ReadAsync(release, names.Signature, ReleaseManifestRules.MaxSignatureBytes, ct).ConfigureAwait(false) is not { } signature)
            return null;
        return new PublicPackage(release, manifest, Encoding.UTF8.GetString(signature));
    }

    /// <summary>
    /// 下載套件的 zip 到 <paramref name="destination"/>：已經有部分內容就接著下載；接不上（比來源還大）丟 <see cref="InvalidDataException"/>，
    /// 呼叫的一方刪掉從頭來。連線中斷丟 <see cref="PublicReleaseUnavailableException"/>，部分內容留著。progress 是目的檔目前的長度
    /// </summary>
    public async Task DownloadZipAsync(string release, ReleaseProduct product, string? platform, string destination, IProgress<long>? progress, CancellationToken ct)
    {
        var url = PublicReleaseRules.Asset(origin, repository, release, ReleasePackageRules.FileNames(release, platform, product).Zip);
        var existing = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        using var response = await FollowAsync(url, existing, ct).ConfigureAwait(false);
        switch ((int)response.StatusCode)
        {
            case 200:
                existing = 0;
                break;
            case 206 when response.Content.Headers.ContentRange?.From == existing:
                break;
            case 416 when response.Content.Headers.ContentRange?.Length == existing:
                progress?.Report(existing);   // 上次已經下載完整：雜湊由呼叫的一方驗
                return;
            case 206 or 416:
                throw new InvalidDataException($"部分下載的檔案和發佈的套件對不上（HTTP {(int)response.StatusCode}）");
            default:
                throw Unavailable(response, "下載新版");
        }

        await using var output = new FileStream(destination, existing > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferBytes, useAsync: true);
        var offset = existing;
        await CopyAsync(response, async (buffer, count) =>
        {
            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            offset += count;
            progress?.Report(offset);
        }, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> ReadAsync(string release, string name, int max, CancellationToken ct)
    {
        using var response = await FollowAsync(PublicReleaseRules.Asset(origin, repository, release, name), 0, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode != HttpStatusCode.OK)
            throw Unavailable(response, "讀取新版的資訊");
        using var memory = new MemoryStream();
        await CopyAsync(response, (buffer, count) =>
        {
            if (memory.Length + count > max)
                throw new InvalidDataException($"{name} 超過 {max} 位元組");
            memory.Write(buffer, 0, count);
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task CopyAsync(HttpResponseMessage response, Func<byte[], int, Task> write, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[CopyBufferBytes];
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                var read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0)
                    return;
                await write(buffer, read).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PublicReleaseUnavailableException("下載中斷：太久沒有收到資料");
        }
        catch (HttpRequestException ex)
        {
            throw new PublicReleaseUnavailableException("下載中斷：" + ex.Message, inner: ex);
        }
    }

    /// <summary>GitHub 把下載轉到放檔案的主機（網址幾分鐘就過期，每次都要從頭走）</summary>
    private async Task<HttpResponseMessage> FollowAsync(Uri url, long from, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (from > 0)
                request.Headers.Range = new RangeHeaderValue(from, null);
            var response = await SendAsync(request, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location)
                return response;
            response.Dispose();
            var next = location.IsAbsoluteUri ? location : new Uri(url, location);
            if (hop >= MaxRedirects || !PublicReleaseRules.CanFollow(next, origin))
                throw new PublicReleaseUnavailableException($"下載被轉到不認得的位置：{next.Host}");
            url = next;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(StallTimeout);
        try
        {
            using (request)
                return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PublicReleaseUnavailableException("GitHub 沒有回應");
        }
        catch (HttpRequestException ex)
        {
            throw new PublicReleaseUnavailableException("連不上 GitHub：" + ex.Message, inner: ex);
        }
    }

    private static PublicReleaseUnavailableException Unavailable(HttpResponseMessage response, string what)
    {
        var retry = response.Headers.RetryAfter is { } header
            ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
            : null;
        return new PublicReleaseUnavailableException($"{what}：GitHub 回 HTTP {(int)response.StatusCode}", retry);
    }
}
