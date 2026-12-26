using System.Diagnostics;
using Myriagent.Agents;
using Myriagent.Launch;
using Myriagent.Platform;

namespace Myriagent.RemoteExec;

/// <summary>包住一個遠端指令整棵程序樹（Windows 的是工作物件，見 RemoteExec/RemoteExecJob.cs）：每半秒記一次程序樹，停止時一起結束；優先權由開頭的 nice 給</summary>
internal sealed class RemoteExecJob : IDisposable
{
    private MacProcessGroup? group;
    private System.Threading.Timer? watch;

    public static RemoteExecJob? Create() => new();

    public bool Add(Process process)
    {
        if (MacProcess.Read(process.Id) is not { } info)
            return false;
        var added = group = new MacProcessGroup([new ProcessStamp(info.Pid, info.StartTicks)]);
        watch = new System.Threading.Timer(_ => added.Living(), null, 500, 500);
        return true;
    }

    public bool Terminate() => group?.Kill() == true;

    /// <summary>指令結束（或 app 結束）：留下來的子程序一起結束，同 Windows 的 KILL_ON_JOB_CLOSE</summary>
    public void Dispose()
    {
        watch?.Dispose();
        group?.Kill();
    }
}
