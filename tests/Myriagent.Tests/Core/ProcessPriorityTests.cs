using System.Diagnostics;
using System.Text.RegularExpressions;
using Myriagent.Core;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Core;

/// <summary>
/// 程序的 CPU 優先權（真的開 cmd；不跳視窗）。app 自己提高一級、它開的程式不跟著；把別的程序降到最低：降下去之後它才開的子程序沿用同一個等級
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

    /// <summary>電腦被代理的工作占滿時畫面照樣排得到處理器；代理的 CLI 與它們開的程式不能跟著提高（不然等於沒提高）</summary>
    [Fact]
    public async Task app自己提高一級_開出的子程序照舊是一般等級()
    {
        using var self = Process.GetCurrentProcess();
        var before = self.PriorityClass;
        try
        {
            self.PriorityClass = ProcessPriorityClass.Normal;
            ProcessPriority.TryRaiseSelf().Should().BeTrue();
            self.Refresh();
            self.PriorityClass.Should().Be(ProcessPriorityClass.AboveNormal);

            var psi = new ProcessStartInfo("powershell", "-NoProfile -Command \"Write-Output ('child=' + (Get-Process -Id $PID).PriorityClass)\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            };
            using var child = Process.Start(psi)!;
            (await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60))).Should().Contain("child=Normal");

            // 另外指定過的不動
            self.PriorityClass = ProcessPriorityClass.BelowNormal;
            ProcessPriority.TryRaiseSelf().Should().BeTrue();
            self.Refresh();
            self.PriorityClass.Should().Be(ProcessPriorityClass.BelowNormal);
        }
        finally
        {
            self.PriorityClass = before;
        }
    }

    /// <summary>
    /// 記憶體回收要等每一條正在跑的執行緒停下來才能開始：低優先權的那條在電腦很忙時排不到處理器，整個 app（含畫面）就一起停著等它。
    /// 背景的工作要讓路，靠放在別的執行緒、分段做、限制同時幾件，不靠降低執行緒的優先權
    /// </summary>
    [Fact]
    public void 桌面的執行緒不設低優先權()
    {
        var low = new Regex(@"ThreadPriority\.(BelowNormal|Lowest)");
        foreach (var project in new[] { "Myriagent", "Myriagent.Protocol" })
        {
            var root = Path.Combine(MyriagentHubExe.RepoRoot(), "src", project);
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\")))
                low.IsMatch(File.ReadAllText(file)).Should().BeFalse(file);
        }
    }

    [Fact]
    public void 沒有這個程序回false()
    {
        // 不拿「剛結束的程序」的 PID 來試：PID 會被重複使用，可能降到別人的程序
        ProcessPriority.TrySetIdle(-1).Should().BeFalse();
    }
}
