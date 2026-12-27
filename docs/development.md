# 開發說明

## 專案結構

| 路徑 | 內容 |
|---|---|
| `src/Myriagent` | 桌面 app：WinForms 殼＋WebView2。`Hub/`（中樞：對話、佇列、換帳戶、接續…）、`Agents/`（各 CLI 的會話層）、`Accounts/`、`Cli/`、`Sync/`（同步引擎）、`Update/`（自我更新）、`Web/`（網頁介面，純顯示層） |
| `src/Myriagent.Mac` | Mac 版：編譯 `src/Myriagent` 的同一份檔案，另放 `Shell/`（視窗、WKWebView、選單列）、`Platform/`（程序、安裝、金鑰、launchd）與 `Native/`（Objective-C）；見下方「兩個平台」 |
| `src/Myriagent.Protocol` | 桌面與伺服器共用的模型、純函式規則、同步協定 DTO、信任與簽章、項目渲染（只能參考 BCL、Markdig、Newtonsoft.Json，不能有 P/Invoke 或啟動程序的程式碼） |
| `src/MyriagentHub` | 同步伺服器：ASP.NET Core＋SignalR＋SQLite；Windows 服務或 Mac 的 launchd 服務。`wwwroot/` 是登入與管理頁，網頁版 `/app/` 是嵌入的 `src/Myriagent/Web/**` |
| `src/MyriagentHubUpdater` | Hub 的安裝、自動更新、退回與移除：以系統管理員（root）執行、和服務分開。Windows 的實際步驟在 `tools/hub`、`tools/deploy` 的腳本，Mac 的在 `MacHubPlatform.cs` |
| `src/MyriagentRemote`、`src/MyriagentSchedule` | 給代理用的命令列工具（經具名管道和這台的 app 說話） |
| `tests/Myriagent.Tests`、`tests/MyriagentHub.Tests` | xUnit 單元與整合測試 |
| `tests/MyriagentHubUpdater.Tests` | Hub 安裝與更新的規則、以假的 GitHub 與假的 Mac 走完整個流程 |
| `tests/Myriagent.Mac.Tests` | 要在 Mac 上才測得到的部分（`tools/mac/Test-Mac.ps1` 經 ssh 執行） |
| `tools/` | 端到端、探針、部署與發佈工具（各自建置，用法見各自的 README） |
| `docs/` | 使用與營運文件、協定文件 |

## 建置與測試

```powershell
dotnet build Myriagent.slnx -c Release          # 最低驗證標準：0 錯誤
dotnet test Myriagent.slnx -c Release           # 桌面與 MyriagentHub 的單元測試
```

- 桌面測試裡的 `Sync.WithHub` 會從建置輸出（`src\MyriagentHub\bin\Release\net10.0\win-x64\`）複製 MyriagentHub.exe 到暫存資料夾執行，所以要先建置整個 slnx。
- app 執行中時建置會因為檔案被鎖住而失敗（MSB3027），先關掉 app。多個建置同時跑時加 `-nodeReuse:false`。
- 用獨立的資料夾執行、不碰平常的帳戶與對話：`dotnet run --project src/Myriagent -- --data <暫存資料夾>`。

### 選擇性的測試（以環境變數打開）

| 指令 | 內容 |
|---|---|
| `$env:MYRIAGENT_IT=1; dotnet test tests/Myriagent.Tests -c Release --filter "FullyQualifiedName~Integration"` | 真的 CLI（會用到訂閱額度） |
| `$env:MYRIAGENT_SYNC_IT=1; dotnet test tests/Myriagent.Tests -c Release --filter "FullyQualifiedName~Sync.LongRun."` | 同步的長情境（對 MyriagentHub 子程序，約 6 分鐘） |
| `$env:MYRIAGENT_LAUNCH_IT=1; … --filter "FullyQualifiedName~LaunchDotNetIntegration"` | 執行列的端到端（真的 dotnet build／run） |
| `$env:MYRIAGENT_SCHED_IT=1; … --filter "FullyQualifiedName~TaskSchedulerReaderTests"` | 排程頁的讀取器對真的工作排程器（建立暫時的停用排程，結束一定刪掉） |
| `$env:MYRIAGENT_DESKSVC_IT=1; … --filter "FullyQualifiedName~DeskServiceSystemIntegrationTests"` | 遠端桌面的鎖定畫面支援（開發中）真的以 LocalSystem 執行：要在「以系統管理員身分執行」的終端機裡跑；裝暫時的 `MyriagentDeskTest-…` 服務、連管道、看輸入桌面，結束一定移除 |
| `$env:MYRIAGENT_VOICE_IT=1; … --filter "FullyQualifiedName~WhisperVoiceTranscriberIntegrationTests"` | 語音訊息的本機辨識 |

### 網頁介面

網頁在 `src/Myriagent/Web/`，是純顯示層：所有狀態都在 C#，訊息協定照 [web-protocol.md](web-protocol.md)，改協定時兩邊一起改，並更新文件。

```powershell
cd tools/ui-probe
npm install
node --test rules.test.mjs settingsrules.test.mjs live-rules.test.mjs   # 網頁的純規則
node probe.mjs              # 介面探針：模擬宿主截圖，輸出到 tools/ui-probe/out/
node remote-probe.mjs       # 伺服器模式（瀏覽器版）的探針
node live-probe.mjs         # 網頁即時檢視與遠端操作的探針
```

### MyriagentHub

```powershell
dotnet build tools/acme-e2e -c Release; tools/acme-e2e/bin/Release/net10.0/acme-e2e.exe   # ACME 端到端（Pebble）
cd tools/hub-e2e; npm install
node hub-e2e.mjs            # 帳號密碼登入
node gateway.mjs            # 瀏覽器閘道
node pairing.mjs            # 配對與儀表板（要先建置 tools/fake-device）
node remote-control.mjs     # 瀏覽器遠端操作
```

- 這些工具都在暫存資料夾、自動挑選的高埠、Development 環境執行，不需要系統管理員，也不碰 443。
- 部署腳本的乾跑：`powershell -NoProfile -ExecutionPolicy Bypass -File tools/deploy/Test-MyriagentHubDeploy.ps1`（假服務、假 healthz）。

### Mac 版

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-Mac.ps1        # 對真的 macOS 的測試（經 ssh，約 15 秒）
powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-MacHub.ps1     # Hub 的測試在那台 Mac 上跑一遍（經 ssh）
powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Build-MacApp.ps1 -Out out/mac   # 建 app 與 DMG
node tools/mac/update-e2e.mjs                                                      # 自動換版的端到端（約 2 分鐘，那台 Mac 會出現 app 視窗）
```

