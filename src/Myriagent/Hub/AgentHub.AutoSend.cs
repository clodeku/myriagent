using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

// 中樞自己發的送出：定時訊息、排程的自動診斷與遠端交辦、myriagent-remote send 給這台的對話（2027-01-01）。
// 照一般的送出（SendAsync）走，只有兩件事不一樣：
// 一、不帶使用者輸入區的附件。以前會把使用者附了、還沒送出的檔案一起帶走，輸入區的附件就這樣不見。
// 二、沒有送出（登入到期、帳戶移除、工作資料夾不在、紀錄檔暫時讀不到…）時告訴呼叫的人。以前只跳一則提示，
//     定時訊息照樣記成「已送出」、myriagent-remote send 回報送到了
internal sealed partial class AgentHub
{
    /// <summary>
    /// 中樞自己發的送出用的檢視：沒有人在等，提示轉給所有視窗（被拒的由呼叫的人決定怎麼說，不重複跳）
    /// </summary>
    private sealed class AutoSendView(AgentHub hub, string id) : IAgentView
    {
        private readonly TaskCompletionSource<string?> outcome = new();

        public string Id { get; } = id;

        public bool IsPopout => false;

        /// <summary>null＝送出了（或排進佇列、插進這一輪）；其他是沒有送出的原因。在 UI 執行緒完成</summary>
        public Task<string?> Outcome => outcome.Task;

        /// <summary>送出了（已經叫過 <see cref="Reject"/> 的不算）</summary>
        public void Accept() => outcome.TrySetResult(null);

        public void Reject(string reason) => outcome.TrySetResult(reason);

        public void PostToWeb(JObject message)
        {
            if (message.Value<string>("type") == "toast")
                hub.PostToAll(message);
        }
    }

    /// <summary>
    /// 中樞自己送一則給 <paramref name="c"/>（執行中的插進這一輪或排進佇列，同一般的送出）：回 null＝送出了，其他是沒有送出的原因。
    /// 一定要在 UI 執行緒呼叫；這一輪開始就返回，不等它做完
    /// </summary>
    private Task<string?> SendAutomaticAsync(string source, ConversationState c, string text, string? displayText = null)
    {
        var auto = new AutoSendView(this, source);
        _ = RunAsync();
        return auto.Outcome;

        async Task RunAsync()
        {
            try
            {
                await SendAsync(auto, c, text, displayText: displayText);
            }
            catch (Exception ex)
            {
                Log.Error($"{source}：送訊息給對話 {c.Meta.Id} 時出錯", ex);
                auto.Reject("送出時出錯：" + ex.Message);
            }
            if (!IsLive(c))
                auto.Reject("對話剛剛被刪除了");
            auto.Accept();
        }
    }
}
