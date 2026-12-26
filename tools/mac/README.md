# Mac 版的建置、測試與實機操作

Mac 版（`src/Myriagent.Mac`）和 Windows 版編譯同一份原始碼；架構與要守的規則在 [docs/development.md](../../docs/development.md) 的「兩個平台」一節。
這裡的工具都在開發機（Windows）執行，經 `ssh mac` 把需要 macOS 的部分（原生外殼、簽章、執行）交給那台 Mac；那台要有 Xcode，不必裝 .NET。

| 檔案 | 用途 |
| --- | --- |
| `Build-MacApp.ps1` | 發佈 → 在 Mac 上建原生外殼、組成 app 包、簽章、做 DMG → 抓回來（約 20 秒） |
| `Test-Mac.ps1`（`run-tests.sh`） | 執行 `tests/Myriagent.Mac.Tests`：程序、單一實例、app 包互換、守門員、遠端指令、金鑰、launchd，對真的 macOS（約 15 秒） |
| `Test-MacHub.ps1`（`run-hub-tests.sh`、`hub-tests/`） | 在 Mac 上跑 Hub 的測試（`tests/MyriagentHub.Tests` 以 `osx-arm64` 建置，加上憑證自動申請的端到端） |
| `sign-hub.sh` | Hub 發佈套件裡的執行檔與程式庫在 Mac 上簽章（`tools/release/New-HubPackage.ps1` 會叫它） |
| `update-e2e.mjs` | 自動換版的端到端：安裝、竄改與別把金鑰不裝、換版、降版不裝、閃退退回、交棒（約 1 分鐘，另要建置約 1 分鐘） |
| `drive.mjs` | 操作以探針模式執行的 app：在網頁裡執行腳本、截圖、結束 |
| `mock-claude-api.mjs` | 假的 Claude API：真的 claude CLI 不必登入、不用額度就能走完整條對話 |
| `build-on-mac.sh` | 不經開發機，直接在 Mac 上從原始碼建出 app 與 DMG（要 .NET 10 SDK 與 Xcode；建出來的是開發版、不會自己更新） |
| `package.sh`、`build-native.sh`、`signing-identity.sh` | 前面幾支在 Mac 上叫的部分 |

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-Mac.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Build-MacApp.ps1 -Out out/mac
node tools/mac/update-e2e.mjs
node tools/mac/update-e2e.mjs --reuse --applications   # 安裝位置放在「應用程式」底下，驗系統的 App 管理權限不會擋下互換
```

只改了共用程式碼時，Windows 上的 `dotnet build Myriagent.slnx` 已經把 Mac 版一起編譯了（用到 Windows 才有的東西會編譯失敗）。
改到 `src/Myriagent.Mac/` 或標了 `MACOS` 的地方另跑 `Test-Mac.ps1`；改到 `Update/`、`Install.Mac.cs`、`SingleInstance.Mac.cs`、啟動或結束的流程另跑 `update-e2e.mjs`；
改到 `Native/`、`Shell/` 就在真的 app 裡看過（下面）。
改到 `src/MyriagentHub/` 裡看平台做事的地方（`OperatingSystem.IsWindows()`、`Security/`、`Ops/`、`Tls/`）另跑 `Test-MacHub.ps1`；
改到 `src/MyriagentHubUpdater/` 跑 `dotnet test tests/MyriagentHubUpdater.Tests`，再照 [tools/hub-setup/README.md](../hub-setup/README.md) 在 Mac 上真的裝一次。

## 在真的 app 裡操作

不要用使用者的資料：app 包放進暫存資料夾，以環境變數指到暫存的資料根目錄，再用 `drive.mjs` 操作。

```bash
# 開發機：建好留在 Mac 上（印出它的位置）
powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Build-MacApp.ps1 -Out out/mac -NoDownload -KeepRemote
scp tools/mac/drive.mjs tools/mac/mock-claude-api.mjs mac:/private/tmp/try/

# Mac：假的 API（寫出 claude/settings.json），再以登入中的使用者開 app
node mock-claude-api.mjs 18999 /private/tmp/try/claude &
launchctl asuser <uid> sudo -u <使用者> env -i HOME=… PATH=/usr/bin:/bin MYRIAGENT_AGENT_DATA=/private/tmp/try/data \
  MYRIAGENT_AGENT_PROBE=/private/tmp/try/probe CLAUDE_CONFIG_DIR=/private/tmp/try/claude '…/Clode Myriagent.app/Contents/MacOS/Myriagent' &
