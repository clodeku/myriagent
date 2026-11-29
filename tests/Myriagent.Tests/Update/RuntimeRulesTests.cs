using Myriagent.Update;

namespace Myriagent.Tests.Update;

public sealed class RuntimeRulesTests
{
    private static ReleaseVersion V(string text)
    {
        ReleaseVersion.TryParse(text, out var v).Should().BeTrue();
        return v;
    }

    [Theory]
    [InlineData(new[] { "8.0.11", "10.0.2" }, "10.0.0", true)]
    [InlineData(new[] { "10.0.0" }, "10.0.0", true)]
    [InlineData(new[] { "9.0.5" }, "10.0.0", false)]
    [InlineData(new[] { "10.0.0-rc.2.25502.107" }, "10.0.0", false)]
    [InlineData(new[] { "10.1.0-preview.1" }, "10.0.0", true)]
    [InlineData(new string[0], "10.0.0", false)]
    public void 已安裝的版本有一個夠新就好_預覽版只算比它小的正式版(string[] installed, string required, bool expected)
        => RuntimeRules.Satisfies(installed, V(required)).Should().Be(expected);

    [Fact]
    public void 執行中的程序載入的框架資料夾被移除_回那一版_都在或沒有路徑回null()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\dotnet\shared\Microsoft.NETCore.App\10.0.14" };
        RuntimeRules.RemovedRuntime([@"C:\dotnet\shared\Microsoft.NETCore.App\10.0.14\"], present.Contains).Should().BeNull("結尾的分隔字元不影響");
        RuntimeRules.RemovedRuntime([@"C:\dotnet\shared\Microsoft.NETCore.App\10.0.14", @"C:\dotnet\shared\Microsoft.WindowsDesktop.App\10.0.13"], present.Contains)
            .Should().Be("10.0.13");
        RuntimeRules.RemovedRuntime([@"C:\dotnet\shared\Microsoft.NETCore.App\10.0.13\"], present.Contains).Should().Be("10.0.13");
        RuntimeRules.RemovedRuntime([null, "", "  "], _ => false).Should().BeNull("單一檔案發佈沒有組件路徑：不算");
        RuntimeRules.RemovedDetail("10.0.13").Should().Be("這台的 .NET 已更新，app 啟動時用的 10.0.13 已被移除，要重新啟動 app 才能安裝（閒置時會自動重新啟動）");
    }

    [Fact]
    public void 重新啟動起得來_兩個架構都有不比執行中舊的同主次版本_而且有hostfxr()
    {
        var running = new Version(10, 0, 14);
        // 2026-11-28 實例的幾個時刻：舊的都移除了、核心先裝好、Desktop Runtime 裝好、最後 hostfxr
        RuntimeRules.ReplacementReady(running, [], [], hostResolver: false).Should().BeFalse("全部移除、新的還沒裝");
        RuntimeRules.ReplacementReady(running, ["10.0.15"], [], hostResolver: false).Should().BeFalse("只有核心");
        RuntimeRules.ReplacementReady(running, ["10.0.15"], ["10.0.15"], hostResolver: false).Should().BeFalse("還沒有 hostfxr");
        RuntimeRules.ReplacementReady(running, ["10.0.15"], ["10.0.15"], hostResolver: true).Should().BeTrue();

        RuntimeRules.ReplacementReady(running, ["8.0.34", "9.0.23", "10.0.14"], ["10.0.14"], true).Should().BeTrue("同一版還在（只移除了另一個架構時不會走到這裡）也算");
        RuntimeRules.ReplacementReady(running, ["10.0.15"], ["9.0.23", "8.0.34"], true).Should().BeFalse("WindowsDesktop 只有別的主版本");
        RuntimeRules.ReplacementReady(running, ["10.0.13"], ["10.0.13"], true).Should().BeFalse("比執行中的舊：不確定起得來，寧可不重新啟動");
        RuntimeRules.ReplacementReady(running, ["10.1.0"], ["10.1.0"], true).Should().BeFalse("次版本不同不會自動往上用");
        RuntimeRules.ReplacementReady(running, ["11.0.0-preview.1.26100.1", "x"], ["11.0.0-preview.1.26100.1"], true).Should().BeFalse("預覽版、讀不懂的不算");
    }

    [Fact]
    public void 真的探測_這台執行測試的NET是裝好的()
    {
        // 測試主機用的就是共用的 .NET（核心＋WindowsDesktop）：從載入的組件往上找得到安裝位置、兩個架構與 hostfxr 都在
        var probe = new RegistryRuntimeProbe();
        probe.RemovedRuntime.Should().BeNull();
        probe.ReplacementReady.Should().BeTrue();
    }

    [Fact]
    public void 新的NET連續裝好滿一段時間才算穩定()
    {
        var now = new DateTime(2026, 11, 28, 2, 57, 0);
        var settle = AppUpdateRestartRules.RuntimeSettle;
        AppUpdateRestartRules.RuntimeSettled(null, now, settle).Should().BeFalse("還沒看到裝好");
        AppUpdateRestartRules.RuntimeSettled(now - settle + TimeSpan.FromSeconds(1), now, settle).Should().BeFalse();
        AppUpdateRestartRules.RuntimeSettled(now - settle, now, settle).Should().BeTrue();
        AppUpdateRestartRules.RuntimeSettled(now, now, TimeSpan.Zero).Should().BeTrue("端到端不等");
    }
}
