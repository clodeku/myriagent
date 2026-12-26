using System.ComponentModel;
using System.Diagnostics;

namespace Myriagent.Core;

/// <summary>
/// 程序的 CPU 優先權。
/// <para>
/// 自己提高一級（<see cref="TryRaiseSelf"/>）：代理常把整台電腦的核心占滿（建置、測試、算圖），畫面執行緒與每一條
/// 收 CLI 輸出的執行緒都要跟著排隊；記憶體回收還要等每一條正在跑的執行緒停下來才能開始，其中一條排不到處理器，整個 app 就一起停著等（一次可以到一兩秒）。app 自己平常只用一顆核心左右。
/// 只有 app 自己：CreateProcess 只讓子程序沿用 Idle 與 BelowNormal，代理的 CLI 與它們開的程式照舊是一般等級。
/// </para>
/// 降別的程序（<see cref="TrySetIdle"/>）：降到最低的 CPU 優先權（Idle 等級），只在別的程式不用 CPU 時才跑。之後它開的子程序沒有另外指定時繼承這個等級
/// （CreateProcess：父程序是 Idle 或 BelowNormal 時子程序預設沿用），所以降一個根程序就涵蓋之後整棵樹
/// </summary>
internal static class ProcessPriority
{
    /// <summary>這個程序提高到 AboveNormal；做不到（權限、群組原則）回 false、照舊用一般等級</summary>
    public static bool TryRaiseSelf()
    {
        // Mac 要系統管理員才能提高，而且子程序會跟著沿用；前景的 app 系統本來就優先
        if (OperatingSystem.IsMacOS())
            return true;
        try
        {
            using var self = Process.GetCurrentProcess();
            // 使用者或系統已經另外指定的（工作管理員設的、捷徑帶的）不動
            if (self.PriorityClass == ProcessPriorityClass.Normal)
                self.PriorityClass = ProcessPriorityClass.AboveNormal;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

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
