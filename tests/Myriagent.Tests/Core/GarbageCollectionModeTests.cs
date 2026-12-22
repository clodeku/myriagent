using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Core;

/// <summary>
/// 桌面的記憶體回收方式（Myriagent.csproj 的 ServerGarbageCollection）：工作站式在開久了、有好幾 GB 活著的物件時，每次回收都停住 UI 執行緒。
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