在 Mac 上直接從原始碼建、在真的 app 裡操作、簽章與踩過的陷阱，見 [tools/mac/README.md](../tools/mac/README.md)。

### app 自我更新

```powershell
dotnet build tools/update-e2e -c Release -nodeReuse:false -p:UseSharedCompilation=false
tools/update-e2e/bin/Release/net10.0/update-e2e.exe    # 約 1 分鐘，桌面會出現 app 視窗，不要操作
tools/update-e2e/bin/Release/net10.0/update-e2e.exe --self-contained   # 同上，換成下載的安裝檔那一種（自帶 .NET）
dotnet run --project tools/release-tool -c Release -- selftest   # 打包、簽章、驗證與竄改偵測（暫時金鑰）
```

改到 `src/Myriagent/Update/`、`Program.cs` 的啟動參數或換版流程時一定要跑 update-e2e。它只用暫存資料夾；測試金鑰只經 `-p:MyriagentUpdateTestKeySpki` 注入，app 只在 `MYRIAGENT_UPDATE_E2E=1` 時認。

## 兩個平台（Windows 與 Mac）

app 與 Hub 都有 Windows 與 Mac 兩種版本，**改功能、修錯誤一律兩個版本一起**：同一份原始碼、同一個版本號、同一次發佈。Mac 專案在 slnx 裡，在 Windows 上建置就會一起編譯，共用程式碼用到 Windows 才有的東西會讓建置失敗。

- **Hub 是同一個專案**（`MyriagentHub.csproj`，發佈時換 `-r osx-arm64`），不會編譯失敗來提醒你：碰到服務、權限、路徑、記憶體與磁碟這類隨平台不同的東西，以 `OperatingSystem.IsWindows()` 分開、兩邊都寫，改完跑 `Test-MacHub.ps1`。預設路徑經 `HostInfo`，不要自己組 `%ProgramData%`。Mac 上中止連線送 FIN、不送 RST（`HubApplication.ConfigureHubKestrel` 的 `FinOnError`）：macOS 27 同一台電腦的連線，資料剛送完就 RST 的多半收不到，瀏覽器會一直等。

