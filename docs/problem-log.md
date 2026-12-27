# 使用問題記錄

記下使用者碰到的問題（當掉、出錯、操作失敗、代理的一輪失敗、畫面停住），作為之後優化與修正的依據。

原則：**只存在使用者自己的電腦（或自己的 Hub）上，不自動傳出去；寫下之前先把使用者自己的東西換掉。** 要交給開發者時，由使用者按「匯出」或「回報問題」，看過內容再送。

## 使用者看得到的

| 哪裡 | 做什麼 |
|---|---|
| app 的「設定 → 版本與更新 → 使用問題記錄」 | 開關（預設開）、最近的問題、匯出成文字檔（放在「下載」）、回報問題（在瀏覽器打開填好內容的 GitHub 新議題）、清除 |
| Hub 的版本頁（`/#releases`）最下面 | 下載問題記錄、回報問題 |

「回報問題」只有從公開發佈的安裝檔裝的才有（建置時的 `-p:ReleaseRepository=擁有者/專案`）；自己從原始碼建置的不知道要回報到哪裡，只有匯出。

## 桌面 app（Windows 與 Mac 同一份）

`<資料根目錄>\logs\problems\yyyy-MM.jsonl`，一行一個問題：

```jsonc
{ "t": "2026-12-27T15:04:05.123+08:00", "v": "0.2.164", "kind": "error", "message": "寫不進「…」：磁碟空間不足",
  "count": 3, "steps": ["open", "send", "setOption"], "detail": "System.IO.IOException…" }
```

- `kind`：

  | 值 | 是什麼 | 來源 |
  |---|---|---|
  | `crash` | 沒被接住的例外；上次的 app 沒有正常結束（之後電腦重新開過機的不算） | `Program.cs`、`InstanceHandover.EndedAbnormally` |
  | `error`、`warn` | app 記錄檔的錯誤與警告 | `Log.Observer` |
  | `web` | 網頁的例外、圖片與影片載入失敗 | `clientError` |
  | `shown` | 顯示給使用者的錯誤提示：操作沒有成功 | 中樞的 `toast`（error） |
  | `turn` | 代理的一輪失敗（只記代理的種類與錯誤的第一行） | `AgentHub.Problems.cs` |
  | `slow` | 畫面停住 3 秒以上 | `UiStallWatch`：睡眠、整台電腦（虛擬機）暫停、整台滿載時不算 |

- `count`：同一個問題（數字與識別碼不同算同一個）30 分鐘內只寫一行，之後的次數併在下一行。
- `steps`：之前最近 10 個操作，只有網頁指令的名稱、沒有內容（`ProblemLogRules.IsStep`；網頁自己一直送的不算）。
- 保留 90 天（一個月的檔整個過期才刪；還在檔裡的過期項目不列也不匯出）；單檔 2 MB，滿了改名成 `yyyy-MM.1.jsonl` 再接著寫（每個月最多這兩個）。
- 遮蔽與寫檔在背景執行緒，匯出、回報與設定頁的清單也是；程序結束時同步寫完排著的。檔案被別的程式占著時留著、下次一起寫（最多 200 筆）。

程式：規則與報告的格式在 `Myriagent.Protocol/Diagnostics/`（桌面與 Hub 共用、純函式），記錄檔在 `Core/ProblemLog.cs`，指令在 `Hub/AgentHub.Problems.cs`（web-protocol 的 `problems`），畫面在 `Web/problems.js`。中樞預設沒掛（不記、不回），只有 `AppController` 以 `AttachProblemLog` 接上；測試用暫存資料夾。

## Hub（Windows 與 Mac 同一份）

不另外存一份：按下載時從既有的記錄整理（`src/MyriagentHub/Ops/HubProblems.cs`）——

- `<資料根>\diag\myriagenthub-*.log` 的警告、錯誤與嚴重錯誤（含瀏覽器版回報的網頁錯誤），`Hub:FileLog:RetainDays`（預設 14）天內的；
- 更新程式的記錄 `<安裝資料夾>\logs\updater-*.log` 裡失敗的那幾次，附上失敗之前的幾行。

端點都只給擁有者、只讀：`GET /api/v1/problems`（`{days, canReport}`）、`GET /api/v1/problems/report`（文字檔）、`GET /api/v1/problems/issue`（轉到 GitHub 的新議題；沒有公開的專案回 404）。

## 遮蔽

`ProblemRedactor`：寧可多遮，遮錯了只是少一點線索。

| 原文 | 記下的 |
|---|---|
| 路徑（含有空白、括號、標點的，與同一行裡的好幾條） | `<資料>/…`、`<程式>/…`、`<家目錄>/…`、`<暫存>/…`、`<路徑>`，只留副檔名；app 自己的檔（`meta.json`、`sync.db`…）與呼叫堆疊的原始碼檔名留著，使用者放檔案的資料夾（對話的工作區、附件…）整條換掉 |
| 「」『』裡的文字（多半是對話標題、檔名；裡面又有引號、後面被截斷沒有關的也算） | `「…」` |
| 網址 | 公開服務（GitHub、各家代理…）只留主機，其他 `<網址>` |
| 主機名稱加連接埠 | `<主機>`（`127.0.0.1`、`localhost`、公開服務留著） |
| 信箱、IP（v4、v6）、識別碼與權杖 | `<信箱>`、`<IP>`、`<id>`、排程頁同一套的秘密遮蔽 |
| `password=`、`token:`、`Bearer …`、`密碼：` 這類後面的值 | `••••`（引號裡的整個值） |
| 電腦名稱、使用者名稱 | `<名稱>`；匯出與回報時另外換掉帳戶名稱、對話標題、其他電腦（Hub：網域、電腦、協作人）的名稱 |

新增記錄訊息時：使用者的名稱、標題、檔名放在「」裡，就一定會被換掉。新增會顯示給使用者的錯誤不必另外處理，經 `Toast(isError: true)`、`Log.Warn`／`Log.Error` 的都會記到。
