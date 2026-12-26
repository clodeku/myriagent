namespace Myriagent.Update;

/// <summary>
/// 套件的 zip 不帶執行權限（在 Windows 上打包，manifest 也只簽大小與雜湊）：Mac 解壓時照內容決定——程式與指令檔給執行權限，其他只能讀寫。
/// app 包的簽章不看權限，所以不影響簽章
/// </summary>
internal static class UnixModeRules
{
    private const UnixFileMode Data = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode Program = Data | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    public static UnixFileMode ModeOf(string path)
    {
        Span<byte> head = stackalloc byte[4];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        var read = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return IsProgram(head[..read]) ? Program : Data;
    }

    /// <summary>開頭是 <c>#!</c>（指令檔）或 Mach-O 的魔術數字（64 位元、小端序；或多種處理器合在一起的）</summary>
    public static bool IsProgram(ReadOnlySpan<byte> head)
        => head is [(byte)'#', (byte)'!', ..] or [0xCF, 0xFA, 0xED, 0xFE, ..] or [0xCA, 0xFE, 0xBA, 0xBE, ..];
}
