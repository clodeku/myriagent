using System.Diagnostics;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Remote;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 開分頁時在背景讀很大的紀錄（2026-12-08，短時間卡頓：上百 MB 的 items.json 在 UI 執行緒讀一次要一兩秒，
/// app 每次重開或換版之後第一次切到這些分頁，所有視窗一起停住）。
/// <list type="bullet">
/// <item>紀錄還沒讀、檔案又不小（<see cref="BackgroundLoadMinBytes"/>）的本機對話：open 照常把 view 記進 ViewIds（看不看得到、未讀、git 照常），
/// 讀檔與解析在專用的執行緒，讀好回 UI 執行緒以 <see cref="ApplyLoadedItems"/>（和同步讀的同一段）放進對話，再依序回覆等著的 open。</item>
/// <item>遠端（手機、其他電腦）對沒載入的大對話送訊息、回應卡片時，指令等背景讀好才進閘門（<see cref="LoadItemsForRemoteAsync"/>）。</item>
/// <item>等的期間別處要用項目（這台的送出、同步的快照…）照舊同步讀（EnsureItems），背景讀到的就丟掉；背景讀不到（被占用、失敗）時，
/// 回覆照舊同步讀一次（還是讀不到就照原本的提示）。</item>
/// <item>每一次 open 都回一則（網頁以次數抵掉等著的回覆：分頁在等的期間關掉了也照送，網頁當成過期的回覆丟掉）；
/// 網頁重新載入、視窗關掉的不送（新的頁面沒有在等它，送了反而多開一個分頁）；對話在等的期間刪掉了不送。</item>
/// <item>同一個對話一次只讀一份；很大的（<see cref="LargeItemsBytes"/>）與其他的各一條執行緒、各一次讀一個：小的不必排在很大的後面等，
/// 很大的也不會好幾個一起把記憶體撐高。</item>
/// </list>
/// 中樞預設沒開（測試照舊同步讀），只有 <c>AppController</c> 以 <see cref="EnableBackgroundLoads"/> 打開
/// </summary>
internal sealed partial class AgentHub
{
    /// <summary>背景讀了這麼久還沒回來（不該發生）：之後的 open 不再等它，照舊同步讀</summary>
    private static readonly TimeSpan StuckItemsLoadLimit = TimeSpan.FromSeconds(30);

    /// <summary>這麼大的紀錄排在自己的那一條讀</summary>
    internal const long LargeItemsBytes = 48L * 1024 * 1024;

    private ItemsLoaders? itemsLoaders;

    /// <summary>背景讀紀錄的兩條執行緒（第一次用到時才開）</summary>
    internal sealed class ItemsLoaders : IDisposable
    {
        public BackgroundFileWriter Small { get; } = new("背景讀紀錄");

        public BackgroundFileWriter Large { get; } = new("背景讀大紀錄");

        public BackgroundFileWriter For(long size) => size >= LargeItemsBytes ? Large : Small;

        /// <summary>這個對話排著的作廢；正在讀的最多等 <paramref name="timeout"/></summary>
        public void Forget(string conversationId, TimeSpan timeout)
        {
            Small.Forget(conversationId, timeout);
            Large.Forget(conversationId, timeout);
        }

        public void Dispose()
        {
            Small.Dispose();
            Large.Dispose();
        }
    }

    /// <summary>
    /// 主檔這麼大以上的紀錄，載入時連增量存檔的快取一起準備（<see cref="ConversationStore.LoadForUse"/>；小的第一次存檔整檔寫本來就便宜）。
    /// 預設不準備，<see cref="EnableBackgroundLoads"/> 打開
    /// </summary>
    internal long SaveCacheFromLoadMinBytes { get; set; } = long.MaxValue;

    /// <summary>一次背景讀紀錄：等著的 open（讀好依序回覆）</summary>
    private sealed class ItemsLoad
    {
        public readonly List<(string ViewId, Action Reply)> Replies = new();

        public readonly long StartedAt = Stopwatch.GetTimestamp();

