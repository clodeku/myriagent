using Myriagent.Agents;
using Myriagent.Core;

namespace Myriagent.Hub;

/// <summary>
/// 一個對話的存檔快取（增量存檔）：上次取的存檔快照，以及上次寫進 items.json 的樣子（<see cref="ItemsJsonLayout"/>）。
/// 取快照時沒變的項目（<see cref="AgentChatItem.SameForSave"/>）沿用上次那份快照物件、不再複製；寫檔時（<see cref="ItemsJsonFile"/>）
/// 沿用的快照物件直接從上一份檔案複製位元組、不再序列化——長對話裡只有最後幾項在變，每次存檔只做變了的那幾項。
/// <see cref="Take"/> 只在 UI 執行緒呼叫；<see cref="Layout"/> 由寫檔的那一方（背景存檔的執行緒或 UI 執行緒）鎖著用。
/// 快照建立之後就不再改（只會被序列化），所以背景執行緒寫的時候 UI 執行緒可以照常取下一份
/// </summary>
internal sealed class ItemsSaveCache
{
    /// <summary>
    /// 對話停下、這麼久沒存檔就丟掉快取（中樞的維護）。以前是 10 分鐘，而且丟之前先把尾段併回主檔：停一下又接著用的大對話每次都要在 UI 執行緒
    /// 重新複製全部項目、整檔寫兩次。快取和項目共用字串，只多約一成的記憶體；
    /// 沒人看的對話 30 分鐘就連紀錄一起放掉（AgentHub.ItemsUnload.cs），留著的只有開在畫面上的那幾個
    /// </summary>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromHours(2);

    private List<AgentChatItem> previous = new();

    public ItemsSaveCache()
    {
    }

    /// <summary>
    /// 剛從磁碟讀進來的紀錄（<see cref="ItemsJsonLayout.Adopt"/>；在讀檔的那條執行緒建立）：第一次存檔就能沿用沒變的項目。
    /// <paramref name="snapshots"/>＝讀的時候取的快照（載入之後收尾、補欄位的項目和它不同，照常重新取）
    /// </summary>
    public ItemsSaveCache(List<AgentChatItem> snapshots, ItemsJsonLayout layout)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(layout);
        previous = snapshots;
        Layout = layout;
    }

    public ItemsJsonLayout Layout { get; } = new();

    /// <summary>上次取快照的時間</summary>
    public DateTime LastUsed { get; private set; } = DateTime.Now;

    /// <summary>測試：替上次的快照建過幾次以 id 查的對照表（只在尾端加項目時不該建）</summary>
    internal int IndexBuilds { get; private set; }

    /// <summary>
    /// 取這一次的存檔快照：和上次的快照存檔內容相同的項目沿用那份物件，其他的 <see cref="AgentChatItem.CloneForSave"/>。
    /// 先照位置找上次的快照（長對話幾乎都是在尾端加項目，位置對得上就不必查表），id 對不上（中間插入、刪除）才以 id 查；
    /// 沿用一律要 <see cref="AgentChatItem.SameForSave"/>，所以同一份快照出現兩次（同一個 id 出現兩次，不該發生）寫出來照樣正確。
    /// 上次的每一項都照位置對上了的話，接在後面的新項目不查表（2026-12-09：以前每加一項就替上次的整份快照建一次對照表，
    /// 5 萬多項的對話每 30 秒的維護各建一次，UI 執行緒一次多卡幾十毫秒）
    /// </summary>
    public List<AgentChatItem> Take(IReadOnlyList<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var result = new List<AgentChatItem>(items.Count);
        Dictionary<string, AgentChatItem>? byId = null;
        // 上次的快照有沒有哪一項沒照位置用掉（中間插入、刪除、重排）：都用掉了的話，新項目在上次的快照裡找不到可以沿用的
        var shifted = false;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is null)
            {
                result.Add(null!);
                continue;
            }
            var candidate = i < previous.Count && previous[i] is { } atSame && atSame.Id == item.Id ? atSame : null;
            if (candidate is null && i < previous.Count)
                shifted = true;
            if (candidate is null && item.Id is not null && shifted)
            {
                if (byId is null)
                {
                    byId = IndexById(previous);
                    IndexBuilds++;
                }

                byId.TryGetValue(item.Id, out candidate);
            }
            result.Add(candidate is not null && item.SameForSave(candidate) ? candidate : item.CloneForSave());
        }
        previous = result;
        LastUsed = DateTime.Now;
        return result;
    }

    /// <summary>上次的快照以 id 查（同一個 id 有兩個時取前面那個）</summary>
    private static Dictionary<string, AgentChatItem> IndexById(List<AgentChatItem> snapshots)
    {
        var map = new Dictionary<string, AgentChatItem>(snapshots.Count, StringComparer.Ordinal);
        foreach (var s in snapshots)
        {
            if (s?.Id is { } id)
                map.TryAdd(id, s);
        }
        return map;
    }

    /// <summary>維護時要不要丟掉（停下、而且 <see cref="IdleLimit"/> 沒存檔）</summary>
    public static bool ShouldDrop(bool running, DateTime lastUsed, DateTime now) => !running && now - lastUsed >= IdleLimit;
}
