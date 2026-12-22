using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Core;

/// <summary>
/// 桌面的記憶體回收方式（Myriagent.csproj 的 ServerGarbageCollection 與四個 RuntimeHostConfigurationOption）：工作站式在載入大對話時連續停住 UI 執行緒，
/// 伺服器式不限制堆數時在核心很多的電腦上開到每個核心一個堆，平常每次停好幾百毫秒。
/// 執行時才讀這個設定，拿掉了建置與其他測試都不會發現
/// </summary>
public class GarbageCollectionModeTests
{
    [Fact]
    public void 桌面的建置輸出是伺服器式而且並行的回收()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Myriagent.runtimeconfig.json");
        var properties = (JObject)JObject.Parse(File.ReadAllText(path))["runtimeOptions"]!["configProperties"]!;

        Assert.True((bool?)properties["System.GC.Server"]);
        Assert.True((bool?)properties["System.GC.Concurrent"]);
    }

    /// <summary>四個值少一個都會變差：堆數不固定會開到每個核心一個、綁核心要等那個核心有空、空間不限制時次數少但一次停好幾百毫秒</summary>
    [Fact]
    public void 伺服器式回收固定八個堆_不綁核心_新物件的空間有上限()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Myriagent.runtimeconfig.json");
        var properties = (JObject)JObject.Parse(File.ReadAllText(path))["runtimeOptions"]!["configProperties"]!;

        Assert.Equal(8, (int?)properties["System.GC.HeapCount"]);
        Assert.True((bool?)properties["System.GC.NoAffinitize"]);
        Assert.Equal(8 * 1024 * 1024, (int?)properties["System.GC.Gen0Size"]);
        Assert.Equal(8 * 1024 * 1024, (int?)properties["System.GC.Gen0MaxBudget"]);
    }

    [Fact]
    public void 對話裡用的輔助程式不跟著用伺服器式()
    {
        foreach (var name in new[] { "myriagent-remote", "myriagent-schedule" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, name + ".runtimeconfig.json");
            Assert.True(File.Exists(path), path);
            Assert.NotEqual(true, (bool?)JObject.Parse(File.ReadAllText(path)).SelectToken("runtimeOptions.configProperties['System.GC.Server']"));
        }
    }
}
