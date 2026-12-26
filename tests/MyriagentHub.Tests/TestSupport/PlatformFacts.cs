namespace MyriagentHub.Tests.TestSupport;

/// <summary>
/// 只有 Windows 才有的行為（ACL、DPAPI、開著的檔刪不掉、PowerShell 腳本、磁碟代號的路徑）：同一批測試也在 Mac 上跑（tools/mac/Test-MacHub.ps1），
/// 在那裡略過這些。兩個平台都要成立的不要標
/// </summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "只有 Windows 有這個行為";
    }
}

/// <inheritdoc cref="WindowsFactAttribute"/>
internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "只有 Windows 有這個行為";
    }
}

/// <summary>只在 Mac 上才測得到的（系統呼叫）</summary>
internal sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "只在 Mac 上測";
    }
}
