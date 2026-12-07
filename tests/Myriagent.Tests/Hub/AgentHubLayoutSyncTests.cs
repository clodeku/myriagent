using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Remote;
using Myriagent.Sync;
using Myriagent.Tests.Protocol.Remote;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 同步對話框排版（AgentHub.LayoutSync.cs；2026-12-07）：那台以 deviceLayout 回各視窗的版面（線上 id、草稿拿掉）；
/// 這台的 layoutApply 換回本機 id、存備份、改設定裡的版面、視窗多關少開、其餘重新載入，打到一半的字與有字的新對話草稿保住；
/// layoutRestore 放回備份（同時把目前的存成新的備份）。宿主是假的（不開真的視窗）
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubLayoutSyncTests
{
    private const string CommandId = "01J9QZ3K8M5R7T2V4W6X8Y0B";
    private const string Unknown = "abababababababababababababababab";

    private static int sequence;

    private sealed class Rig : IDisposable
    {
        public Rig(bool attachWindows = true)
        {
            H = new HubHarness();
            if (attachWindows)
                H.Ui.Invoke(() => H.Hub.AttachWindows(Windows));
            A = Attach("wa", WindowRules.PrimaryKey, primary: true);
            B = Attach("wb", "key-b", primary: false);
        }

        public HubHarness H { get; }

        public FakeWindowHost Windows { get; } = new();

        /// <summary>主視窗</summary>
        public FakeWindowView A { get; }

        /// <summary>另外開的視窗（settings.Windows 有它的設定）</summary>
        public FakeWindowView B { get; }

        private FakeWindowView Attach(string id, string key, bool primary)
        {
            if (!primary)
                H.Ui.Invoke(() => H.Settings.Windows.Add(new AppWindowState { Key = key }));
            var view = new FakeWindowView(id, key, primary);
            H.Ui.Invoke(() => H.Hub.AttachView(view));
            return view;
        }

        /// <summary>各視窗回輸入框的字（draftSnapshotRequest → draftSnapshot）</summary>
        public async Task AnswerSnapshotAsync(IReadOnlyDictionary<string, string> texts)
        {
            JObject? request = null;
            await H.WaitUntilAsync(() => (request = A.Last("draftSnapshotRequest")) != null, "中樞先向各視窗要輸入框的字");
            var drafts = texts.Select(kv => new { conversationId = kv.Key, text = kv.Value }).ToArray();
            foreach (var view in new FakeView[] { H.Main, A, B })
                H.Command(view, "draftSnapshot", new { requestId = request!.Value<string>("requestId"), drafts });
        }

        public void Dispose() => H.Dispose();
    }

    private static JObject Pane(string id, params string[] tabs) => new() { ["id"] = id, ["tabs"] = new JArray(tabs), ["active"] = tabs.FirstOrDefault() };

    private static JObject Layout(params JObject[] panes) => new() { ["panes"] = new JArray(panes) };

    private static string Wire(string id) => ConversationIds.ToWire(id)!;

    private static IEnumerable<string> TabsOf(JObject? layout, int pane = 0) => layout!["panes"]![pane]!["tabs"]!.Values<string>()!;

    // ───────────────────────────── 那台 ─────────────────────────────

    [Fact]
    public async Task 那台_回各視窗的版面_分頁是線上id_草稿與不在的對話拿掉_閘門要可以操作()
    {
        using var r = new Rig();
        var h = r.H;
        var (c1, _) = h.StartConversation(r.A, h.Claude);
        var (c2, _) = h.StartConversation(r.B, h.Claude);
        var draft = h.NewConversation(r.A, h.Claude);
        h.Ui.Invoke(() =>
        {
            var main = Layout(Pane("p1", c1, draft, Unknown));
            main["historyScope"] = "local";
            main["view"] = "chat";
            h.Settings.Layout = main;
            h.Settings.FindWindow("key-b")!.Layout = Layout(Pane("p1", c2));
        });
        var outputs = new List<JObject>();

        AllowControl(h, SyncSettings.LevelView);
        (await RemoteAsync(h, outputs)).State.Should().Be(RemoteResultStates.Rejected, "只能看的政策不回");
        outputs.Should().BeEmpty();

        AllowControl(h);
        var done = await RemoteAsync(h, outputs);
        done.State.Should().Be(RemoteResultStates.Done, done.Message);
        var state = outputs.Should().ContainSingle(o => o.Value<string>("type") == DeviceLayoutRules.StateType).Subject;
        state.Value<string>("requestId").Should().Be("lay-r");
        var windows = (JArray)state["windows"]!;
        windows.Should().HaveCount(2);
        TabsOf((JObject)windows[0]).Should().Equal(Wire(c1));
        windows[0]!.Value<string>("view").Should().Be("chat");
        windows[0]!["historyScope"].Should().BeNull("電腦篩選不帶");
        TabsOf((JObject)windows[1]).Should().Equal(Wire(c2));
    }

    // ───────────────────────────── 這台：套用 ─────────────────────────────

    [Fact]
    public async Task 套用_換回本機id_存備份_視窗沿用重新載入_多的新開_打到一半的字與有字的草稿保住()
    {
        using var r = new Rig();
        var h = r.H;
        var (c1, _) = h.StartConversation(r.A, h.Claude);
        var (c2, _) = h.StartConversation(r.B, h.Claude);
        var (c3, _) = h.StartConversation(r.A, h.Claude);
        var kept = h.NewConversation(r.A, h.Claude);
        var empty = h.NewConversation(r.B, h.Claude);
        JObject oldMain = null!;
        h.Ui.Invoke(() =>
        {
            oldMain = Layout(Pane("p1", c1, c3, kept));
            oldMain["historyScope"] = "local";
            oldMain["monitor"] = "open";
            h.Settings.Layout = (JObject)oldMain.DeepClone();
            h.Settings.FindWindow("key-b")!.Layout = Layout(Pane("p1", c2, empty));
        });
        var main = Layout(Pane("p1", Wire(c2), Unknown), Pane("p2", Wire(c1)));
        main["focusedPane"] = "p2";
        main["view"] = "chat";
        var windows = new JArray(main, Layout(Pane("p1", Wire(c3))), Layout(Pane("p1")));

        h.Command(r.A, "layoutApply", new { source = "PC-1", windows });
        await r.AnswerSnapshotAsync(new Dictionary<string, string> { [kept] = "新對話打到一半", [c1] = "c1 打到一半" });
        await h.WaitUntilAsync(() => r.Windows.Reloaded.Count == 2, "沿用的兩個視窗重新載入");

        r.Windows.Reloaded.Should().Equal(r.A.Id, r.B.Id);
        r.Windows.PlacementsRemembered.Should().Be(1, "備份之前先記下另外開的視窗的位置");
        r.Windows.Closed.Should().BeEmpty();
        var opened = r.Windows.LayoutOpened.Should().ContainSingle().Subject;
        opened.Placement.Should().BeNull("套用別台的排版：新開的視窗從主視窗錯開");
        TabsOf(opened.Layout).Should().BeEmpty();

        h.Ui.Invoke(() =>
        {
            var layout = h.Settings.Layout!;
            TabsOf(layout).Should().Equal(c2);
            TabsOf(layout, 1).Should().Equal(c1);
            layout.Value<string>("focusedPane").Should().Be("p2");
            layout.Value<string>("historyScope").Should().Be("local", "側欄的電腦篩選留這台的");
            layout["monitor"].Should().BeNull("來源沒選過電腦狀態面板");
            TabsOf(h.Settings.FindWindow("key-b")!.Layout).Should().Equal(c3);

            var backup = h.Settings.LayoutBackup!;
            backup.Source.Should().Be("PC-1");
            JToken.DeepEquals(backup.Layout, oldMain).Should().BeTrue("備份是套用之前這台的版面");
            backup.Windows.Should().ContainSingle().Which.Key.Should().Be("key-b");
            TabsOf(backup.Windows[0].Layout).Should().Equal(c2, empty);
        });

        // 重新載入之前，舊頁面送來的版面不存
        h.Command(r.A, "layout", new { layout = Layout(Pane("p1", c1, c3)) });
        h.Ui.Invoke(() => TabsOf(h.Settings.Layout).Should().Equal(c2));

        // 主視窗重新載入：保住的草稿由 init 的 restoredDrafts 列出、接著送 conversation（帶打到一半的字），再給提示
        var mark = r.A.Mark();
        h.Command(r.A, "ready");
        var init = r.A.Messages("init", mark).Should().ContainSingle().Subject;
        init["restoredDrafts"]!.Values<string>().Should().Contain(kept);
        init["layoutBackup"]!.Value<string>("source").Should().Be("PC-1");
        TabsOf((JObject)init["layout"]!).Should().Equal(c2);
        r.A.Messages("conversation", mark, kept).Should().ContainSingle().Which.Value<string>("draft").Should().Be("新對話打到一半");
        var toast = r.A.Messages("toast", mark).Should().ContainSingle(t => t.Value<string>("level") == "success").Subject;
        toast.Value<string>("text").Should().Contain("已套用「PC-1」的對話框排版").And.Contain("1 個這台看不到").And.Contain("回復上一個排版");

        // 重新載入之後的版面照常存；正式對話打到一半的字在開啟時填回
        h.Command(r.A, "layout", new { layout = Layout(Pane("p1", c2, c1)) });
        h.Ui.Invoke(() => TabsOf(h.Settings.Layout).Should().Equal(c2, c1));
        var markOpen = r.A.Mark();
        h.Command(r.A, "open", new { conversationId = c1 });
        r.A.Messages("conversation", markOpen, c1).Should().ContainSingle().Which.Value<string>("draft").Should().Be("c1 打到一半");

        // 另一個視窗重新載入：沒有字的草稿照常丟掉；保住的那個照樣在
        h.Command(r.B, "ready");
        h.Conversation(empty).Should().BeNull("沒有字的新對話草稿不保住");
        h.Conversation(kept).Should().NotBeNull();
    }

    [Fact]
    public async Task 套用的視窗比這台少_多的視窗關掉()
    {
        using var r = new Rig();
        var h = r.H;
        var (c1, _) = h.StartConversation(r.A, h.Claude);

        h.Command(r.A, "layoutApply", new { source = "PC-2", windows = new JArray(Layout(Pane("p1", Wire(c1)))) });
        await r.AnswerSnapshotAsync(new Dictionary<string, string>());
        await h.WaitUntilAsync(() => r.Windows.Reloaded.Count == 1, "主視窗重新載入");

        r.Windows.Closed.Should().Equal(r.B.Id);
        r.Windows.LayoutOpened.Should().BeEmpty();
        h.Ui.Invoke(() => h.Settings.LayoutBackup!.Windows.Should().ContainSingle("關掉的視窗也在備份裡，回復時開回來"));
    }

    // ───────────────────────────── 這台：回復 ─────────────────────────────

    [Fact]
    public async Task 回復_放回備份_關掉的視窗照備份的位置開回來_目前的存成新的備份()
    {
        using var r = new Rig();
        var h = r.H;
        var (c1, _) = h.StartConversation(r.A, h.Claude);
        var (c2, _) = h.StartConversation(r.A, h.Claude);
        var (c3, _) = h.StartConversation(r.A, h.Claude);
        var place = new WindowPlacementInfo { X = 40, Y = 50, Width = 900, Height = 700 };
        var savedAt = DateTimeOffset.Now.AddMinutes(-5);
        h.Ui.Invoke(() =>
        {
            h.Settings.Layout = Layout(Pane("p1", c3));
            h.Settings.FindWindow("key-b")!.Layout = Layout(Pane("p1", c1));
            h.Settings.LayoutBackup = new LayoutBackup
            {
                SavedAt = savedAt,
                Source = "PC-1",
                Layout = Layout(Pane("p1", c1)),
                Windows =
                [
                    new AppWindowState { Key = "key-b", Layout = Layout(Pane("p1", c2)) },
                    new AppWindowState { Key = "key-c", Placement = place, Layout = Layout(Pane("p1", c3, Unknown)) },
                ],
            };
        });

        h.Command(r.A, "layoutRestore");
        await r.AnswerSnapshotAsync(new Dictionary<string, string>());
        await h.WaitUntilAsync(() => r.Windows.Reloaded.Count == 2, "沿用的兩個視窗重新載入");

        var opened = r.Windows.LayoutOpened.Should().ContainSingle().Subject;
        opened.Placement.Should().BeSameAs(place, "回復時新開的視窗用備份的位置");
        TabsOf(opened.Layout).Should().Equal(new[] { c3 }, "已經不在的對話拿掉");
        h.Ui.Invoke(() =>
        {
            TabsOf(h.Settings.Layout).Should().Equal(c1);
            TabsOf(h.Settings.FindWindow("key-b")!.Layout).Should().Equal(c2);
            var backup = h.Settings.LayoutBackup!;
            backup.Source.Should().BeNull("回復時存的備份沒有來源");
            TabsOf(backup.Layout).Should().Equal(new[] { c3 }, "目前的排版存成新的備份：再回復一次就換回來");
        });

        var mark = r.A.Mark();
        h.Command(r.A, "ready");
        r.A.Messages("toast", mark).Should().ContainSingle(t => t.Value<string>("level") == "success")
            .Which.Value<string>("text").Should().Contain("已回復套用「PC-1」之前的排版");
    }

    // ───────────────────────────── 不套用的情況 ─────────────────────────────

    [Fact]
    public void 沒有備份不能回復_格式不對不套用_不是完整視窗不處理_init沒有備份是null()
    {
        using var r = new Rig();
        var h = r.H;
        var mark = r.A.Mark();
        h.Command(r.A, "ready");
        r.A.Messages("init", mark).Should().ContainSingle().Which["layoutBackup"]!.Type.Should().Be(JTokenType.Null);

        h.Command(r.A, "layoutRestore");
        r.A.Messages("toast", mark).Should().ContainSingle(t => t.Value<string>("text") == "沒有可以回復的排版");

        h.Command(r.A, "layoutApply", new { source = "PC-1", windows = "不是陣列" });
        r.A.Messages("toast", mark).Should().Contain(t => t.Value<string>("text")!.Contains("格式不對"));

        var markMain = h.Main.Mark();
        h.Command(h.Main, "layoutApply", new { windows = new JArray(Layout(Pane("p1"))) });
        h.Command(h.Main, "layoutRestore");
        h.Main.Messages("toast", markMain).Should().BeEmpty("不是完整視窗的檢視（遠端、測試的一般檢視）不處理");
        r.A.Messages("draftSnapshotRequest", mark).Should().BeEmpty();
    }

    [Fact]
    public void 沒有接上視窗宿主_說明不能套用()
    {
        using var r = new Rig(attachWindows: false);
        var mark = r.A.Mark();
        r.H.Command(r.A, "layoutApply", new { windows = new JArray(Layout(Pane("p1"))) });
        r.A.Messages("toast", mark).Should().ContainSingle(t => t.Value<string>("text") == "這個視窗不能套用排版");
    }

    private static void AllowControl(HubHarness h, string level = SyncSettings.LevelControl)
        => h.Ui.Invoke(() =>
        {
            h.Settings.Sync.RemoteControlLevel = level;
            h.Settings.Sync.RemotePaused = false;
        });

    private static Task<RemoteOutcome> RemoteAsync(HubHarness h, List<JObject> outputs)
    {
        var command = new JObject { ["cmd"] = RemoteCommandCatalog.DeviceLayout, ["deviceId"] = RemoteSamples.DeviceId, ["requestId"] = "lay-r" };
        var context = new RemoteViewContext(CommandId + Interlocked.Increment(ref sequence), RemoteSamples.DeviceId, null, null, 1, false, null, 2_000, false,
            RemoteNotifyRules.IssuerDisplay("device", "LAPTOP"));
        return h.Ui.Invoke(() => h.Hub.ExecuteRemoteAsync(context, command, o => outputs.Add(o))).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
