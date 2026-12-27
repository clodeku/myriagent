using System.Net;
using System.Net.Sockets;
using Myriagent.Update;

namespace MyriagentHubUpdater;

/// <summary>結束碼（安裝程式與腳本依它判斷）</summary>
internal static class UpdaterExit
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;

    /// <summary>沒有系統管理員（root）權限</summary>
    public const int NotElevated = 3;

    /// <summary>新版沒通過檢查，已經換回原本的</summary>
    public const int RolledBack = 4;
}

/// <summary>安裝、更新、移除的流程（兩個平台相同）。<paramref name="feed"/> 是 null＝這份組建沒有公開發佈的來源（自己從原始碼建的）</summary>
internal sealed class HubUpdater(HubInstall install, IHubPlatform platform, HubPackageSource source, PublicReleaseFeed? feed, ISetupLog log, Func<DateTimeOffset>? clock = null, Action? prepared = null, Func<int, bool>? portFree = null)
{
    private long NowMs => (clock ?? (() => DateTimeOffset.Now))().ToUnixTimeMilliseconds();

    /// <summary>安裝程式：第一次安裝，或已經裝過就換成安裝程式帶的這一版（比目前舊的不裝）</summary>
    public async Task<(int Exit, string Message)> InstallAsync(string folder, SetupRequest request, CancellationToken ct)
    {
        log.Step(5, "正在檢查安裝檔");
        var staging = platform.CreatePrivateFolder();
        try
        {
            var package = await source.FromFolderAsync(folder, staging, ct);
            var before = platform.CurrentRelease;
            if (IsOlder(package.Release, before))
                return (UpdaterExit.Failed, $"已經安裝較新的版本（{VersionOf(before!)}），不換成舊的。");
            if (before is null)
            {
                // 別的程式占著連接埠時 Hub 一定啟動不了：還沒建立任何東西之前先說清楚
                var port = request.Port ?? HubConfig.Read(ReadConfig()).Port;
                if (!(portFree ?? IsPortFree)(port))
                    return (UpdaterExit.Failed, $"連接埠 {port} 已經被這台電腦上的其他程式（例如網站伺服器）使用。Hub 要用這個連接埠，請先停止那個程式再安裝一次。");
            }
            log.Step(20, before is null ? "正在建立服務與資料夾" : "正在更新設定");
            platform.Prepare(package, request, log);
            prepared?.Invoke();
            var result = Finish(package, platform.Apply(package, log), before);
            if (result.Exit != UpdaterExit.Ok)
                return result;
            if (HubConfig.Read(ReadConfig()) is { Domain: { } domain } config)
                log.Tell(SetupLog.UrlKey, HubConfig.UrlOf(domain, config.Port));
            // 擁有者還沒換掉初始密碼就再顯示（重裝、上次的安裝畫面關掉了）
            if (InitialLogin.Read(install) is { } password)
                log.Tell(SetupLog.LoginKey, InitialLogin.UserName + " " + password);
            return result;
        }
        finally
        {
            TryClean(staging, deleteItself: true);
        }
    }

