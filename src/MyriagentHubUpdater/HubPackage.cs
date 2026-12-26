using System.IO.Compression;
using System.Text;
using Myriagent.Update;

namespace MyriagentHubUpdater;

/// <summary>驗過簽章、雜湊與內容的 Hub 套件（三個檔都在只有系統管理員寫得進去的資料夾）</summary>
internal sealed record HubPackage(ReleaseManifest Manifest, string ZipPath, string ManifestPath)
{
    public string Release => Manifest.Identity.Release;

    public string Build => Manifest.Identity.Build;

    /// <summary>從套件裡取出一個檔（安裝腳本）。套件已經整包驗過</summary>
    public void Extract(string path, string destination)
    {
        using var zip = ZipFile.OpenRead(ZipPath);
        var entry = zip.GetEntry(path) ?? throw new InvalidDataException("套件裡沒有 " + path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        entry.ExtractToFile(destination, overwrite: true);
    }
}

/// <summary>套件拿不到、驗不過、裝不起來：訊息直接給人看</summary>
internal class HubSetupException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>取得 Hub 的套件：安裝程式帶著的（資料夾），或 GitHub Releases 上的。只信任內建的發佈金鑰（<see cref="ReleaseKeys.Production"/>）</summary>
internal sealed class HubPackageSource(IReadOnlyList<ReleaseKey> trusted, string? platform)
{
    /// <summary>安裝程式帶著的套件：資料夾裡剛好一份清單。先複製進 <paramref name="staging"/> 才驗：驗過之後到使用之間不會被換掉</summary>
    public async Task<HubPackage> FromFolderAsync(string folder, string staging, CancellationToken ct)
    {
        var manifests = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.manifest.json") : [];
        if (manifests.Length != 1)
            throw new HubSetupException("安裝程式帶的檔案不完整，請重新下載。");
        var stem = Path.GetFileName(manifests[0])[..^".manifest.json".Length];
        PrepareStaging(staging, keep: null);
        foreach (var name in new[] { stem + ".zip", stem + ".manifest.json", stem + ".manifest.sig" })
        {
            var source = Path.Combine(folder, name);
            if (!File.Exists(source))
                throw new HubSetupException("安裝程式帶的檔案不完整，請重新下載。");
            File.Copy(source, Path.Combine(staging, name), overwrite: true);
        }
        var manifestPath = Path.Combine(staging, stem + ".manifest.json");
        var manifest = VerifyManifest(await File.ReadAllBytesAsync(manifestPath, ct), await File.ReadAllTextAsync(Path.Combine(staging, stem + ".manifest.sig"), Encoding.UTF8, ct), null);
        var zipPath = Path.Combine(staging, stem + ".zip");
        await VerifyZipAsync(manifest, zipPath, ct);
        return new HubPackage(manifest, zipPath, manifestPath);
    }

    /// <summary>GitHub 上這一版的 Hub 套件；沒有這個平台的回 null。下載中斷留著，下次接著下載</summary>
    public async Task<HubPackage?> DownloadAsync(PublicReleaseFeed feed, string release, string staging, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        if (await feed.GetPackageAsync(release, ReleaseProduct.Hub, platform, ct) is not { } offer)
            return null;
        var manifest = VerifyManifest(offer.ManifestBytes, offer.SignatureJson, release);
        var names = ReleasePackageRules.FileNames(release, platform, ReleaseProduct.Hub);
        var zipPath = Path.Combine(staging, names.Zip);
        PrepareStaging(staging, keep: names.Zip);
        // 內容不對就刪掉重新下載一次；再不對是發佈本身壞了
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await feed.DownloadZipAsync(release, ReleaseProduct.Hub, platform, zipPath, progress is null ? null : new Forward(done => progress.Report((done, manifest.TotalBytes))), ct);
                await VerifyZipAsync(manifest, zipPath, ct);
                break;
            }
            catch (Exception ex) when (attempt < 2 && ex is InvalidDataException or HubSetupException)
            {
                File.Delete(zipPath);
            }
        }
        var manifestPath = Path.Combine(staging, names.Manifest);
        await File.WriteAllBytesAsync(manifestPath, offer.ManifestBytes, ct);
        return new HubPackage(manifest, zipPath, manifestPath);
    }

    private ReleaseManifest VerifyManifest(byte[] manifest, string signature, string? release)
    {
        var verified = ReleasePackageRules.VerifyOffer(manifest, signature, trusted, [], platform, ReleaseProduct.Hub);
        if (!verified.Ok)
            throw new HubSetupException($"套件沒有通過驗證（{verified.Step}）：{verified.Error}");
        if (release is not null && verified.Manifest!.Identity.Release != release)
            throw new HubSetupException("套件的版本和發佈頁上寫的不同");
        return verified.Manifest!;
    }

    private static async Task VerifyZipAsync(ReleaseManifest manifest, string zipPath, CancellationToken ct)
    {
        await using var zip = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        if (await ReleasePackageRules.VerifyZipAsync(manifest, zip, ct) is { } failure)
            throw new HubSetupException($"套件的內容不對（{failure.Step}）：{failure.Error}");
    }

    /// <summary>清掉上次留下的檔（只在自己的暫存資料夾）；下載到一半的同一個檔留著接續</summary>
    private static void PrepareStaging(string staging, string? keep)
    {
        Directory.CreateDirectory(staging);
        foreach (var file in Directory.EnumerateFiles(staging).Where(f => Path.GetFileName(f) != keep))
            File.Delete(file);
        foreach (var dir in Directory.EnumerateDirectories(staging))
            Directory.Delete(dir, recursive: true);
    }

    private sealed class Forward(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
