using Myriagent.Remote;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Protocol.Remote;

/// <summary>同步對話框排版（DeviceLayoutRules；2026-12-07）：版面的白名單與分頁 id 的對應、合併到這台的版面、伺服器的投影</summary>
public sealed class DeviceLayoutRulesTests
{
    private const string W1 = "0123456789abcdef0123456789abcdef";
    private const string W2 = "fedcba9876543210fedcba9876543210";
    private const string W3 = "00000000000000000000000000000003";

    private static JObject Layout(string json) => JObject.Parse(json);

    [Fact]
    public void 只留同步要用的鍵_分頁照對應換掉_對不上與重複的丟掉()
    {
        var budget = DeviceLayoutRules.MaxTabs;
        var source = Layout($$"""
        {
          "panes": [
            { "id": "p1", "tabs": ["a", "b", "x", "a"], "active": "x", "tabsSide": "left", "tabsWidth": 233.6 },
            { "id": "p2", "tabs": ["c", "b"], "active": "c", "tabsSide": "top", "tabsWidth": "寬" },
            { "id": "p1", "tabs": ["d"] },
            { "id": "壞掉的 id", "tabs": ["d"] },
            "不是物件"
          ],
          "focusedPane": "p2", "sidebarCollapsed": true, "view": "dashboard", "monitor": "closed",
          "historyScope": "local", "historyDevice": "d_X", "extra": 1
        }
        """);
        var map = new Dictionary<string, string> { ["a"] = "A", ["b"] = "B", ["c"] = "C", ["d"] = "D" };

        var clean = DeviceLayoutRules.Clean(source, id => map.TryGetValue(id, out var v) ? v : null, ref budget)!;

        var panes = (JArray)clean["panes"]!;
        panes.Should().HaveCount(2, "重複與不合格的窗格 id 丟掉");
        panes[0]!["tabs"]!.Values<string>().Should().Equal("A", "B");
        panes[0]!["active"]!.Type.Should().Be(JTokenType.Null, "作用中的分頁對不上就沒有");
        panes[0]!.Value<string>("tabsSide").Should().Be("left");
        panes[0]!.Value<double>("tabsWidth").Should().Be(234);
        panes[1]!["tabs"]!.Values<string>().Should().Equal(new[] { "C" }, "另一個窗格已經有的分頁不重複");
        panes[1]!.Value<string>("active").Should().Be("C");
        panes[1]!["tabsSide"].Should().BeNull("只收 left");
        panes[1]!["tabsWidth"].Should().BeNull();
        clean.Value<string>("focusedPane").Should().Be("p2");
        clean.Value<bool>("sidebarCollapsed").Should().BeTrue();
        clean.Value<string>("view").Should().Be("dashboard");
        clean.Value<string>("monitor").Should().Be("closed");
        clean.Properties().Select(p => p.Name).Should().BeEquivalentTo(DeviceLayoutRules.SyncedKeys, "電腦篩選與不認得的鍵不帶");
        budget.Should().Be(DeviceLayoutRules.MaxTabs - 3);
    }

    [Fact]
    public void 不認得的檢視與面板偏好_聚焦的窗格不在_都不帶()
    {
        var budget = DeviceLayoutRules.MaxTabs;
        var clean = DeviceLayoutRules.Clean(Layout("""{ "panes": [{ "id": "p1", "tabs": [] }], "focusedPane": "p9", "view": "secret", "monitor": "half", "sidebarCollapsed": "yes" }"""),
            id => id, ref budget)!;
        clean.Properties().Select(p => p.Name).Should().Equal("panes");
        DeviceLayoutRules.Clean(new JArray(), id => id, ref budget).Should().BeNull();
    }

    [Fact]
    public void 一份排版_視窗與分頁有上限_形狀不對整份不收()
    {
        DeviceLayoutRules.CleanWindows(null, id => id).Should().BeNull();
        DeviceLayoutRules.CleanWindows(new JArray(), id => id).Should().BeNull();
        DeviceLayoutRules.CleanWindows(new JArray(new JObject(), "不是物件"), id => id).Should().BeNull();

        var many = new JArray(Enumerable.Range(0, DeviceLayoutRules.MaxWindows + 3).Select(_ => new JObject { ["panes"] = new JArray() }));
        DeviceLayoutRules.CleanWindows(many, id => id)!.Should().HaveCount(DeviceLayoutRules.MaxWindows);

        // 分頁合計最多 MaxTabs：後面的視窗分不到
        var bigPane = new JObject { ["id"] = "p1", ["tabs"] = new JArray(Enumerable.Range(0, DeviceLayoutRules.MaxTabsPerPane).Select(i => $"t{i}")) };
        var windows = new JArray(Enumerable.Range(0, 5).Select(w => new JObject
        {
            ["panes"] = new JArray(new JObject { ["id"] = "p1", ["tabs"] = new JArray(Enumerable.Range(0, DeviceLayoutRules.MaxTabsPerPane + 5).Select(i => $"w{w}-{i}")) }),
        }));
        var clean = DeviceLayoutRules.CleanWindows(windows, id => id)!;
        DeviceLayoutRules.TabIds(clean).Should().HaveCount(DeviceLayoutRules.MaxTabs);
        clean[0]["panes"]![0]!["tabs"]!.Should().HaveCount(DeviceLayoutRules.MaxTabsPerPane, "每個窗格也有上限");
        bigPane.Should().NotBeNull();
    }

