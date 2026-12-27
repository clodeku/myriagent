using System.Diagnostics;
using System.Runtime.InteropServices;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.UI;
using Myriagent.Update;

namespace Myriagent.Update
{
    /// <summary>
    /// 資料夾連結（Windows 是 junction，這裡是符號連結）：帳戶共用 skills、agents 這些資料夾用。app 換版不經這裡（見 <see cref="CurrentVersion"/>）
    /// </summary>
    internal static class Junction
    {
        public static void Create(string link, string target)
        {
            if (!Directory.Exists(target))
                throw new DirectoryNotFoundException($"連結的目標不存在：{target}");
            if (Path.Exists(link))
                throw new IOException($"已經存在：{link}");
            Directory.CreateSymbolicLink(link, Path.GetFullPath(target));
        }

        public static void Retarget(string link, string target)
        {
            if (!IsJunction(link))
                throw new IOException($"不是連結：{link}");
            var temp = link + ".new-" + Guid.NewGuid().ToString("N")[..8];
            Directory.CreateSymbolicLink(temp, Path.GetFullPath(target));
            File.Move(temp, link, overwrite: true);
        }

        public static bool IsJunction(string path) => GetTarget(path) != null;

        public static string? GetTarget(string link)
        {
            var info = new DirectoryInfo(link);
            return info.LinkTarget is { } target ? Path.GetFullPath(target, Path.GetDirectoryName(Path.GetFullPath(link))!) : null;
        }
    }

    /// <summary>
    /// 「目前的版本」在 Mac 上就是「應用程式」裡的 app 包（Windows 是 current 這個 junction）。各版本的完整 app 包內容留在 versions\{release}\，
    /// 換版＝把那一版複製（APFS 的 clone，不佔空間、瞬間完成）成旁邊的新包，再以 renamex_np 原子互換：隨時都是一個完整的 app
    /// </summary>
    internal static partial class CurrentVersion
    {
        /// <summary>app 包裡記著是哪一版的檔（簽章涵蓋它）</summary>
        public const string MarkerPath = "Contents/Resources/release.txt";

        private const uint RenameSwap = 2;