        /// <summary>有遠端指令在等：之後到的遠端指令也排在它後面（先送出、接著按停止，順序不能反過來）</summary>
        public bool RemoteWaiting;
    }

    private sealed partial class ConversationState
    {
        /// <summary>正在背景讀紀錄（AgentHub.ItemsLoad.cs）；null＝沒有</summary>
        public ItemsLoad? PendingItemsLoad;
    }

    /// <summary>
    /// 在背景讀的門檻（items.json 的位元組數）：比這小的照舊在 UI 執行緒讀（4 MB 約 20～40 毫秒，讀完馬上回覆，畫面不必先顯示「載入中」）。
    /// 測試調小
    /// </summary>
    internal long BackgroundLoadMinBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>測試用：背景讀紀錄的執行緒（沒開是 null）</summary>
    internal BackgroundFileWriter? ItemsLoaderForTests => itemsLoaders?.Small;

    /// <summary>測試用：這個對話的紀錄讀了沒有（不會觸發讀取）</summary>
    internal bool ItemsLoadedForTests(string conversationId) => conversations.TryGetValue(conversationId, out var c) && c.ItemsLoaded;

    /// <summary>測試用：這個對話正在背景讀紀錄</summary>
    internal bool ItemsLoadPendingForTests(string conversationId) => conversations.TryGetValue(conversationId, out var c) && c.PendingItemsLoad is not null;

    /// <summary>開分頁時，很大的紀錄改在背景讀（AppController 接上；中樞測試預設同步讀）</summary>
    public void EnableBackgroundLoads()
    {
        if (disposed || itemsLoaders is not null)
            return;
        itemsLoaders = new ItemsLoaders();
        SaveCacheFromLoadMinBytes = Math.Min(SaveCacheFromLoadMinBytes, ItemsTailRules.DefaultMinBaseBytes);
    }

    /// <summary>
    /// 紀錄讀好了再回覆 <paramref name="viewId"/> 的 open（<paramref name="reply"/>）：已經讀了、草稿、其他電腦的對話、沒開背景讀、
    /// 紀錄不大就馬上回覆（同步讀）；同一個對話已經在背景讀就排在後面
    /// </summary>
    private void WhenItemsLoaded(ConversationState c, string viewId, Action reply)
    {
        if (c.PendingItemsLoad is { } pending)
        {
            if (Stopwatch.GetElapsedTime(pending.StartedAt) < StuckItemsLoadLimit)
            {
                pending.Replies.Add((viewId, reply));
                return;
            }
            // 背景讀了太久還沒回來：不再等它（之後晚到的結果丟掉），等著的照舊同步讀、回覆
            Log.Warn($"對話 {c.Meta.Id} 的紀錄背景讀了 {Stopwatch.GetElapsedTime(pending.StartedAt).TotalSeconds:0} 秒還沒讀完，改成同步讀");
            FinishItemsLoad(c, pending, loaded: null, size: 0);
        }
        var loaders = itemsLoaders;
        if (c.ItemsLoaded || c.IsDraft || c.IsReplica || loaders is null || disposed || ItemsFileSize(c) is not { } size || size < BackgroundLoadMinBytes)
        {
            reply();
            return;
        }

        var load = new ItemsLoad();
        load.Replies.Add((viewId, reply));
        c.PendingItemsLoad = load;
        var id = c.Meta.Id;
        var saveCacheMinBytes = SaveCacheFromLoadMinBytes;
        var queued = loaders.For(size).Enqueue(id, id, () =>
        {
            LoadedItems? loaded = null;
            try
            {
                loaded = store.LoadForUse(id, saveCacheMinBytes);
            }
            catch (Exception ex)
            {
                // LoadForUse 自己接住讀檔與解析的錯誤；這裡是意料之外的（記憶體不夠…）：回覆時照舊同步讀
                Log.Warn($"背景讀對話 {id} 的紀錄失敗：{ex.Message}");
            }
            try
            {
                host.BeginInvoke(() => FinishItemsLoad(c, load, loaded, size));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // 宿主正在結束（視窗已經關了）：不必回覆
            }
        });
        if (!queued)
        {
            // 讀檔的執行緒已經結束（中樞正在結束）：照舊同步讀
            c.PendingItemsLoad = null;
            reply();
        }
    }

