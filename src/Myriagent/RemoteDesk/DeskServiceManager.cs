using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Myriagent.Core;
using Myriagent.Remote;
using Myriagent.Update;

namespace Myriagent.RemoteDesk;

/// <summary>app 帶的那一份服務檔（和 app 同一個資料夾）</summary>
/// <param name="Signed">資料夾裡有發佈清單與簽章（受管理安裝的發佈版）：服務自己更新要它們，開發版的建置輸出沒有</param>
internal sealed record DeskServiceBundle(string Version, string Build, string Payload, bool Signed = false);

/// <summary>鎖定畫面支援目前的樣子（背景執行緒查出來的快照）</summary>
/// <param name="Installed">裝在這台的（安裝紀錄；沒裝是 null）</param>
/// <param name="Bundled">app 帶的（服務檔不完整是 null：不能安裝）</param>
/// <param name="Hello">服務的回覆（連不上是 null：沒裝、沒在執行）</param>
/// <param name="Probe">服務看到的輸入桌面（沒問、問不到是 null）</param>
/// <param name="InstalledTrust">服務安裝時記下的信任的伺服器（沒記、沒裝是 null）</param>
/// <param name="CurrentTrust">這台現在配對的伺服器（沒配對是 null）</param>
internal sealed record DeskServiceStatus(DeskServiceInstall? Installed, DeskServiceBundle? Bundled, DeskServiceHello? Hello, DeskServiceProbe? Probe,
    DeskServiceTrust? InstalledTrust = null, DeskServiceTrust? CurrentTrust = null);

/// <summary>
/// 遠端桌面的鎖定畫面支援（服務 <c>MyriagentDesk</c>）在 app 這一端的管理：查狀態、以 UAC 啟動安裝器。
/// 真的碰 Program Files、管道與 UAC；中樞的測試以假的換掉。兩個方法都會等，只在背景執行緒呼叫
/// </summary>
internal interface IDeskServiceManager
{
    DeskServiceStatus Query(bool probe);

    /// <summary>
    /// 以系統管理員執行安裝器（<paramref name="verb"/> 是 install 或 uninstall）：Windows 跳出 UAC，使用者同意才執行。
    /// 回安裝器的結束碼（<see cref="DeskServiceExit"/>）；使用者在 UAC 按了否回 <see cref="DeskServiceManager.Declined"/>
    /// </summary>
    int RunElevated(string verb);

    /// <summary>
    /// 請裝好的服務自己換成 app 帶的這一版（不經 UAC；<see cref="DeskServiceHubRules.CanSelfUpdate"/> 成立時才叫）：
    /// 把服務檔、發佈清單與簽章經管道送進去，服務驗過就換版、重新啟動，等它以新版回來。成功回 null，否則回給人看的原因
    /// </summary>
    string? SelfUpdate();
}

/// <param name="currentTrust">這台現在信任的伺服器（同步的快照，任何執行緒；沒配對回 null）：安裝時交給安裝器記下</param>
internal sealed class DeskServiceManager(string appDirectory, Func<DeskServiceTrust?>? currentTrust = null) : IDeskServiceManager
{
    /// <summary>使用者沒有同意 UAC（或啟動不了安裝器）</summary>
    public const int Declined = -1;

    /// <summary>安裝器沒有在時間內結束</summary>
    public const int TimedOut = -2;

    private static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(3);

    private readonly object gate = new();
    private string? bundleSignature;
    private DeskServiceBundle? bundle;

    public DeskServiceStatus Query(bool probe)
    {
        var installed = ReadInstalled();
        var bundled = ReadBundled();
        DeskServiceHello? hello = null;
        DeskServiceProbe? seen = null;
        // 沒裝就不必連（管道不存在時連線要等到逾時）
        if (installed is not null)
        {
            try
            {
                using var client = DeskServiceClient.Connect(DeskServiceRules.PipeNameOf(DeskServiceRules.ServiceName), TimeSpan.FromSeconds(2));
                hello = client.Hello();
                if (probe && hello is { } h && h.Features.Contains(DeskServiceRules.FeatureProbe))
                    seen = client.Probe();
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
            {
                Log.Info("鎖定畫面支援的服務連不上：" + ex.Message);
            }
        }
        return new DeskServiceStatus(installed, bundled, hello, seen, installed is null ? null : ReadInstalledTrust(), currentTrust?.Invoke());
    }

    /// <summary>安裝器的參數：這台配對了就帶信任的伺服器（值是公鑰、來源、裝置 id，都驗過格式，沒有空白與引號）</summary>
    internal static string InstallerArguments(string verb, DeskServiceTrust? trust)
        => verb == "install" && DeskServiceRules.IsTrust(trust)
            ? $"install --hub-key {trust.HubSpki} --aud {trust.Aud} --device {trust.DeviceId}"
            : verb;

    private static DeskServiceTrust? ReadInstalledTrust()
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(InstallFilePath())!, DeskServiceRules.TrustFile);
            var info = new FileInfo(path);
            return info.Exists && info.Length <= 16 * 1024 ? DeskServiceRules.ParseTrust(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public int RunElevated(string verb)
    {
        if (verb is not ("install" or "uninstall"))
            throw new ArgumentOutOfRangeException(nameof(verb));
        var exe = Path.Combine(appDirectory, DeskServiceRules.ExeName);
        try
        {
            // runas＝要求系統管理員（UAC）；已經是系統管理員時直接執行。主控台視窗藏起來
            using var process = Process.Start(new ProcessStartInfo(exe, InstallerArguments(verb, currentTrust?.Invoke()))
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = appDirectory,
            });
            if (process is null)
                return Declined;
            if (!process.WaitForExit((int)InstallerTimeout.TotalMilliseconds))
                return TimedOut;
            return process.ExitCode;
        }
        catch (Win32Exception ex)
        {
            // 1223＝使用者在 UAC 按了否；其他（找不到檔、被原則擋下）也一樣沒有執行
            Log.Info($"鎖定畫面支援的安裝器沒有執行（{verb}）：{ex.NativeErrorCode} {ex.Message}");
            return Declined;
        }
    }

