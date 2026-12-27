using System.Reflection;
using Myriagent.Core;
using Myriagent.Sync;

namespace Myriagent.Update;

/// <summary>
/// app 自我更新的來源：給所有人下載的發佈（GitHub Releases，<see cref="PublicReleaseFeed"/>）。只有正式的安裝檔才有——
/// 建置時以 <c>-p:ReleaseRepository=擁有者/專案</c> 寫進組件中繼資料；自己從原始碼建的沒有這筆，不會被換成別人發佈的版本
/// </summary>
internal sealed class PublicReleaseSource(PublicReleaseFeed feed) : IAppReleaseSource
{
    public const string MetadataKey = "ReleaseRepository";

    /// <summary>這份組建的公開發佈在哪個專案；沒有是 null。單機版沒有更新來源（AppEdition）</summary>
    public static string? Repository { get; } = AppEdition.IsStandalone ? null : ParseRepository(typeof(PublicReleaseSource).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == MetadataKey)?.Value);

    internal static string? ParseRepository(string? value) => PublicReleaseRules.IsRepository(value) ? value : null;

    /// <summary>這份組建有公開發佈的話，它的來源</summary>
    public static PublicReleaseSource? Create() => Repository is { } repository ? new PublicReleaseSource(new PublicReleaseFeed(PublicReleaseFeed.CreateClient(), repository)) : null;

    public string Name => "GitHub";

    public Task<ReleaseOffer?> GetLatestAsync(CancellationToken ct) => GuardAsync<ReleaseOffer?>(async () =>
    {
        if (await feed.GetLatestReleaseAsync(ct).ConfigureAwait(false) is not { } release)
            return null;
        return await feed.GetPackageAsync(release, ReleaseProduct.Desktop, ReleasePlatforms.Current, ct).ConfigureAwait(false) is { } package
            ? new ReleaseOffer(package.Release, package.ManifestBytes, package.SignatureJson)
            : null;
    });

    public Task DownloadZipAsync(ReleaseOffer offer, string zipName, string destination, IProgress<long>? progress, CancellationToken ct) => GuardAsync(async () =>
    {
        await feed.DownloadZipAsync(offer.Release, ReleaseProduct.Desktop, ReleasePlatforms.Current, destination, progress, ct).ConfigureAwait(false);
        return true;
    });

    private static async Task<T> GuardAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (PublicReleaseUnavailableException ex)
        {
            throw new ReleaseSourceUnavailableException(ex.Message, ex.RetryAfter);
        }
    }
}

/// <summary>
/// 幾個來源一起看，從版本最新的開始（正式的安裝檔配對到自己架的伺服器之後，兩邊都可能有新版；伺服器上的可能是別的金鑰簽的、裝不了）。
/// 一個來源拿不到不影響另一個；全部都拿不到才算失敗。下載一律向提供那一版的來源要
/// </summary>
internal sealed class CombinedReleaseSource(params IAppReleaseSource[] sources) : IAppReleaseSource
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ReleaseOffer, IAppReleaseSource> origins = new();

    public string Name => string.Join("、", sources.Select(s => s.Name));

    public async Task<ReleaseOffer?> GetLatestAsync(CancellationToken ct) => (await GetOffersAsync(ct).ConfigureAwait(false)).Offers.FirstOrDefault();

    public async Task<ReleaseOffers> GetOffersAsync(CancellationToken ct)
    {
        List<(ReleaseOffer Offer, ReleaseVersion Version)> found = [];
        var answered = false;
        Exception? problem = null;
        foreach (var source in sources)
        {
            try
            {
                var offer = await source.GetLatestAsync(ct).ConfigureAwait(false);
                answered = true;
                if (offer == null || !ReleaseIdentity.TryParseRelease(offer.Release, out var identity))
                    continue;
                origins.AddOrUpdate(offer, source);
                found.Add((offer, identity!.Version));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException)
            {
                // 沒有連上伺服器是常態（離線、還沒配對）：真的出錯的那個原因優先
                if (problem is null or IRetryAfterHint { Offline: true })
                    problem = ex;
                if (ex is not IRetryAfterHint { Offline: true })
                    Log.Info($"查新版（{source.Name}）：{ex.Message}");
            }
        }
        if (!answered && problem is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(problem);
        return new ReleaseOffers([.. found.OrderByDescending(f => f.Version).Select(f => f.Offer)], problem is IRetryAfterHint { Offline: true } ? null : problem);
    }

    public Task DownloadZipAsync(ReleaseOffer offer, string zipName, string destination, IProgress<long>? progress, CancellationToken ct)
        => (origins.TryGetValue(offer, out var source) ? source : sources[0]).DownloadZipAsync(offer, zipName, destination, progress, ct);
}
