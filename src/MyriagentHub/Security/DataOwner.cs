using System.Runtime.InteropServices;

namespace MyriagentHub.Security;

/// <summary>
/// Mac 上管理指令以 root 執行，它建立的檔是 root 的，服務帳號就寫不了（Windows 是資料夾的權限會被繼承，沒有這個問題）：
/// 還原資料庫之後把新檔的擁有者改成資料根的擁有者（服務帳號）
/// </summary>
internal static class DataOwner
{
    public static void Adopt(string root, IEnumerable<string> paths)
    {
        if (OperatingSystem.IsWindows() || geteuid() != 0)
            return;
        var (uid, gid) = OwnerOf(root);
        foreach (var path in paths)
        {
            if (lchown(path, uid, gid) != 0)
                throw new IOException($"改不了擁有者：{path}（errno {Marshal.GetLastPInvokeError()}）");
        }
    }

    private static (uint Uid, uint Gid) OwnerOf(string path)
    {
        // ATTR_CMN_OWNERID | ATTR_CMN_GRPID：回傳的緩衝是長度（uint32）、uid、gid
        var request = new AttrList { BitmapCount = 5, CommonAttr = 0x00008000 | 0x00010000 };
        var buffer = new uint[3];
        if (getattrlist(path, ref request, buffer, (nuint)(buffer.Length * sizeof(uint)), 0) != 0)
            throw new IOException($"讀不到擁有者：{path}（errno {Marshal.GetLastPInvokeError()}）");
        return (buffer[1], buffer[2]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttrList
    {
        public ushort BitmapCount;
        public ushort Reserved;
        public uint CommonAttr;
        public uint VolAttr;
        public uint DirAttr;
        public uint FileAttr;
        public uint ForkAttr;
    }

    [DllImport("libSystem.dylib")]
    private static extern uint geteuid();

    [DllImport("libSystem.dylib", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int lchown(string path, uint owner, uint group);

    [DllImport("libSystem.dylib", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int getattrlist(string path, ref AttrList attributes, [Out] uint[] buffer, nuint size, uint options);
}