        [LibraryImport("libSystem.dylib", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int clonefile(string source, string destination, uint flags);

        [LibraryImport("libSystem.dylib", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int renamex_np(string from, string to, uint flags);

        public static string? ReleaseOf(string bundle)
        {
            try
            {
                var marker = Path.Combine(bundle, MarkerPath);
                return File.Exists(marker) && File.ReadAllText(marker).Trim() is { } text && ReleaseIdentity.TryParseRelease(text, out _) ? text : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static string? GetTarget(InstallLayout layout) => ReleaseOf(layout.Current) is { } release ? layout.VersionDirectory(release) : null;

        public static void Retarget(InstallLayout layout, string target)
        {
            if (!Directory.Exists(target))
                throw new DirectoryNotFoundException($"要換到的版本不存在：{target}");
            var parent = Path.GetDirectoryName(layout.Current)!;
            Directory.CreateDirectory(parent);
            var prefix = $".{Path.GetFileNameWithoutExtension(layout.Current)}.new-";
            // 上次換到一半就當掉、斷電留下的（看不見、幾百 MB）。別的帳號留下的刪不掉：不能因此換不了（/Applications 是共用的）
            foreach (var left in Directory.EnumerateDirectories(parent, prefix + "*.app").ToList())
                TryDeleteBundle(left);
            var fresh = Path.Combine(parent, $"{prefix}{Environment.ProcessId}.app");
            Clone(target, fresh);
            // 版本資料夾根目錄的發佈清單不屬於 app 包：留著的話包裡有沒簽到的檔，簽章就不合格
            foreach (var name in ReleasePackageRules.ReservedRootFiles)
                File.Delete(Path.Combine(fresh, name));
            if (!Directory.Exists(layout.Current))
            {
                Directory.Move(fresh, layout.Current);
                return;
            }
            if (renamex_np(fresh, layout.Current, RenameSwap) != 0)
                throw new IOException($"換不了 {layout.Current}：{Marshal.GetLastPInvokeErrorMessage()}");
            // 互換之後 fresh 是舊的那一包：執行中的程序還開著裡面的檔也刪得掉
            TryDeleteBundle(fresh);
        }

        private static void TryDeleteBundle(string bundle)
        {
            try
            {
                Directory.Delete(bundle, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"換下來的 app 包刪不掉（{bundle}）：{ex.Message}");
            }
        }

        public static void Create(InstallLayout layout, string target) => Retarget(layout, target);

        [LibraryImport("libSystem.dylib", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int access(string path, int mode);

        /// <summary>這個使用者能不能在這個資料夾裡建立、互換 app 包（/Applications 只有管理者寫得了）</summary>
        public static bool CanWrite(string directory) => access(directory, 2) == 0;

        /// <summary>換得了「應用程式」裡的那一包</summary>
        public static bool CanReplace(InstallLayout layout) => Path.GetDirectoryName(layout.Current) is { } parent && (!Directory.Exists(parent) || CanWrite(parent));

        /// <summary>使用者已經允許執行這一份：複製出來的（安裝好的、之後退回用的）不要再問一次</summary>
        internal static void ClearQuarantine(string bundle)
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/xattr") { ArgumentList = { "-dr", "com.apple.quarantine", bundle }, UseShellExecute = false, RedirectStandardError = true });
            process?.WaitForExit(10000);
        }

        public static bool Exists(InstallLayout layout) => GetTarget(layout) != null;

        /// <summary>整個資料夾複製（同一個 APFS 磁碟區是 clone；不同磁碟區退回逐檔複製，保留執行權限）</summary>
        public static void Clone(string source, string destination)
        {
            if (clonefile(source, destination, 0) == 0)
                return;
            MacCopy(source, destination);
        }

        private static void MacCopy(string source, string destination)
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/ditto") { ArgumentList = { source, destination }, UseShellExecute = false }) ?? throw new IOException("開不了 ditto");
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new IOException($"複製 {source} 失敗（ditto 結束碼 {process.ExitCode}）");
        }

        /// <summary>
        /// 使用者自己把 app 拖進「應用程式」之後第一次執行：把這一包記成已安裝的這一版（之後的自動更新要能退回它）。
        /// 只在從「應用程式」的位置執行、包裡的版本就是自己時做；換版剛啟動的新版不做（通過健康閘門之後由換版幫手記）
        /// </summary>
        public static void Adopt(InstallLayout layout, ReleaseIdentity identity)
        {
            if (identity.IsDev || ReleaseOf(layout.Current) != identity.Release
                || !string.Equals(InstallLayout.BundleOf(AppContext.BaseDirectory), layout.Current, StringComparison.Ordinal))
                return;
            AdoptCurrent(layout, identity);
        }

        /// <summary><see cref="Adopt"/> 確認過位置之後的部分。副本已經有的（手動裝回以前自動更新過的版本）照樣要改記目前的版本，不然閃退保護與清舊版會認錯</summary>
        internal static void AdoptCurrent(InstallLayout layout, ReleaseIdentity identity)
        {
            var copied = File.Exists(layout.Executable(identity.Release));
            if (copied && UpdaterStateStore.Load(layout).Current == identity.Release)
                return;
            if (!copied)
            {
                Directory.CreateDirectory(layout.VersionsDirectory);
                var partial = layout.PartialVersionDirectory(identity.Release);
                if (Directory.Exists(partial))
                    Directory.Delete(partial, recursive: true);
                Clone(layout.Current, partial);
                ClearQuarantine(partial);
                Directory.Move(partial, layout.VersionDirectory(identity.Release));
            }
            UpdaterStateStore.Update(layout, s =>
            {
                if (s.Current != identity.Release)
                    s.Previous = s.Current;
                s.Current = identity.Release;
                return s;
            });
            Log.Info($"記下已安裝的 {identity.Release}（{layout.Current}）");
        }
    }

    /// <summary>安裝到「應用程式」（Windows 的對應在 Update/SelfInstaller.cs）：從磁碟映像、下載資料夾執行時提供</summary>
    internal static class SelfInstaller
    {
        public const string SetupErrorFileName = "install-error.txt";

        public static bool CanOfferInstall(string? managedRelease, ReleaseIdentity current, InstallLayout layout)
            => InstallLayout.BundleOf(AppContext.BaseDirectory) != null && InstallLayoutRules.CanOfferInstall(managedRelease, current, CurrentVersion.ReleaseOf(layout.Current));

        public static string Install(string sourceDirectory, InstallLayout layout, ReleaseIdentity identity, bool registerShell)
        {
            var bundle = InstallLayout.BundleOf(sourceDirectory) ?? throw new InvalidDataException("這不是完整的 app 包，不能安裝");
            var target = layout.VersionDirectory(identity.Release);
            Directory.CreateDirectory(layout.VersionsDirectory);
            if (!Directory.Exists(target))
            {
                var partial = layout.PartialVersionDirectory(identity.Release);
                if (Directory.Exists(partial))
                    Directory.Delete(partial, recursive: true);
                CurrentVersion.Clone(bundle, partial);
                CurrentVersion.ClearQuarantine(partial);
                Directory.Move(partial, target);
            }
            var previous = CurrentVersion.ReleaseOf(layout.Current);
            CurrentVersion.Retarget(layout, target);
            CurrentVersion.ClearQuarantine(layout.Current);
            UpdaterStateStore.Update(layout, s =>
            {
                if (previous != null && previous != identity.Release)
                    s.Previous = previous;
                s.Current = identity.Release;
                return s;
            });
            Log.Info($"已安裝 {identity.Release} 到 {layout.Current}");
            return layout.CurrentExecutable;
        }

        public static string InstallPackage(string sourceDirectory, InstallLayout layout, ReleaseIdentity identity, bool registerShell) => Install(sourceDirectory, layout, identity, registerShell);

        public static void WriteSetupError(string sourceDirectory, string message) => Log.Error($"安裝失敗：{message}");

        /// <summary>移除：Mac 的使用者把 app 丟進垃圾桶就好；這裡只拿掉登入時自動啟動與留著的舊版本</summary>
        public static int Uninstall(InstallLayout layout, string dataRoot, bool interactive)
        {
            AutoStartRegistration.Remove();
            Directory.Delete(layout.Root, recursive: true);
            return 0;
        }
    }

    /// <summary>app 包自帶 .NET：不看這台裝了什麼</summary>
    internal sealed class RegistryRuntimeProbe : IRuntimeProbe
    {
        public bool HasAtLeast(string name, ReleaseVersion version) => true;
    }
}

namespace Myriagent.UI
{
    /// <summary>登入時自動啟動（Windows 是登錄的 Run）：~/Library/LaunchAgents 的一個 plist，指向「應用程式」裡的 app，換版不用改</summary>
    internal sealed class AutoStartRegistration(string executable, bool available) : IAutoStart
    {
        private const string Label = "app.myriagent.autostart";

        private static string PlistPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");

        public bool Available { get; } = available;

        public bool IsEnabled() => File.Exists(PlistPath);

        public void SetEnabled(bool enabled)
        {
            if (!Available)
                throw new InvalidOperationException("這次執行不能設定登入時自動啟動");
            if (!enabled)
            {
                Remove();
                Log.Info("已關閉登入時自動啟動");
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(PlistPath)!);
            var bundle = InstallLayout.BundleOf(Path.GetDirectoryName(executable)!) ?? executable;
            // 經 open 啟動：由系統當成一般的 app 開（Dock、通知、權限都照常）
            File.WriteAllText(PlistPath, new System.Xml.Linq.XDocument(new System.Xml.Linq.XDeclaration("1.0", "UTF-8", null),
                new System.Xml.Linq.XElement("plist", new System.Xml.Linq.XAttribute("version", "1.0"), new System.Xml.Linq.XElement("dict",
                    Key("Label"), Text(Label), Key("ProgramArguments"),
                    new System.Xml.Linq.XElement("array", new[] { "/usr/bin/open", "-a", bundle, "--args", AutoStartRules.Argument }.Select(Text)),
                    Key("RunAtLoad"), new System.Xml.Linq.XElement("true")))).ToString());
            Log.Info($"已開啟登入時自動啟動：{bundle}");
        }

        private static System.Xml.Linq.XElement Key(string text) => new("key", text);

        private static System.Xml.Linq.XElement Text(string text) => new("string", text);

        public static void Remove() => File.Delete(PlistPath);
    }
}

namespace Myriagent.Hub
{
    /// <summary>網路磁碟（Windows 的網路芳鄰）：Mac 的檔案傳輸只看本機與掛上的磁碟，不列網路上的電腦</summary>
    internal sealed class NetworkShares : INetworkShares
    {
        public static NetworkShares Instance { get; } = new();

        public string MachineName => HostName.Value;

        public Task<IReadOnlyList<System.Net.IPAddress>> ResolveAsync(string host, CancellationToken ct) => Task.FromResult<IReadOnlyList<System.Net.IPAddress>>([]);

        public IReadOnlyCollection<System.Net.IPAddress> LocalAddresses() => [];

        public IReadOnlyList<(string Root, string Target)> MappedDrives() => [];

        public IReadOnlyList<string> Computers() => [];

        public IReadOnlyList<string> Shares(string host) => [];

        public long? FreeSpace(string directory)
        {
            try
            {
                return new DriveInfo(directory).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
