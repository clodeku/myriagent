using System.Diagnostics;
using Myriagent.Core;

namespace Myriagent.Tests.Core;

/// <summary>
/// 把程序降到最低的 CPU 優先權（真的開 cmd；不跳視窗）：降下去之後它才開的子程序沿用同一個等級
/// （遠端執行指令的工作物件設不成優先權限制時，靠這一點讓整棵程序樹都是最低優先權）
/// </summary>
public sealed class ProcessPriorityTests
{
    [Fact]
    public async Task 降成Idle_之後開的子程序沿用()
    {
        var psi = new ProcessStartInfo("cmd.exe", "/d /q")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = Process.Start(psi)!;
        try
        {
            ProcessPriority.TrySetIdle(process.Id).Should().BeTrue();
            process.Refresh();
            process.PriorityClass.Should().Be(ProcessPriorityClass.Idle);
            ProcessPriority.TrySetIdle(process.Id).Should().BeTrue("已經是了也算成功");

            // 降下去之後才開的子程序（cmd→PowerShell）：沒有另外指定優先權，沿用父程序的 Idle
            await process.StandardInput.WriteLineAsync("powershell -NoProfile -Command \"Write-Output ('child=' + (Get-Process -Id $PID).PriorityClass)\"");
            await process.StandardInput.WriteLineAsync("exit");
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60));
            output.Should().Contain("child=Idle");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void 沒有這個程序回false()
    {
        // 不拿「剛結束的程序」的 PID 來試：PID 會被重複使用，可能降到別人的程序
        ProcessPriority.TrySetIdle(-1).Should().BeFalse();
    }
}