    /// <summary>一定會用到整份項目的遠端指令：送出（一輪開始）、回應卡片（找那張卡）、換帳戶（前文節錄）</summary>
    private static bool RemoteCommandNeedsItems(string? name)
        => name is "send" or "voiceMessage" or "skipQuestion" or "setAccount" || RemoteCardRules.IsCardCommand(name);

    /// <summary>
    /// 遠端指令要用項目、那個對話的紀錄還沒載入而且很大：先在背景讀（2026-12-23 實機：手機對放掉了紀錄的對話送訊息，
    /// 幾百 MB 的紀錄在 UI 執行緒讀，所有視窗跟著停住）。不必等回 null。
    /// 對話在等的期間刪掉時沒有人叫醒，最多等 <see cref="StuckItemsLoadLimit"/>，之後閘門照常判斷（還沒載入的照舊同步讀）
    /// </summary>
    private Task? LoadItemsForRemoteAsync(JObject command)
    {
        if (itemsLoaders is null || disposed
            || command["conversationId"] is not JValue { Type: JTokenType.String, Value: string wireId }
            || FindByWireId(wireId) is not { ItemsLoaded: false, IsDraft: false, IsReplica: false } c)
            return null;
        var name = command["cmd"] is JValue { Type: JTokenType.String, Value: string text } ? text : null;
        if (!RemoteCommandNeedsItems(name) && c.PendingItemsLoad is not { RemoteWaiting: true })
            return null;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WhenItemsLoaded(c, string.Empty, () => ready.TrySetResult());
        if (ready.Task.IsCompleted)
            return null;
        if (c.PendingItemsLoad is { } load)
            load.RemoteWaiting = true;
        return Task.WhenAny(ready.Task, Task.Delay(StuckItemsLoadLimit));
    }

    /// <summary>items.json 的大小；不在、讀不到屬性是 null（交給同步讀照原本的做法處理）</summary>
    private long? ItemsFileSize(ConversationState c)
    {
        try
        {
            var info = new FileInfo(store.GetItemsPath(c.Meta.Id));
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 背景讀完（UI 執行緒）：還沒被別處同步讀掉就放進對話，再依序回覆等著的 open。
    /// <paramref name="loaded"/> 是 null（背景讀失敗、等太久不等了）或讀不到時不放，回覆時照舊同步讀一次
    /// </summary>
    private void FinishItemsLoad(ConversationState c, ItemsLoad load, LoadedItems? loaded, long size)
    {
        // 已經不等這一次了（等太久改成同步讀、對話刪掉之後同一個 id 又開了新的一次）
        if (!ReferenceEquals(c.PendingItemsLoad, load))
            return;
        c.PendingItemsLoad = null;
        // 中樞結束、對話在等的期間刪掉或搬進回收區：不回覆（網頁已經收到 conversationClosed）
        if (disposed || Abandoned(c, null))
            return;
        if (!c.ItemsLoaded && loaded is { } result && result.Status != JsonReadStatus.Unreadable)
            ApplyLoadedItems(c, result, notifyUnreadable: false);
        var elapsed = Stopwatch.GetElapsedTime(load.StartedAt);
        if (loaded is not null && elapsed >= TimeSpan.FromSeconds(1))
            Log.Info($"背景讀對話 {c.Meta.Id} 的紀錄（{size / (1024.0 * 1024):0.0} MB、{c.Items.Count} 項）花了 {elapsed.TotalMilliseconds:0} ms");
        foreach (var (_, reply) in load.Replies)
            reply();
    }

    /// <summary>網頁重新載入、視窗關掉：這個 view 等著的 open 不再回覆（新的頁面沒有在等它）</summary>
    private static void ForgetAwaitingOpens(ConversationState c, string viewId)
        => c.PendingItemsLoad?.Replies.RemoveAll(r => r.ViewId == viewId);
}
