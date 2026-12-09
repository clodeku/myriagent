using Myriagent.Agents;
using Myriagent.Core;

namespace Myriagent.Hub;

/// <summary>
/// 對話資料夾裡的檔在一條專用的背景執行緒落盤（<see cref="BackgroundFileWriter"/>，群組是對話 id）：對話紀錄（items.json）、
/// 中樞開了背景存檔時（<c>EnableBackgroundSaves</c>）還有 meta.json 與 running.json。
/// 紀錄：呼叫端在 UI 執行緒取快照（<see cref="AgentChatItem.CloneForSave"/>、ItemsSaveCache）交過來，序列化、落盤、換檔在這裡
/// （2026-10-24 起定期維護的存檔；2026-12-08 起一輪開始、結束等平常的存檔也是——很大的紀錄在 UI 執行緒同步寫一次要幾百毫秒，
/// 磁碟忙的時候落盤更久）。同一個檔只留最新的一份，一次只寫一個檔。
/// 順序：UI 執行緒要自己寫同一個檔（結束 app 時的同步存檔）之前 <see cref="BackgroundFileWriter.ForgetKey"/>、刪除對話資料夾之前
/// <see cref="BackgroundFileWriter.Forget(string, TimeSpan?)"/>（排著的作廢、正在寫的等它寫完）；搬進回收區、要讀回剛寫的檔之前
/// <see cref="BackgroundFileWriter.Settle"/>（排著的現在寫完）。這裡寫入一律不建立資料夾（刪掉的對話不會被重建）
/// </summary>
internal sealed class ItemsFileWriter : BackgroundFileWriter
{
    private readonly Action<string, Exception> failed;
    private readonly Action<string, IReadOnlyList<AgentChatItem>>? writeForTests;

    /// <param name="failed">紀錄寫入失敗（不含對話資料夾已經不在）時，在寫的那條執行緒上呼叫：呼叫端自己回 UI 執行緒（標成還沒存、下次再寫）</param>
    /// <param name="writeForTests">測試換掉紀錄實際的寫檔（null＝ItemsJsonFile／JsonFile，不建立資料夾）</param>
    public ItemsFileWriter(Action<string, Exception> failed, Action<string, IReadOnlyList<AgentChatItem>>? writeForTests = null)
        : base("背景存檔")
    {
        this.failed = failed ?? throw new ArgumentNullException(nameof(failed));
        this.writeForTests = writeForTests;
    }

    /// <summary>
    /// 排一份要寫的紀錄快照：同一個檔還沒開始寫的那份被換成這份；第一次呼叫時開背景執行緒。
    /// <paramref name="layout"/>＝這個對話的增量存檔（ItemsSaveCache.Layout：沒變的項目從上一份檔案複製，ItemsJsonFile）；null＝整份序列化
    /// </summary>
    public bool Enqueue(string conversationId, string path, IReadOnlyList<AgentChatItem> snapshot, ItemsJsonLayout? layout = null)
        => Enqueue(path, conversationId, () => WriteItems(path, snapshot, layout), ex => failed(conversationId, ex));

    private void WriteItems(string path, IReadOnlyList<AgentChatItem> snapshot, ItemsJsonLayout? layout)
    {
        if (writeForTests is not null)
            writeForTests(path, snapshot);
        else if (layout is not null)
            ItemsJsonFile.Write(path, snapshot, layout, createDirectory: false);
        else
            ItemsJsonFile.WriteFull(path, snapshot, createDirectory: false);
    }
}
