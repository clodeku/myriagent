using Myriagent.Core;
using Myriagent.Remote;
using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

// 同步對話框排版（2026-12-07 使用者要求：電腦狀態面板的電腦選單「同步對話框排版到這台」，把那台所有視窗的窗格、分頁與開啟狀態同步過來，
// 每一台電腦都用得到習慣的排列；也要能回到上一個排版；web-protocol 的 deviceLayout／layoutApply／layoutRestore、sync-protocol 14.22）。
// 那台：遠端指令 deviceLayout（型錄的 Device、層級 1）回 deviceLayoutState——設定裡主視窗與另外開的視窗的版面，分頁換成線上 id、
// 草稿與臨時對話拿掉（DeviceLayoutRules.Clean）。
// 這台：網頁拿到之後送 layoutApply，中樞把分頁換回這台的對話 id（這台看不到的丟掉），先向各視窗要輸入框的字（同 app 更新的
// draftSnapshotRequest），存一份這台原本的排版（settings 的 LayoutBackup），改設定裡各視窗的版面（DeviceLayoutRules.Merge：側欄歷史的電腦篩選
// 留這台的），視窗多的關掉、少的開新的，其餘的網頁重新載入（init 帶新的版面）。打到一半的字由 PostConversation 的 draft 填回；有字或有附件的
// 新對話草稿不丟，主視窗重新載入後放回（init 的 restoredDrafts，同 app 更新）。layoutRestore 照同一條路放回備份（同時把目前的存成新的備份，
// 所以可以來回切換）。視窗位置：主視窗不動、新開的視窗從主視窗錯開（回復時用備份的位置）。只有接上視窗宿主（AttachWindows）才做
internal sealed partial class AgentHub
{
    /// <summary>向各視窗要輸入框文字的時限（同 app 更新）</summary>
    internal static readonly TimeSpan LayoutDraftSnapshotTimeout = TimeSpan.FromSeconds(3);

    /// <summary>正在套用排版（一次只做一個）</summary>
    private bool layoutApplying;

    /// <summary>
    /// 網頁重新載入中、還沒再送 ready 的視窗（值是開始的 TickCount64）：舊頁面送來的 layout 不存（會蓋掉剛套用的版面）。
    /// 最多擋 <see cref="LayoutReloadHold"/>：重新載入沒成功（網頁沒再送 ready）時之後的版面照常存
    /// </summary>
    private readonly Dictionary<string, long> layoutReloadingViews = new(StringComparer.Ordinal);

    /// <summary>重新載入中不存版面的上限</summary>
    internal static readonly TimeSpan LayoutReloadHold = TimeSpan.FromSeconds(30);

    /// <summary>這個視窗送來的 layout 是不是重新載入之前的舊頁面送的（不存）</summary>
    private bool LayoutFromStalePage(string viewId)
    {
        if (!layoutReloadingViews.TryGetValue(viewId, out var since))
            return false;
        if (Environment.TickCount64 - since < (long)LayoutReloadHold.TotalMilliseconds)
            return true;
        layoutReloadingViews.Remove(viewId);
        return false;
    }

    /// <summary>套用排版時保住的新對話草稿（有字或有附件）：主視窗重新載入後放回</summary>
    private readonly List<string> layoutKeptDrafts = new();

    /// <summary>主視窗重新載入後給的提示（套用了誰的排版、略過幾個分頁）</summary>
    private string? layoutAppliedNotice;

    private void RegisterLayoutRemoteHandlers(List<IRemoteCommandHandler> into) => into.Add(new LayoutRemoteHandler(this));

    /// <summary>init 的 layoutBackup：有可以回復的排版時是 {at（Unix 毫秒）, source（換成了哪台；回復時存的是 null）}</summary>
    private JToken LayoutBackupInfo()
        => settings.LayoutBackup is { } b
            ? new JObject { ["at"] = b.SavedAt.ToUnixTimeMilliseconds(), ["source"] = b.Source is null ? JValue.CreateNull() : new JValue(b.Source) }
            : JValue.CreateNull();