node drive.mjs /private/tmp/try/probe wait
echo 'return document.title' | node drive.mjs /private/tmp/try/probe eval
node drive.mjs /private/tmp/try/probe shot 主畫面      # → probe/out/主畫面.png
node drive.mjs /private/tmp/try/probe quit
```

ssh 進去的工作階段沒有畫面：視窗程式一定要經 `launchctl asuser` 放進登入中的使用者的工作階段（螢幕鎖著也可以，截圖由 WebKit 自己畫）。

## 簽章

`~/myriagent-mac-build/signing/`（ssh 的使用者的家目錄）**不要刪**：裡面是自己簽的憑證（獨立的鑰匙圈）與上次建的原生外殼。
每一版都用同一張憑證簽，使用者允許過的麥克風、螢幕錄製、輔助使用換版後才不必重新允許；弄丟了只要再建一張，代價是使用者要重新允許一次。

它不是 Apple 的開發者憑證，也沒有公證：從網站下載的 app 第一次打開會被系統擋下，要到「系統設定 → 隱私權與安全性」按「仍要打開」。
經 app 自動換版的不受影響（更新包的真偽由發佈金鑰的簽章決定，見 [docs/release.md](../../docs/release.md)）。

## 已知的陷阱

- **不要讓 app 直接的子程序被暫停**（`SIGSTOP`）：.NET 收子程序的執行緒會一直空轉並握著鎖，之後開程序、收結束碼全部卡住。執行列因此中間隔一層殼層（`Launch.Mac.cs`）。
- **同步的 `Socket.Accept` 叫不醒**：關掉 socket 時 `Dispose` 一直等它，app 結束不了。要等連線一律用 `AcceptAsync(ct)`。
- **`Contents/MacOS` 底下只能放程式**：.NET 的組件放在那裡簽章不合格，所以放 `Contents/Resources/app`，執行檔裡記的組件位置由 `package.sh` 改掉。
- **換掉執行檔要用新的檔**（先寫別的名字再改名）：就地覆寫簽過章的執行檔，系統記得舊的簽章，一啟動就被結束（Code Signature Invalid）。
- **可變參數的 C 函式（`fcntl`、`open`…）不能從 C# 直接叫**：arm64 的參數傳法不同，經 `Native/` 包一層。
- **`security` 指令把相對路徑當成 `~/Library/Keychains` 底下的**；Xcode 的命令列工具附的 SDK 可能比連結器新，要用 Xcode 自己那一份。
- **WebKit 不把倍速不是 1 的動畫交給合成器**：改由主執行緒每一格推進、那一塊每一格重畫（電腦狀態面板開著時三個程序合計 37% 的一顆核心，改掉後 14%）。要依負載變快變慢的動畫照 `monitor.js` 的 `setRate`：在 WebKit 改長度、照比例改目前的時間，倍速留在 1。iPhone 的瀏覽器版也是 WebKit。量法：`ps -o time=` 量 app 與它的 `com.apple.WebKit` 程序前後差多少。
- **WebKit 的影片沒播之前是全黑的**：沒有第一格畫面，要在網址後面加 `#t=0.001`（`framedvideo.js`）。
- **從 Finder 打開的 app 工作目錄是 `/`、由別的程序開的可能是讀不到的資料夾**：CLI 會回「Can't read the current directory」，所以啟動時把工作目錄定在資料根目錄（`MacEnvironment.SettleWorkingDirectory`）。
- **對話框開著時主佇列不動**：`runModal` 若是從 `dispatch_async(dispatch_get_main_queue())` 的工作裡叫的，關掉之前主佇列的其他工作都不執行。回主執行緒一律經 `MsAsync`。驗法：確認框開著時以 `drive.mjs eval` 按核准，畫面要照常更新。
- **登出、關機時 `applicationShouldTerminate` 回 Cancel 會讓整台登不出去**：以結束事件的 `why?` 屬性認（`rlgo`、`rrst`、`rsdn`…），是的話馬上存檔、答應結束。
- **選檔與選資料夾要自己做**（`runOpenPanelWithParameters`）：`webkitdirectory` 看 `allowsDirectories`；網頁拿不到路徑，路徑先經墊片交過去才回覆選好的檔。
- **全螢幕中直接藏起視窗會留下一整片黑的空間**：先退出全螢幕、退完才藏。螢幕鎖著時進不了全螢幕（最小的視窗程式也一樣），這項只有解鎖時驗得到。
- **ScreenCaptureKit 不看視窗的 `sharingType`**（macOS 15 起）：不想被擷取的視窗要列進 `excludingWindows`。
- **`NSData.hash` 只看開頭 80 個位元組**：拿它認圖片內容，每一張都一樣。
- **`launchctl kickstart` 之後 `list` 的結束碼、`print` 的 `runs` 才會變**，都沒有時間；`StartCalendarInterval` 沒寫的欄位是「每一個」——只寫 `Hour` 的那一小時每分鐘都跑。
- **讀子程序的輸出要先開始讀再等它結束**，等不到要有上限：殼層的登入設定檔可能開了背景程式，管線一直不關（`ReadBetweenMarkers` 讀到第二個記號就好）。
- **模擬系統送來的事件**（登出、結束、選檔）：測試用的 app 包沒有開強化執行環境，可以用 `DYLD_INSERT_LIBRARIES` 注入一小段程式對自己送 Apple event、換掉 `NSOpenPanel` 的 `runModal`；經 `osascript` 從外面送會跳出自動化的權限詢問。
- **`/usr/bin/git`、`/usr/bin/python3` 可能只是空殼**：沒裝開發者工具時一執行就跳出安裝視窗，找工具時要先確認（`xcode-select -p`）。
