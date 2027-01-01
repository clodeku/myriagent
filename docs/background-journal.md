# 背景活動日誌

2026-10-27 使用者要求：app 常常要更新重開，重開時常被背景程式卡住、背景工作被強迫中止、背景工作無限跑讓代理一直等。問題的狀況很多，所以先把每個對話開的子代理、背景工作、背景程式，以及換版排空的經過都記下來，之後除錯與修正都從這份日誌看。

目標（之後依日誌修正）：每次換版都能順利重開、不破壞大部分的背景工作；盡量等背景工作跑完停下再換版，不要讓背景工作跑到一半被強迫中止、重開後又要重跑。

日誌只記錄，不改任何行為。

## 位置與格式

- `<資料根目錄>\logs\background\yyyy-MM-dd.jsonl`（`AppPaths.BackgroundJournalDirectory`；一般使用者是 `%LOCALAPPDATA%\Myriagent\logs\background\`）。
- 一行一筆 JSON（UTF-8、不帶 BOM）。檔案依寫入那一刻的日期分檔。
- 單檔超過 20 MB 改名成 `yyyy-MM-dd.1.jsonl`（取代上一份）再寫新檔。
- 保留 30 天（一般記錄 `logs\*.log` 只留 7 天）。
- 寫入端是 `Core/BackgroundJournalFile.cs`：
  - 背景執行緒寫，不擋 UI 執行緒。
  - 程序結束時（`ProcessExit`、`AppController` 收尾）同步寫出佇列裡還沒落盤的。換版前最後幾筆最重要。
- 掛鉤都在 `Hub/AgentHub.Journal.cs`：
  - 中樞預設沒接，只有 `AppController` 以 `AttachBackgroundJournal` 接上。
  - 測試接 `tests/.../Hub/FakeJournal.cs`。
- 純函式規則在 `Hub/BackgroundJournalRules.cs`，包括形狀、文字截短與遮蔽、清單差異、檔名與保留。

## 每一筆的共同欄位

依序如下（值是 null 的欄位不寫）：

| 欄位 | 說明 |
|---|---|
| `t` | 本機時間＋時差，毫秒，例如 `2026-10-27T09:08:07.654+08:00` |
| `ev` | 事件名稱，見下表 |
| `conv`、`convTitle`、`prov`、`acct` | 對話的事件才有：對話 id、標題（草稿沒有）、代理種類、帳戶 id。事件自己的欄位和這些同名時改寫成 `data.名稱`，不會蓋掉 |
| 事件自己的欄位 | 見下表 |
| `appPid`、`ver` | app 的程序 id 與版本。換版前後是不同的程序，以它分出是哪一次執行 |

文字欄位的處理：

- 標題、說明、命令列、錯誤一律先遮掉疑似憑證（`CredentialLeakRules.Mask`）。
- 換行換成「⏎」。
- 太長截短加「…」：說明 300 字、命令列與提示詞 600 字。

秒數欄位（`sec`、`waitedSec`…）取小數一位。

## 事件

### 背景工作（各家 CLI 回報的）

| ev | 何時 | 主要欄位 |
|---|---|---|
| `bg.start` | 背景工作的清單多了一個 | `tool`、`kind`、`title`、`detail`（命令列）、`taskId`（Claude）、`stopId`、`count`（目前總數）、`running`（這一輪還在跑時開始的） |
| `bg.end` | 清單少了一個 | 同上，另有 `sec`（跑了多久）。`how: "sessionReplaced"`＝換了會話，舊程序的背景工作跟著沒了；`how: "accountSwitch"`＝換帳戶關掉了程序（當下記，另帶 `to`：換到的帳戶；2026-12-06 起只有留不住原本的程序時才會，平常是 `carry.start`）；這時帶 `tools`、`count` |
| `bg.count` | 清單沒變、只有數量變了（對不到工具卡的背景工作） | `count`、`before`、`listed` |
| `bg.finished` | Codex 或 Grok 的背景指令跑完（中樞會接續） | `toolId`、`title`、`status`、`exitCode`、`sec`、`stoppedByUser` |
| `bg.continue` | 背景指令跑完，中樞隱藏送出接續訊息 | `continues`（第幾次）、`finished`、`stillRunning` |
| `bg.notContinued` | 背景指令跑完，但不接續 | `why`：`queuePaused` 或 `limit`（自動接續上限：1 小時內 10 次；`continues` 是這 1 小時裡已經接續的次數。2026-12-19 以前是使用者兩次送出之間 10 次、不看時間） |
| `bg.stop` | 使用者按了停止背景工作 | `all`、`tool`、`count`、`stopped`、`error`、`carried`（停的包含留在換帳戶之前的程序裡的） |
| `bg.check` | CLI 換版停掉了等背景工作的對話的背景工作，之後請代理確認 | `phase`：`queued`／`sent`／`notChecked`（高風險操作不自動確認）、`risk`、`bg` |
| `acct.defer` | 使用者選了要換的帳戶、還有背景工作在跑（2026-10-27：換帳戶會關掉程序），等背景工作結束才換 | `phase`：`waiting`（開始等，帶 `bgCount`、`bg`）／`applied`（背景工作都結束、換過去了）／`cancelled`（選回目前的帳戶）／`replaced`（執行中又選了帳戶）／`switched`（換成別的帳戶）／`unusable`（選的帳戶登出、移除）／`same`；`to`：選的帳戶 |

### 背景工作健檢（2026-12-19）

約每分鐘把背景指令對到作業系統的程序，看它還在不在、有沒有動靜、是不是伺服器；可疑的在對話閒置時請代理檢查（`AgentHub.BackgroundHealth.cs`，web-protocol 的 `Header.background` 的 `health` 一段）。

| ev | 何時 | 主要欄位 |
|---|---|---|
| `bg.health` | 一個背景工作的狀態變了（第一次取樣就看不出來的不記） | `tool`（同 `bg.start` 的那幾欄）、`from`、`to`：`server`（在監聽連接埠）／`active`（有動靜）／`quiet`（10 分鐘以上沒有動靜）／`gone`（對到過的程序不在了）／`unknown`（對不到程序）；`sec`（開始到現在）、`pid`、`program`（對到的最外層程序）、`procs`（這棵樹幾個程序）、`ports` |
| `bg.watch` | 隱藏送出檢查訊息，請這個對話的代理檢查背景工作 | `manual`（使用者按「請代理檢查」的才有）、`count`（這個對話現在幾個背景工作）、`due`：要確認的每一個的 `title`、`why`（`gone`／`quiet`／`long`＝執行很久／`asked`＝使用者要求）、`state`、`sec`（執行了多久）、`checks`（這個背景工作第幾次檢查，最多 3 次） |

### 留守的程序（換帳戶時留著跑背景工作的舊程序，2026-12-06）

背景工作還在跑時換帳戶，原本的程序不關、留著把背景工作跑完，結果交給新帳戶的代理（`AgentHub.Carried.cs`）。這時不記 `bg.end` 的 `accountSwitch`（背景工作沒有停）。

| ev | 何時 | 主要欄位 |
|---|---|---|
| `carry.start` | 換帳戶時把原本的程序留下來 | `from`（原帳戶）、`to`（換到的帳戶）、`instance`、`count`、`tools`、`carried`（這個對話現在留了幾個程序） |
| `carry.work` | 留守的程序回報的背景工作清單變了 | `from`、`count`、`was`（之前幾個）、`tools` |
| `carry.result` | 留守的一個背景工作有結果了（之後交給代理） | `from`、`label`、`outcome`（`Completed`／`Failed`／`Stopped`／`Lost`）、`why`（被中斷的原因）、`quiet`（使用者自己停的：不交給代理）、`summaryChars`、`outputChars`、`sec`（留守了多久） |
| `carry.subagentTask` | 留守的程序裡，子代理自己開的背景工作結束：CLI 已經交給那個子代理，不當成結果 | `from`、`taskId`、`status`、`summary` |
| `carry.interrupt` | 留守的程序自己開了一輪（CLI 在背景工作完成後叫回代理），馬上停下 | `from`、`n`（清單沒變、連續第幾次；超過 8 次就結束那個程序）、`count` |
| `carry.request` | 留守的程序要核准、提問或確認計畫：自動回覆 | `from`、`kind`（`approval`／`question`／`plan`）、`allowed`（換走當時是完全自動的核准才允許）、`what` |
| `carry.end` | 留守的程序關掉了 | `from`、`how`：`done`（背景工作都結束了）／`processExit`、`processGone`（程序意外結束）／`interruptLimit`／`accountRemoved`／`cliUpdate`（這種 CLI 要更新，使用者按了現在中斷）／`delete`／`appExit`／`attachFailed`（換版後接不回去）；`left`、`tools`（關掉時還在跑的）、`interrupts`、`sec` |
| `carry.detached` | app 更新排空的最後一步：放開留守的程序（留在代理主機，由新版接回） | `from`、`ok`；成功時 `count`（帶著幾個背景工作），放不開時 `why` |
| `carry.attach` | 接回留守的程序（新版啟動後、或放棄更新時就地） | `from`、`ok`（false＝接不回去：那個程序結束掉，接著一筆 `how: "attachFailed"` 的 `carry.end`，背景工作當成被停掉告訴代理）、`afterAppRestart`、`count` |
| `carry.continue` | 留守的背景工作有結果，中樞隱藏送出交給代理 | `continues`（第幾次，和 `bg.continue` 共用上限）、`results`、`stillRunning` |
| `carry.notContinued` | 有結果但不自動交給代理（附在使用者的下一則訊息） | `why`：`queuePaused` 或 `limit`；`results`（幾個） |

### Claude 的工作

| ev | 何時 | 主要欄位 |
|---|---|---|
| `task.start` | CLI 的 `task_started`。前景、背景的指令與子代理都會發 | `taskId`、`type`（`local_bash`、`local_agent`、`monitor`…）、`desc`、`toolId`、`background`、`subagent`（子代理自己開的） |
| `task.end` | `task_notification` | `taskId`、`type`、`status`（`completed`／`stopped`／`failed`／`killed`）、`summary`、`background`、`subagent` |

重開時被丟下的背景工作，新程序 `--resume` 後回報成 `status: stopped`，摘要是「Orphaned by a previous Claude Code process exit…」。但 CLI 會把逐字稿裡沒看到結束通知的背景工作整批這樣回報，其中大多早就結束了（2026-10-27 的 27 筆全是，多半是滿 30 分鐘被停掉的監看）：同一個 `conv` 的 `taskId` 之前已經有 `task.end` 的不是被丟下，日誌裡有 `task.start` 卻沒有結束的才是被強迫中止的證據（`bg_journal.py` 照這樣分開列）。

### 子代理（任何代理種類）

| ev | 何時 | 主要欄位 |
|---|---|---|
| `sub.start` | 子代理的工具卡開始 | `toolId`、`tool`、`title`、`prompt`、`open`（同時開著的子代理數） |
| `sub.end` | 子代理的工具卡結束 | `toolId`、`title`、`status`、`sec`、`result` |
| `sub.usage` | Claude 子代理結束時回報用量 | `toolId`、`tokens`、`toolUses`、`sec` |

上表的工具卡指 ToolKind 是 `agent` 的卡：Claude 的 Agent／Task、Codex 的子代理與 collabAgentToolCall、Antigravity 的 invoke_subagent。

`sub.end` 的 `status` 是 `processExited` 時，表示程序結束時子代理還開著，跟著結束了。

### 一輪與程序

| ev | 何時 | 主要欄位 |
|---|---|---|
| `turn.start` | 一輪開始 | `byCli`（CLI 自己開的，例如背景工作完成的通知）、`bgCount` |
| `turn.end` | 一輪結束 | `outcome`、`sec`、`bgCount`／`bg`（結束時還在跑的背景工作：代理接下來就在等它們）、`programs`、`subagents` |
| `turn.pauseForQuestion` | 代理在執行中送出非同步提問（Codex），中樞停下這一輪等使用者回答（結束的那筆 `turn.end` 是 interrupted） | `question`（第一題） |
| `turn.cliStart` | 閒置時 CLI 自己開了一輪 | `afterBackground`、`threadGoal`、`alreadyRunning` |
| `proc.start` | CLI 程序啟動 | `instance`、`cli`（版本） |
| `proc.exit` | CLI 程序結束 | `instance`、`exitCode`、`expected`、`running`、`bgCount`／`bg`（結束時還活著的背景工作）、`subagents`、`stderr`（不是預期的結束才帶） |
| `proc.close` | 中樞自己關掉 CLI 程序（2026-10-27；這時會話不發結束事件，不會有 `proc.exit`） | `why`：`idle`（閒置回收）／`accountSwitch`（另帶 `to`）／`delete`／`clear`／`rewind`／`accountRemoved`；`instance`、`running`、`idleSec`、`bgCount`／`bg`、`subagents`（還開著的子代理另記 `sub.end`，`status: "processClosed"`）、`remoteControl`。換版重開記在 `restart.*`、app 結束記在 `app.exit` |

### 背景程式（對話另開、脫離 CLI 的程式）

| ev | 何時 | 主要欄位 |
|---|---|---|
| `prog.found` | 掃描到的程式被分類 | `pid`、`name`、`cmd`、`parentPid`、`startedAt`，以及 `class` |
| `prog.exit` | 程式結束 | 同上，另有 `exitCode`、`sec`、`stoppedByUser`。分類過的一律記；沒分類的跑了 30 秒以上才記 |
| `prog.stop` | 停止一個程式 | `by`：`user`（使用者按停止）／`delete`（刪除對話時一併停止） |

`class` 的值：

- `confirmed`：撐過一輪、列在畫面上。
- `cliTask`：CLI 背景工作的程序。
- `quiet`：閒置中開的，結束時不提示。

### 換版（CLI 熱更新、app 自我更新）

| ev | 何時 | 主要欄位 |
|---|---|---|
| `update.state` | app 更新的階段或阻擋原因變了 | `stage`、`blocker`、`staged`、`userRequested`；被擋著時另有 `bgBlockers`：背景工作擋著更新的對話（`conv`、`title`、`why`、`running`、`bgCount`）。`why` 是為什麼放不開（代碼同 `restart.keep` 的 `why`；另有 `cannotDetach`〔這次排空試過放不開〕、`situation:<情況>`〔照規則不放的情況〕、`carried` 或 `carried:<原因>`〔背景工作在換帳戶時留下來的舊程序裡，而那個程序放不開：原因是那個會話的代碼、`cannotDetach`；2026-12-25 之前的版本留守的程序一律不跨換版，只寫 `carried`〕）——放得開的對話不擋更新，所以「背景工作還在跑」擋著時先看這一欄 |
| `update.drain` | 開始 app 更新的排空 | `conversations`：每個有程序的對話在做什麼（`running`、`waitingUser`、`remoteControl`、`bg`、`programs`） |
| `barrier.begin`／`barrier.ready`／`barrier.end` | 每種代理的更新屏障開始、全部停下、結束 | `provider`、`appUpdate`、`closedIdle`、`held`、`outcome`、`sec` |
| `restart.wait` | 某個對話的換版改了在等什麼 | `state`、`subject`、`waitedSec`、`running`、`bg` |
| `restart.expired` | app 更新等背景工作滿 30 分鐘，照立即套用停下（CLI 換版 2026-12-23 起不再停背景工作，不會有這一筆） | `waitedSec`、`bg`、`programs` |
| `barrier.background` | 更新 CLI 之前先等背景工作結束（手動更新；什麼都不停） | `provider`、`phase`：`waiting`（開始等）／`giveUp`（等不到，放棄這次更新；另帶 `held`、`sec`）、`conversations`（幾個對話） |
| `restart.call` | 停下或重開一個對話的程序 | `stopOnly`、`reason`、`mode`、`autoContinue`、`noContinue`、`interrupted`（被打斷的工具）、`pending`（沒回應的請求）、`hadBackground`、`bg`（被停掉的背景工作）、`subagents`、`risk` |
| `restart.result` | 停下或重開的結果 | `outcome`、`error` |
| `restart.keep` | app 更新排空：這個對話記成（或不再記成）「交棒時放開」——放得開的執行中對話、等背景工作的對話不停也不等，排空的最後一步才放開程序 | `keep`、`running`、`situation`、`bgCount`；`keep` 是 false 時 `reason`（會話一直放不開、放開失敗）或 `situation`（情況變了：開始等你回應、這一輪結束而且沒有背景工作），另帶 `why`：為什麼放不開（中樞的 waitingUser、noHost、delegation、stopRequested…，或會話的 notHosted、`control:<請求 id>`〔在途的控制請求〕、`rpc:…`、outputTooLarge〔從檢查點起的輸出超過主機留存的上限 32 MB；2027-01-01 起一輪中途每 8 MB 移一次檢查點，正常不會再出現〕、noCheckpoint…）；排空中沒記成交棒時放開的對話也記一筆（同一個原因只記一次） |
| `restart.detach` | app 更新排空的最後一步放開一個對話的程序（代理主機：這一輪與背景工作照跑，不等也不停） | `running`（放開時一輪還在執行）、`bg`、`bgCount` |
| `restart.detached` | 放開的結果 | `ok`（false＝放不開，照原本的規則到安全點停下或等背景工作）、`running`、`outBytes`（這個程序到目前的輸出量）、`replayBytes`（接回時要從檢查點重播的量，Claude／Codex；一輪中途每 8 MB 移一次檢查點，正常不到 10 MB） |
| `restart.attach` | 接回放開的程序（新版啟動後、或放棄更新時就地） | `ok`（false＝接不回去：那個程序結束掉，照 running.json 接續被中斷的一輪或請代理確認背景工作）、`afterAppRestart`、`running`（接的是還在執行的一輪） |
| `update.detached` | 排空的最後一步做完：放開了幾個程序（之後就交棒） | `count`、`started` |
| `restart.snapshot` | 排空中每 2 分鐘記一次 | `barriers`；`conversations` 列出還在等的對話：`state`、`subject`、`waitedSec`、`bg` |
| `update.abort` | 放棄這次 app 更新 | `reason` |
| `update.handoff` | 交棒給新版之前 | `conversations`：每個停下的對話的 `mode`、`whyNot`、`backgroundStopped` 等，也就是 resume.json 的摘要；另有 `drainSec` |

`restart.wait` 的 `state` 有 `WaitingTool`、`WaitingBackground`、`WaitingUser`…

### app 與接續

| ev | 何時 | 主要欄位 |
|---|---|---|
| `app.start` | app 啟動 | `release`、`build`、`afterUpdate`（這次是換版或交棒之後的啟動：帶 `--after-update`、`--after-update-failed` 或交棒的 token；2026-12-17 以前一律是 true，不能拿來判斷） |
| `app.exit` | app 結束（含換版） | `conversations`：還在執行或在等背景工作、有背景程式或子代理的對話。結束會停掉的都在這裡；`detached` 是 true 的例外——程序放開在代理主機上，這一輪與背景工作沒有停、新版接回 |
| `app.exitQuery` | Windows 問能不能登出關機時的同一份快照 | 同 `app.exit` |
| `resume.app` | app 更新後接續 | `result`：`continued`／`notContinued`；另有 `reason`、`detail`、`backgroundStopped` |
| `resume.turn` | 上次結束時還在跑的一輪接續 | `result`、`waitingBackground`、`closedByApp`、`autoResumes`、`bg` |

### 平常的快照

| ev | 何時 | 主要欄位 |
|---|---|---|
| `bg.snapshot` | 有背景工作、背景程式或子代理時，每 10 分鐘記一次 | `conversations`：`bgSec`（從開始有背景工作到現在）、`bg`、`programs`（每個程式帶 `sec`）、`subagents`、`blocksUpdate`（這個對話的背景工作擋著 app 更新時為什麼放不開，同 `update.state` 的 `why`；沒擋著是 null） |

## 常見的查法

`tools/probes/bg_journal.py` 會整理成報告：

- 每次執行的摘要。
- 每次換版排空等了誰、多久、停掉了什麼。
- 結束時還在跑的背景工作。
- 跑超過門檻的背景工作。

```bash
python -X utf8 tools/probes/bg_journal.py                       # 預設讀 %LOCALAPPDATA%\Myriagent\logs\background 最近 3 天
python -X utf8 tools/probes/bg_journal.py --days 7 --long 60    # 最近 7 天、列出跑超過 60 分鐘的背景工作
python -X utf8 tools/probes/bg_journal.py --dir <別的資料根目錄>\logs\background
```

各種問題該看哪些事件：

- **換版為什麼一直沒開始**：看 `update.state` 的 `blocker` 怎麼變。`bgBlockers` 的 `why` 是 `carried`＝那個對話換帳戶前留下的程序還算有背景工作（`carry.start` 之後一直沒有 `carry.work`／結束）：2026-12-25 起放得開的留守程序不擋更新（`carry.detached`、`carry.attach`），看到的會是 `carried:<原因>`，照原因查那個會話；之前的版本一律擋著，先看那個程序底下還有沒有東西在跑；2026-12-19 查到一個是假的（接回之後沒有重新計時的「等 CLI 自己開一輪」，已修）。`why` 是 `waitingUser` 而 `bgCount` 是空的＝代理自己開的一輪停下來等你回應、其實沒有背景工作（2026-12-23 之前的版本才會這樣擋著，回答那個對話就會繼續；之後的版本不擋）。
- **排空卡在哪個對話**：看 `restart.wait`、`restart.snapshot`（`subject` 是在等的工具或卡片）。
- **哪些背景工作被強迫中止**：
  - 看 `restart.expired`，以及之後同一個 `conv` 的 `restart.call`，它的 `bg` 就是被停掉的。
  - 看 `app.exit` 列的 `bg`、`programs`。
  - 新版那邊的 `task.end` 會是 `status: stopped` 或 `killed`＋「Orphaned…」（之前已經結束過的是 CLI 的再回報，不算）。
- **無限跑的背景工作**：
  - 看 `bg.snapshot` 的 `bgSec`、`programs[].sec`。
  - 看 `bg.start` 之後一直沒有對應的 `bg.end`。Claude 以 `taskId`、Codex 以 `stopId` 對。
  - 看 `bg.health`：`to: "server"` 的是伺服器（本來就不會結束）；`quiet`、`gone` 之後有沒有 `bg.watch`，以及接著的那一輪（`turn.start`）代理做了什麼、背景工作有沒有 `bg.end`。
- **重開後有沒有接續、接續了什麼**：看 `resume.app`、`resume.turn`，以及接著的 `turn.start`（`byCli`）。

## 不記的

- 給人看的即時畫面更新、工具卡的輸出內容。
- 沒分類、跑不到 30 秒的程序：多半是 Git Bash 前景指令中途的原生程式。
- 其他電腦的對話（副本）。