    // ───────────────────────────── 那台：回自己的排版 ─────────────────────────────

    /// <summary>
    /// 這台各視窗的版面（第一個是主視窗）：設定裡存的（網頁改了 300 毫秒內就存），分頁換成線上 id，
    /// 草稿、臨時對話與不在的對話拿掉
    /// </summary>
    internal List<JObject> ExportLayoutWindows()
    {
        var sources = new List<JObject?> { settings.Layout };
        sources.AddRange(settings.Windows.Select(w => w.Layout));
        var budget = DeviceLayoutRules.MaxTabs;
        var result = new List<JObject>();
        foreach (var layout in sources.Take(DeviceLayoutRules.MaxWindows))
            result.Add(DeviceLayoutRules.Clean(layout ?? new JObject(), ExportTabId, ref budget) ?? new JObject { ["panes"] = new JArray() });
        return result;
    }

    private string? ExportTabId(string id)
        => conversations.TryGetValue(id, out var c) && !c.IsDraft && c.Meta.Ephemeral != true ? ConversationIds.ToWire(c.Meta.Id) : null;

    private sealed class LayoutRemoteHandler(AgentHub hub) : IRemoteCommandHandler
    {
        public bool TryHandle(RemoteViewContext context, IAgentView view, string cmd, JObject command)
        {
            if (cmd != RemoteCommandCatalog.DeviceLayout)
                return false;
            if (!context.Authorized)
            {
                context.Reject(RemoteResultCodes.Invalid, "這個指令沒有經過這台電腦的遠端操作檢查", RemoteGateSteps.Handler);
                return true;
            }

            var requestId = command["requestId"] is JValue { Type: JTokenType.String, Value: string r } ? r : null;
            var windows = hub.ExportLayoutWindows();
            Log.Info($"電腦選單：其他電腦讀了這台的對話框排版（{windows.Count} 個視窗、{DeviceLayoutRules.TabIds(windows).Count} 個分頁）");
            context.Complete(DeviceLayoutRules.State(requestId, windows, null));
            return true;
        }
    }

    // ───────────────────────────── 這台：套用、回復 ─────────────────────────────