- **新增 Windows 專屬的程式時**：能共用的規則留在共用的檔；一整個檔都是 Windows 的，在 `Myriagent.Mac.csproj` 加一行 `Compile Remove`，並在 `Platform/` 或 `Shell/` 寫同名同介面的 Mac 實作；一個檔裡只有一段是，用 `#if !MACOS`；只差一個判斷就用 `OperatingSystem.IsWindows()`。Mac 上做不到的功能要讓畫面說得出來，不能按了沒反應。
- **路徑**：可能是 `C:\…` 或 `/Users/…`，判斷一律經 `LocalPathRules`；在電腦之間傳的相對路徑一律反斜線，收到的那一台轉成自己的。
- **畫面上的字與按鍵**：檔案總管／Finder、Ctrl／⌘ 這類隨平台不同的，C# 經 `Core/OsText.cs`、網頁經 `Web/platform.js`。
- **網頁**要同時能在 Chromium（Windows、Android）與 WebKit（Mac、iPhone）執行：沒把握的 CSS 與 API 先查支援度，不支援的要有退路。Safari 27 自己的捲動錨定補得比我們捲到最底還晚（`conversation.js` 的 `LATE_ANCHOR`／`checkPinned`）：改到貼底、捲動時以 `MYRIAGENT_PROBE_ENGINE=webkit` 跑一次 live-probe 的相關情境。`user-select` 一律連同 `-webkit-user-select` 一起寫；判斷輸入法還在選字時 `isComposing` 之外也看 `keyCode === 229`。
- **Mac 外殼的主執行緒工作一律經 `MsAsync`**（`Native/MacShell.m`）：對話框是主佇列上的一個工作在跑巢狀迴圈，`dispatch_async` 到主佇列的東西在它關掉之前都不會執行。
- **Mac 的程序沒有工作物件**：開著的 CLI 記在 `<資料根目錄>/run/cli-roots.txt`，app 當掉之後的下次啟動先結束留下來的（`ChildProcessJob.EndLeftovers`）；登出、關機與 SIGTERM 不問確認、存檔後馬上結束。
- **排程頁在 Mac 讀 launchd**：它不記上次執行的時間，以 `launchctl print` 的 `runs` 變了推出來；下次執行從 `StartCalendarInterval` 推算。
- **協定**：功能旗標 `mac1` 表示那台是 Mac；發佈的 manifest 多 `platform`（沒有＝Windows），見 [sync-protocol.md](sync-protocol.md) 14.24 與第 15 節。

## 設計重點

- **狀態只在 UI 執行緒**：`AgentHub`、`AccountManager` 不加鎖；背景工作（程序輸出、查詢、計時器）一律回到 UI 執行緒再改狀態。
- **子程序的輸出用專用執行緒讀**（`Core/PipeReadThread.cs`）：重新導向的管線讀取會長時間佔住執行緒集區的執行緒。
- **代理種類一律 `switch`**：`AgentProvider` 的分派寫成 `switch`，未知值丟例外。新增種類時，同步的分類（桌面 `SyncProviderRules`、伺服器 `AccountViewRules`）也要補上。
- **多帳戶隔離**：子程序的環境只經 `AccountRules.ApplyEnvironment` 設定（`CLAUDE_CONFIG_DIR`、`CODEX_HOME`、`GROK_HOME`，剝掉 API Key）。
- **資料相容**：新版寫出的資料，前一版必須讀得懂（只加欄位、列舉存名稱）。退回前一版時，前一版會讀到新版寫的檔。
- **同步不變式**（[sync-protocol.md](sync-protocol.md)）：排序只看伺服器的 `seq` 與對話內的 `Ord`，不比較各電腦的時鐘；每個對話只有一個寫入者；伺服器 fsync 之後才確認；遠端指令至多執行一次；AI 帳戶的憑證永不離開電腦；沒有配對時不載入任何同步元件。
- **SQLite 不用連線池**：伺服器的連線字串只由 `SqliteSetup.ConnectionString` 產生、桌面只由 `SyncStore.ConnectionString` 產生（`Pooling=False`）。
- **網頁效能**：無限循環的動畫只能動 `transform`／`opacity`；不要把 `:has()` 掛在包住大片畫面的容器上；網頁不聽 `animation*` 事件；有控制列的影片放在 iframe 裡。`tools/ui-probe` 的 `node probe.mjs --perf` 把關。
- **網頁安全**：代理產生的文字一律用 `textContent`，只有 `*html` 欄位（Markdig 停用原始 HTML）可以用 `innerHTML`；CSP 禁止 inline script；`src/Myriagent/Web/` 保持平的（不能有子資料夾：它以 `app/<檔名>` 嵌入伺服器）。

## 程式風格

- 註解、UI 文字與 commit 訊息使用臺灣繁體中文。
- C#：Allman 大括號、4 空白縮排、file-scoped namespace；`async void` 只用在事件處理器。
- 純函式規則放在 `*Rules.cs`，並附測試；新行為先寫規則，再接進流程。
- 文字檔以 LF 存進 repo（`.gitattributes`）。
- 給 Windows PowerShell 5.1 執行的腳本（`tools/hub`、`tools/deploy`、`tools/release`）只用 ASCII。

## 關於程式註解裡的文件

程式註解與部分工具的 README 會提到 `docs/plans/*.md`（設計計畫）、`docs/protocol-notes.md`（CLI 協定的實測紀錄）、`docs/ops/*.md` 與 WP、U1 之類的工作包編號。這些是原專案開發過程的內部紀錄，公開版沒有收錄；需要的協定細節都在 [web-protocol.md](web-protocol.md) 與 [sync-protocol.md](sync-protocol.md)。

## 授權

貢獻的程式碼同樣以 [PolyForm Noncommercial License 1.0.0](../LICENSE) 授權。