    [Fact]
    public void 合併到這台_換掉同步的鍵_電腦篩選與其他鍵留這台的_來源沒有的鍵拿掉()
    {
        var current = Layout("""{ "panes": [{ "id": "old", "tabs": ["x"] }], "view": "chat", "monitor": "open", "historyScope": "local", "historyDevice": "d_ME", "future": 7 }""");
        var incoming = Layout("""{ "panes": [{ "id": "p1", "tabs": ["a"], "active": "a" }], "focusedPane": "p1", "sidebarCollapsed": false, "view": "dashboard" }""");

        var merged = DeviceLayoutRules.Merge(incoming, current);

        merged["panes"]![0]!.Value<string>("id").Should().Be("p1");
        merged.Value<string>("view").Should().Be("dashboard");
        merged.Value<string>("focusedPane").Should().Be("p1");
        merged["monitor"].Should().BeNull("來源沒選過電腦狀態面板：照網頁的預設");
        merged.Value<string>("historyScope").Should().Be("local");
        merged.Value<string>("historyDevice").Should().Be("d_ME");
        merged.Value<int>("future").Should().Be(7);
        current["panes"]![0]!.Value<string>("id").Should().Be("old", "不改呼叫端的物件");

        DeviceLayoutRules.Merge(incoming, null).Properties().Select(p => p.Name).Should().BeEquivalentTo("panes", "focusedPane", "sidebarCollapsed", "view");
    }

    [Fact]
    public void 伺服器的投影_分頁只收線上id_形狀不對丟掉()
    {
        var state = DeviceLayoutRules.State("lay-1", [
            Layout($$"""{ "panes": [{ "id": "p1", "tabs": ["{{W1}}", "not-a-wire-id", "{{W1.ToUpperInvariant()}}", "{{W2}}"], "active": "{{W2}}" }], "secret": "x" }"""),
            Layout($$"""{ "panes": [{ "id": "p1", "tabs": ["{{W3}}"] }] }"""),
        ], null);

        var projected = DeviceLayoutRules.Project(state)!;

        projected.Value<string>("type").Should().Be(DeviceLayoutRules.StateType);
        projected.Value<string>("requestId").Should().Be("lay-1");
        var windows = (JArray)projected["windows"]!;
        windows.Should().HaveCount(2);
        windows[0]!["panes"]![0]!["tabs"]!.Values<string>().Should().Equal(W1, W2);
        windows[0]!["secret"].Should().BeNull();
        projected["error"]!.Type.Should().Be(JTokenType.Null);

        var error = DeviceLayoutRules.Project(DeviceLayoutRules.State("lay-2", null, "那台沒有開著的視窗"))!;
        error["windows"]!.Type.Should().Be(JTokenType.Null);
        error.Value<string>("error").Should().Be("那台沒有開著的視窗");

        DeviceLayoutRules.Project(new JObject { ["type"] = DeviceLayoutRules.StateType, ["requestId"] = "x" }).Should().BeNull("沒有排版也沒有錯誤");
        DeviceLayoutRules.Project(new JObject { ["requestId"] = 5, ["windows"] = new JArray(new JObject()) }).Should().BeNull();
        DeviceLayoutRules.Project(new JObject { ["requestId"] = new string('r', 65), ["windows"] = new JArray(new JObject()) }).Should().BeNull();
        DeviceLayoutRules.Project(new JObject { ["windows"] = "不是陣列" }).Should().BeNull();
        DeviceLayoutRules.Project(new JObject { ["error"] = new string('e', DeviceLayoutRules.MaxErrorLength + 1) }).Should().BeNull();
    }

    [Fact]
    public void 結果的錯誤說明截短()
        => DeviceLayoutRules.State(null, null, new string('e', 500)).Value<string>("error").Should().HaveLength(DeviceLayoutRules.MaxErrorLength);
}