    /// <summary>網頁的 layoutApply：把另一台的排版（分頁是線上 id）套用到這台</summary>
    private void LayoutApplyCommand(IAgentView view, JObject command)
    {
        if (!WindowRules.IsWindow(view))
            return;
        var source = command["source"] is JValue { Type: JTokenType.String, Value: string s } && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        if (source is { Length: > 100 })
            source = source[..100];
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in conversations.Values)
        {
            if (!c.IsDraft && c.Meta.Ephemeral != true && ConversationIds.ToWire(c.Meta.Id) is { } wire)
                map.TryAdd(wire, c.Meta.Id);
        }
        var incoming = DeviceLayoutRules.CleanWindows(command["windows"], id => ConversationIds.IsWireId(id) ? id : null);
        var windows = DeviceLayoutRules.CleanWindows(command["windows"], id => map.TryGetValue(id, out var local) ? local : null);
        if (incoming is null || windows is null)
        {
            Toast("收到的排版格式不對，沒有套用", isError: true, view);
            return;
        }
        var skipped = DeviceLayoutRules.TabIds(incoming).Count - DeviceLayoutRules.TabIds(windows).Count;
        _ = ApplyLayoutAsync(view, windows, placements: null, backupSource: source ?? "其他電腦",
            LayoutSyncRules.AppliedNotice(source, windows.Count, DeviceLayoutRules.TabIds(windows).Count, skipped));
    }

    /// <summary>網頁的 layoutRestore：放回上一個排版（同時把目前的存成新的備份）</summary>
    private void LayoutRestoreCommand(IAgentView view)
    {
        if (!WindowRules.IsWindow(view))
            return;
        if (settings.LayoutBackup is not { } backup)
        {
            Toast("沒有可以回復的排版", isError: true, view);
            return;
        }
        var sources = new List<JObject> { backup.Layout ?? new JObject() };
        sources.AddRange(backup.Windows.Select(w => w.Layout ?? new JObject()));
        var windows = DeviceLayoutRules.CleanWindows(new JArray(sources),
            id => conversations.TryGetValue(id, out var c) && !c.IsDraft ? id : null);
        if (windows is null)
        {
            Toast("備份的排版讀不懂，沒有回復", isError: true, view);
            return;
        }
        var placements = backup.Windows.Select(w => w.Placement).ToList();
        _ = ApplyLayoutAsync(view, windows, placements, backupSource: null, LayoutSyncRules.RestoredNotice(backup.Source, backup.SavedAt));
    }

    /// <summary>
    /// 套用一份排版（各視窗的版面，分頁已是這台的 id；第一個是主視窗）。<paramref name="placements"/>＝新開的視窗的位置（依序，回復時用；
    /// null 從主視窗錯開）、<paramref name="backupSource"/>＝備份記的來源（回復時是 null）、<paramref name="notice"/>＝主視窗重新載入後的提示
    /// </summary>
    internal async Task ApplyLayoutAsync(IAgentView requester, IReadOnlyList<JObject> windows, IReadOnlyList<WindowPlacementInfo?>? placements,
        string? backupSource, string notice)
    {
        if (windowHost is not { } host)
        {
            Toast("這個視窗不能套用排版", isError: true, requester);
            return;
        }
        if (layoutApplying)
        {
            Toast("正在套用排版，請稍候", isError: true, requester);
            return;
        }
        if (replicasPending)
        {
            Toast("其他電腦的對話清單還沒載入完成，請稍後再試", isError: true, requester);
            return;
        }
        if (windows.Count == 0)
            return;

        layoutApplying = true;
        try
        {
            // 打到一半的字：各視窗回報（逾時就用收到的）。正式對話的字在重新載入後由 conversation 的 draft 填回；
            // 有字或有附件的新對話草稿整個保住、主視窗重新載入後放回
            var snapshot = await RequestDraftSnapshotAsync(LayoutDraftSnapshotTimeout);
            if (disposed)
                return;
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var d in snapshot)
                texts[d.ConversationId] = d.Text;

            var windowViews = views.Values.Where(WindowRules.IsWindow).ToList();
            var primary = windowViews.FirstOrDefault(WindowRules.IsPrimary);
            var extras = new List<(AppWindowState Entry, IAgentView View)>();
            foreach (var entry in settings.Windows)
            {
                var v = windowViews.OfType<IWindowView>().FirstOrDefault(w => !w.IsPrimaryWindow && w.WindowKey == entry.Key);
                if (v is IAgentView live)
                    extras.Add((entry, live));
            }

            // 備份這台目前的排版（另外開的視窗先記下目前的位置）
            host.RememberWindowPlacements();
            var backup = new LayoutBackup
            {
                SavedAt = DateTimeOffset.Now,
                Source = backupSource,
                Layout = settings.Layout?.DeepClone() as JObject,
                Windows = extras.Select(x => new AppWindowState
                {
                    Key = x.Entry.Key,
                    Placement = x.Entry.Placement,
                    Minimized = x.Entry.Minimized,
                    Layout = x.Entry.Layout?.DeepClone() as JObject,
                }).ToList(),
            };

            var windowIds = windowViews.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            var kept = new List<ConversationState>();
            foreach (var c in conversations.Values.ToList())
            {
                if (!c.ViewIds.Overlaps(windowIds))
                    continue;
                texts.TryGetValue(c.Meta.Id, out var text);
                if (!c.IsDraft)
                {
                    if (!string.IsNullOrWhiteSpace(text))
                        composerDrafts[c.Meta.Id] = text;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(text) && c.PendingAttachments.Count == 0)
                    continue;
                if (!string.IsNullOrWhiteSpace(text))
                    composerDrafts[c.Meta.Id] = text;
                kept.Add(c);
            }

            // 設定裡的版面：主視窗、沿用的視窗（照順序）、要新開的視窗
            settings.Layout = DeviceLayoutRules.Merge(windows[0], settings.Layout);
            var reload = new List<string>();
            if (primary != null)
                reload.Add(primary.Id);
            var toOpen = new List<(JObject Layout, WindowPlacementInfo? Placement)>();
            for (int i = 1; i < windows.Count; i++)
            {
                if (i - 1 < extras.Count)
                {
                    var (entry, view) = extras[i - 1];
                    entry.Layout = DeviceLayoutRules.Merge(windows[i], entry.Layout);
                    reload.Add(view.Id);
                }
                else
                {
                    toOpen.Add((DeviceLayoutRules.Merge(windows[i], null), placements is { } p && i - 1 < p.Count ? p[i - 1] : null));
                }
            }
            var toClose = extras.Skip(Math.Max(0, windows.Count - 1)).Select(x => x.View.Id).ToList();
            settings.LayoutBackup = backup;
            settings.Save();

            // 保住的草稿先從視窗拿掉（關視窗、重新載入時不被丟掉），主視窗重新載入後放回
            foreach (var c in kept)
            {
                foreach (var id in windowIds)
                {
                    c.ViewIds.Remove(id);
                    c.VisibleViewIds.Remove(id);
                    c.HeaderListsSent.Remove(id);
                }
                if (!layoutKeptDrafts.Contains(c.Meta.Id))
                    layoutKeptDrafts.Add(c.Meta.Id);
            }
            layoutAppliedNotice = notice;
            foreach (var id in reload)
                layoutReloadingViews[id] = Environment.TickCount64;

            Log.Info($"套用排版：{windows.Count} 個視窗（沿用 {reload.Count}、新開 {toOpen.Count}、關掉 {toClose.Count}），保住 {kept.Count} 個新對話草稿");
            foreach (var id in toClose)
                host.CloseWindow(id);
            foreach (var (layout, placement) in toOpen)
                host.OpenLayoutWindow(WindowRules.NewKey(), layout, placement);
            foreach (var id in reload)
                host.ReloadWindow(id);
            MarkListDirty();
            MarkAccountsDirty();
        }
        catch (Exception ex)
        {
            Log.Error("套用對話框排版失敗", ex);
            Toast("套用排版失敗：" + ex.Message, isError: true, requester);
        }
        finally
        {
            layoutApplying = false;
        }
    }

    /// <summary>
    /// 主視窗（重新）載入、送 init 之前：套用排版時保住的新對話草稿（還在的）交給 init 的 restoredDrafts，這個視窗顯示它們
    /// （init 之後 <see cref="PostLayoutKeptDrafts"/> 送 conversation）
    /// </summary>
    private List<ConversationState> TakeLayoutKeptDrafts(IAgentView view)
    {
        var result = new List<ConversationState>();
        foreach (var id in layoutKeptDrafts)
        {
            if (conversations.TryGetValue(id, out var c) && c.IsDraft)
            {
                c.ViewIds.Add(view.Id);
                result.Add(c);
            }
        }
        layoutKeptDrafts.Clear();
        return result;
    }

    /// <summary>init 之後：保住的草稿送 conversation（輸入框的字一起帶），再給套用排版的提示</summary>
    private void PostLayoutKeptDrafts(IAgentView view, IReadOnlyList<ConversationState> kept)
    {
        foreach (var c in kept)
            PostConversation(view, c, paneId: null);
        if (kept.Count > 0)
            MarkAccountsDirty();
        if (layoutAppliedNotice is { } notice)
        {
            layoutAppliedNotice = null;
            Toast(notice, isError: false, view, level: "success");
        }
    }
}
