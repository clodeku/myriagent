using System.Runtime.InteropServices;
using System.Text;
using Myriagent.Hub;
using Myriagent.Platform;
using Myriagent.Remote;
using Myriagent.UI;
using Microsoft.Win32.SafeHandles;

namespace Myriagent.Platform
{
    /// <summary>檔案系統的原生查詢（開好的檔以 fcntl F_GETPATH 取真實路徑；fcntl 是可變參數函式，C# 不能直接叫，經原生層）</summary>
    internal static unsafe class MacFiles
    {
        /// <summary>開好的檔現在的真實路徑：符號連結、大小寫、組合字元都是磁碟上的樣子；讀不到回 null</summary>
        public static string? PathOf(SafeFileHandle handle)
        {
            var buffer = stackalloc byte[1024];   // PATH_MAX
            var added = false;
            handle.DangerousAddRef(ref added);
            try
            {
                return MacNative.ms_fd_path((int)handle.DangerousGetHandle(), buffer) == 1 ? Marshal.PtrToStringUTF8((IntPtr)buffer) : null;
            }
            finally
            {
                if (added)
                    handle.DangerousRelease();
            }
        }

        public static bool TryStat(SafeFileHandle handle, out bool directory, out long links, out long size, out DateTime lastWriteUtc)
        {
            directory = false;
            links = size = 0;
            lastWriteUtc = default;
            var added = false;
            handle.DangerousAddRef(ref added);
            try
            {
                if (MacNative.ms_fd_stat((int)handle.DangerousGetHandle(), out var isDirectory, out links, out size, out var modified, out _, out _) != 1)
                    return false;
                directory = isDirectory != 0;
                lastWriteUtc = DateTime.UnixEpoch.AddTicks((long)(modified * TimeSpan.TicksPerSecond));
                return true;
            }
            finally
            {
                if (added)
                    handle.DangerousRelease();
            }
        }

        /// <summary>開資料夾或檔案（唯讀、不等待；跟進連結）；失敗時把手無效，<paramref name="missing"/> 是不是因為不存在</summary>
        public static SafeFileHandle Open(string path, out bool missing)
        {
            var fd = MacNative.ms_fd_open(path, out var notFound);
            missing = notFound != 0;
            return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        }

        /// <summary>這個路徑所在的磁碟：本機的算固定磁碟（外接碟在 /Volumes 底下，和內建的一樣用）、網路共用算網路；不存在的往上找最近的資料夾</summary>
        public static RemoteDriveKind KindOf(string path)
        {
            for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                switch (MacNative.ms_volume_kind(current))
                {
                    case 1:
                        return RemoteDriveKind.Fixed;
                    case 2:
                        return RemoteDriveKind.Network;
                    case 0:
                        continue;
                    default:
                        return RemoteDriveKind.Unknown;
                }
            }
            return RemoteDriveKind.Unknown;
        }
    }

    /// <summary>遠端選資料夾要碰的檔案系統（Windows 的對應是 Hub/RemoteFolderProbe.cs 的 WindowsRemoteFolderFileSystem）</summary>
    internal sealed class MacRemoteFolderFileSystem : IRemoteFolderFileSystem
    {
        public static MacRemoteFolderFileSystem Instance { get; } = new();

        public RemoteDriveKind DriveKind(string fullPath) => MacFiles.KindOf(fullPath);

        /// <summary>Mac 沒有 8.3 短檔名：存在就照原樣</summary>
        public string? LongPath(string fullPath) => Directory.Exists(fullPath) || File.Exists(fullPath) ? fullPath : null;

        public bool DirectoryExists(string path) => Directory.Exists(path);

        public string? FinalPath(string normalizedPath)
        {
            using var handle = MacFiles.Open(normalizedPath, out _);
            return handle.IsInvalid ? null : MacFiles.PathOf(handle);
        }
    }
}

namespace Myriagent.Sync
{
    /// <summary>守門員在 Mac 上碰檔案系統的部分；規則與順序在共用的 Sync/RemoteFileGuard.cs</summary>
    internal sealed partial class RemoteFileGuard
    {
        /// <summary>Mac 沒有磁碟代號：以整個路徑問它所在的磁碟</summary>
        private static string RootOf(string normalized) => normalized;

        private static bool SameDrive(string a, string b) => true;

        public static RemoteDriveKind QueryDriveKind(string root) => MacFiles.KindOf(root);

        private static SafeFileHandle OpenDirectory(string normalized, out string? failure)
        {
            var handle = MacFiles.Open(normalized, out var missing);
            failure = !handle.IsInvalid ? null : missing ? RemoteFileGuardReasons.NotFound : RemoteFileGuardReasons.Unreadable;
            return handle;
        }

        private static bool TryGetInfo(SafeFileHandle handle, out OpenedInfo info)
        {
            info = default;
            if (!MacFiles.TryStat(handle, out var directory, out var links, out var size, out var modified))
                return false;
            info = new OpenedInfo(directory, links, size, modified);
            return true;
        }

        internal static string? GetFinalPath(SafeFileHandle handle) => MacFiles.PathOf(handle);

        /// <summary>Mac 沒有便宜的方法列出一個檔的所有名字：有硬連結的一律不給（要擋的是把禁止的檔換個名字連進工作資料夾）</summary>
        internal static IReadOnlyList<string>? ListLinkNames(string final, long linkCount) => null;

        internal static string? TryGetLongPath(string normalized) => File.Exists(normalized) || Directory.Exists(normalized) ? normalized : null;

        /// <summary>逐層看有沒有符號連結（一律不跟進）；<c>/tmp</c>、<c>/var</c>、<c>/etc</c> 在正規化時已經換成真正的位置</summary>
        internal static string? WalkReparsePoints(string normalized, bool directory)
        {
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return directory ? null : RemoteFileGuardReasons.NotFile;
            var current = string.Empty;
            for (var i = 0; i < segments.Length; i++)
            {
                current += "/" + segments[i];
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return RemoteFileGuardReasons.NotFound;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    return RemoteFileGuardReasons.Unreadable;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return RemoteFileGuardReasons.Reparse;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (i < segments.Length - 1)
                {
                    if (!isDirectory)
                        return RemoteFileGuardReasons.NotFound;
                }
                else if (isDirectory != directory)
                {
                    return directory ? RemoteFileGuardReasons.NotDirectory : RemoteFileGuardReasons.NotFile;
                }
            }

            return null;
        }

        public static bool IsAllowedReparsePoint(string path)
        {
            if (RemoteFileGuardRules.CheckSyntax(path, out var normalized) != null)
                return false;
            try
            {
                return (File.GetAttributes(normalized!) & FileAttributes.ReparsePoint) == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }
}

namespace Myriagent.Cli
{
    internal static partial class CliBinaryIdentityRules
    {
        /// <summary>執行檔的身分：磁碟＋inode＋大小＋修改時間（安裝程式換檔時 inode 一定會變）；跟進連結（~/.local/bin/claude 是指到版本檔的連結）</summary>
        public static unsafe CliFileStamp? TryReadStamp(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            using var handle = MacFiles.Open(path, out _);
            if (handle.IsInvalid)
                return null;
            return MacNative.ms_fd_stat((int)handle.DangerousGetHandle(), out var directory, out _, out var size, out var modified, out var device, out var inode) == 1 && directory == 0
                ? new CliFileStamp(device, inode, size, DateTime.UnixEpoch.AddTicks((long)(modified * TimeSpan.TicksPerSecond)))
                : null;
        }
    }
}