    /// <summary>服務換版、重新啟動、以新版回應的上限（停下 30 秒內、啟動 30 秒內）</summary>
    private static readonly TimeSpan SelfUpdateTimeout = TimeSpan.FromSeconds(90);

    public string? SelfUpdate()
    {
        var bundled = ReadBundled();
        if (bundled is not { Signed: true })
            return "這一份 app 沒有發佈清單與簽章（開發版），服務不會自己更新";
        Dictionary<string, byte[]> parts;
        try
        {
            parts = DeskServiceRules.UpdateParts.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(appDirectory, name)), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "讀不到 app 帶的服務檔：" + ex.Message;
        }

        var pipeName = DeskServiceRules.PipeNameOf(DeskServiceRules.ServiceName);
        try
        {
            using var client = DeskServiceClient.Connect(pipeName, TimeSpan.FromSeconds(3));
            var release = client.SelfUpdate(parts);
            Log.Info($"鎖定畫面支援的服務收下了更新，正在換成 {release}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            return "服務沒有收下更新：" + ex.Message;
        }

        // 換版的程式停下舊的、啟動新的：等新的以這一版回應
        var deadline = Environment.TickCount64 + (long)SelfUpdateTimeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(1000);
            try
            {
                using var client = DeskServiceClient.Connect(pipeName, TimeSpan.FromSeconds(2));
                var hello = client.Hello();
                if (hello.Build == bundled.Build && hello.Version == bundled.Version)
                    return null;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 正在換版：管道還沒回來
            }
        }

        return "服務沒有在時間內換成新版（換不成時它會退回原本那一版；細節在服務的記錄）";
    }

    /// <summary>這台有沒有裝服務（只看安裝紀錄在不在；很便宜，擷取迴圈也用它決定要不要試著連）</summary>
    public static bool IsInstalled()
    {
        try
        {
            return File.Exists(InstallFilePath());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string InstallFilePath()
        => Path.Combine(DeskServiceRules.InstallRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), DeskServiceRules.ServiceName), DeskServiceRules.InstallFile);

    private static DeskServiceInstall? ReadInstalled()
    {
        try
        {
            var path = InstallFilePath();
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64 * 1024)
                return null;
            return DeskServiceRules.ParseInstall(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>app 帶的服務檔的指紋（檔案沒變就不重算：以每個檔的大小與修改時間當鍵）</summary>
    private DeskServiceBundle? ReadBundled()
    {
        // 自帶 .NET 的安裝檔：服務檔單獨放到 Program Files 之後沒有 .NET 可用，裝了也啟動不了，所以當成沒有帶
        if (File.Exists(Path.Combine(appDirectory, "coreclr.dll")))
            return null;
        try
        {
            var signature = new StringBuilder();
            foreach (var name in DeskServiceRules.PayloadFiles)
            {
                var info = new FileInfo(Path.Combine(appDirectory, name));
                if (!info.Exists || info.Length > DeskServiceRules.MaxPayloadFileBytes)
                    return null;
                signature.Append(name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }

            lock (gate)
            {
                if (bundle is not null && bundleSignature == signature.ToString())
                    return bundle;
            }

            var hashes = DeskServiceRules.PayloadFiles.ToDictionary(n => n,
                n => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(appDirectory, n)))).ToLowerInvariant(), StringComparer.Ordinal);
            var signed = File.Exists(Path.Combine(appDirectory, DeskServiceRules.ManifestFile)) && File.Exists(Path.Combine(appDirectory, DeskServiceRules.SignatureFile));
            var fresh = new DeskServiceBundle(AppVersionInfo.VersionText, AppVersionInfo.Current.Build, DeskServiceRules.PayloadHash(hashes), signed);
            lock (gate)
            {
                bundle = fresh;
                bundleSignature = signature.ToString();
            }
            return fresh;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
