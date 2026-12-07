using System.ComponentModel;
using System.Diagnostics;

namespace Myriagent.Core;

/// <summary>
/// 把別的程序降到最低的 CPU 優先權（Idle 等級）：只在別的程式不用 CPU 時才跑。之後它開的子程序沒有另外指定時繼承這個等級
/// （CreateProcess：父程序是 Idle 或 BelowNormal 時子程序預設沿用），所以降一個根程序就涵蓋之後整棵樹
/// </summary>
internal static class ProcessPriority
{
    /// <summary>降成 Idle 等級；程序不在了、沒有權限回 false</summary>
    public static bool TrySetIdle(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.PriorityClass != ProcessPriorityClass.Idle)
                process.PriorityClass = ProcessPriorityClass.Idle;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }
}