    private string? ReadConfig()
    {
        try
        {
            return File.Exists(install.ConfigFile) ? File.ReadAllText(install.ConfigFile) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>聽得了嗎（Windows 上 HTTP.sys 或別的程式占著時是 10013、10048，Mac 是 EADDRINUSE）</summary>
    internal static bool IsPortFree(int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            if (OperatingSystem.IsWindows())
                socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            socket.Listen(1);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>系統排程定時叫（Windows 每 5 分鐘、Mac 每小時加上要求檔一變就叫）</summary>
    public async Task<(int Exit, string Message)> TickAsync(CancellationToken ct)
    {
        var state = UpdaterFiles.LoadState(install);
        var request = UpdaterFiles.LoadRequest(install, state);
        if (request is not null)
        {
            state = state with
            {
                LastRequest = request.Id,
                Auto = request.Action switch { UpdateRequest.AutoOn => true, UpdateRequest.AutoOff => false, _ => state.Auto },
                // 使用者要再試一次：之前記成裝不起來的也再試
                Bad = request.Action == UpdateRequest.Now ? [] : state.Bad,
            };
            UpdaterFiles.SaveState(install, state);
            log.Info("Hub 網頁的要求：" + request.Action);
        }
        return UpdateSchedule.Decide((clock ?? (() => DateTimeOffset.Now))(), state, request) switch
        {
            TickAction.Update => await UpdateAsync(checkOnly: false, ct),
            TickAction.Check => await UpdateAsync(checkOnly: true, ct),
            _ => (UpdaterExit.Ok, string.Empty),
        };
    }

    /// <summary>查 GitHub 上的最新版；比目前新就下載、驗證、換上</summary>
    public async Task<(int Exit, string Message)> UpdateAsync(bool checkOnly, CancellationToken ct)
    {
        var current = platform.CurrentRelease;
        if (current is null)
            return (UpdaterExit.Failed, "這台還沒有安裝 Hub。");
        if (feed is null)
            return (UpdaterExit.Failed, "這份 Hub 是自己建置的，沒有公開發佈可以更新（docs/hub-setup.md）。");
        Save(s => s with { Phase = UpdatePhases.Checking, Current = current, TriedAt = NowMs });
        try
        {
            log.Step(5, "正在檢查新版");
            var latest = await feed.GetLatestReleaseAsync(ct);
            var known = UpdaterFiles.LoadState(install);
            var nothingToInstall = latest is null ? "GitHub 上還沒有公開的發佈。"
                : !IsNewer(latest, current) ? $"已經是最新版（{VersionOf(current)}）。"
                : checkOnly ? $"有新版 {VersionOf(latest)}{(known.Auto ? string.Empty : "（自動更新已關閉）")}。"
                : known.Bad.Contains(latest) ? $"新版 {VersionOf(latest)} 之前裝不起來，等下一版。"
                : null;
            // 要裝的先不記「檢查過了」：下載失敗時一小時後再試，不必等到隔天凌晨
            Save(s => s with { Latest = latest, CheckedAt = nothingToInstall is null ? s.CheckedAt : NowMs, Phase = UpdatePhases.Idle });
            if (nothingToInstall is not null)
                return (UpdaterExit.Ok, nothingToInstall);

            log.Step(10, $"正在下載 {VersionOf(latest!)}");
            Save(s => s with { Phase = UpdatePhases.Downloading });
            if (await source.DownloadAsync(feed, latest!, install.StagingDir, new DownloadProgress(log, latest!), ct) is not { } package)
            {
                Save(s => s with { Phase = UpdatePhases.Idle, CheckedAt = NowMs });
                return (UpdaterExit.Ok, $"{VersionOf(latest!)} 沒有這個平台的 Hub。");
            }
            Save(s => s with { Phase = UpdatePhases.Installing });
            if (platform.PrepareOnUpdate)
                platform.Prepare(package, new SetupRequest(null, null, null), log);
            return Finish(package, platform.Apply(package, log), current);
        }
        catch (Exception ex) when (ex is IOException or HubSetupException or UnauthorizedAccessException)
        {
            Save(s => s with { Phase = UpdatePhases.Failed, Result = "檢查或下載新版沒有成功：" + ex.Message, ResultAt = NowMs });
            return (UpdaterExit.Failed, ex.Message);
        }
    }

    /// <summary>裝完的收尾：記下結果、登記排程、清暫存</summary>
    private (int Exit, string Message) Finish(HubPackage package, ApplyResult result, string? before)
    {
        log.Info($"{result.Outcome}：{result.Detail}");
        var version = VersionOf(package.Release);
        var sameRelease = before == package.Release;
        var message = result.Outcome switch
        {
            ApplyOutcome.Installed => before is null ? $"Hub {version} 安裝完成。" : sameRelease ? $"Hub {version} 執行中。" : $"Hub 已更新到 {version}。",
            ApplyOutcome.Refused => $"沒有安裝 {version}：{result.Detail}",
            _ when sameRelease => $"Hub {version} 沒有正常執行：{result.Detail}",
            ApplyOutcome.RolledBack => before is null ? $"Hub {version} 沒有啟動成功：{result.Detail}" : $"{version} 沒有通過檢查，已換回 {VersionOf(before)}：{result.Detail}",
            _ => $"更新到 {version} 失敗，Hub 可能沒有在執行：{result.Detail}",
        };
        if (result.Outcome == ApplyOutcome.Installed)
        {
            log.Step(95, "正在登記自動更新");
            try
            {
                platform.RegisterSchedule(version, log);
            }
            catch (Exception ex) when (ex is IOException or HubSetupException or UnauthorizedAccessException)
            {
                // Hub 已經在執行：照常說安裝完成（第一次登入的密碼還沒給使用者），另外說清楚自動更新沒有登記好
                log.Info(ex.Message);
                message += $"但{ex.Message}（Hub 照常執行；再執行一次安裝程式會重新登記）。";
            }
        }
        Save(s => s with
        {
            Current = platform.CurrentRelease,
            Phase = result.Outcome == ApplyOutcome.Installed ? UpdatePhases.Idle : UpdatePhases.Failed,
            Result = message,
            ResultAt = NowMs,
            CheckedAt = NowMs,
            Bad = result.Outcome is ApplyOutcome.RolledBack or ApplyOutcome.Broken && before is not null && !sameRelease && !result.Retry ? [.. s.Bad.Append(package.Release).Distinct().TakeLast(20)] : s.Bad,
        });
        TryClean(install.StagingDir);
        return (result.Outcome switch
        {
            ApplyOutcome.Installed => UpdaterExit.Ok,
            ApplyOutcome.RolledBack => UpdaterExit.RolledBack,
            _ => UpdaterExit.Failed,
        }, message);
    }

    private void Save(Func<UpdaterState, UpdaterState> change) => UpdaterFiles.SaveState(install, change(UpdaterFiles.LoadState(install)));

    private static bool IsNewer(string release, string current)
        => ReleaseIdentity.TryParseRelease(release, out var a) && ReleaseIdentity.TryParseRelease(current, out var b) && a!.Version > b!.Version;

    private static bool IsOlder(string release, string? current) => current is not null && IsNewer(current, release);

    internal static string VersionOf(string release) => ReleaseIdentity.TryParseRelease(release, out var id) ? id!.Version.ToString() : release;

    private static void TryClean(string directory, bool deleteItself = false)
    {
        try
        {
            foreach (var entry in Directory.Exists(directory) ? Directory.EnumerateFileSystemEntries(directory).ToList() : [])
            {
                if (Directory.Exists(entry))
                    Directory.Delete(entry, recursive: true);
                else
                    File.Delete(entry);
            }
            if (deleteItself && Directory.Exists(directory))
                Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 下次開始之前會再清
        }
    }

    /// <summary>下載佔進度的 10～35；每 5% 才報一次</summary>
    private sealed class DownloadProgress(ISetupLog log, string release) : IProgress<(long Done, long Total)>
    {
        private int shown = -1;

        public void Report((long Done, long Total) value)
        {
            // 清單只有解開後的大小，壓縮後大約四成
            var percent = (int)Math.Min(100, value.Done * 100 / Math.Max(1, value.Total * 2 / 5));
            if (percent / 5 == shown)
                return;
            shown = percent / 5;
            log.Step(10 + percent / 4, $"正在下載 {VersionOf(release)}（{value.Done >> 20} MB）");
        }
    }
}
