using System.Diagnostics;
using Myriagent.Launch;

namespace Myriagent.RemoteExec;

/// <summary>
/// 包住一個遠端指令整棵程序樹的東西（Mac 的在 Myriagent.Mac/Platform/Launch.Mac.cs）：Windows 是工作物件——KILL_ON_JOB_CLOSE、
/// 裡面所有的程序限制成 Idle 等級（指令自己調不回去）
/// </summary>
internal sealed class RemoteExecJob : IDisposable
{
    private readonly SafeKernelHandle handle;

    private RemoteExecJob(SafeKernelHandle handle) => this.handle = handle;

    public static RemoteExecJob? Create()
        => LaunchNative.CreateJob(killOnJobClose: true, idlePriority: true) is { } handle ? new RemoteExecJob(handle) : null;

    public bool Add(Process process) => LaunchNative.AssignProcessToJobObject(handle, process.SafeHandle);

    /// <summary>結束整棵樹；做不到回 false</summary>
    public bool Terminate() => LaunchNative.TerminateJobObject(handle, 1);

    public void Dispose() => handle.Dispose();
}
