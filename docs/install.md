# 安裝 Clode Myriagent（桌面 app）

**多數人只需要下面這一節**：下載安裝檔、安裝，之後會自動更新。第 1 節起說明從原始碼建置與安裝；第 6～8 節（資料位置、移除、安全須知）兩種安裝方式都適用，Mac 的差別在第 9 節。只用一台電腦的話，看完這份就能開始使用；要讓多台電腦同步、用手機操作，另外照 [hub-setup.md](hub-setup.md) 架設 MyriagentHub。

## 下載安裝檔（建議）

| 平台 | 安裝檔 | 需要 |
|---|---|---|
| Windows | [Myriagent-Windows-Setup.exe](https://github.com/clodeku/myriagent/releases/latest/download/Myriagent-Windows-Setup.exe) | Windows 10 22H2 或 Windows 11，x64；不需要系統管理員，也不必先裝 .NET |
| Mac | [Myriagent-Mac.dmg](https://github.com/clodeku/myriagent/releases/latest/download/Myriagent-Mac.dmg) | macOS 14 以上、Apple 晶片（M 系列） |

**Windows**：執行安裝檔，按「安裝」就好，裝完會自動開啟；之後從開始選單的「Clode Myriagent」開啟。第一次執行時 SmartScreen 會警告（安裝檔沒有程式碼簽章），按「其他資訊 → 仍要執行」。

**Mac**：打開 `.dmg`，把「Clode Myriagent」拖進「應用程式」，之後從那裡開啟。第一次會被系統擋下（沒有 Apple 的公證）：到「系統設定 → 隱私權與安全性」，往下找到它、按「仍要打開」。

想確認下載的檔沒有被動過，可以和[發佈頁](https://github.com/clodeku/myriagent/releases/latest)的 `SHA256SUMS.txt` 比對：Windows 用 `Get-FileHash <檔案>`，Mac 用 `shasum -a 256 <檔案>`。

**自動更新**：app 每幾個小時檢查一次 GitHub 的發佈，在背景下載並驗證簽章，等你沒在使用時換版（怎麼換見第 5 節）。不想自動更新，可以在「設定 → 版本與更新」關掉。重新下載安裝檔再裝一次也可以，帳戶與對話都會保留。

還需要至少一種代理 CLI（第 1 節的「代理 CLI」）；可以先不裝，開啟 app 後在「設定 → CLI」安裝。

用安裝檔裝的 Windows 版不含「鎖定畫面支援」這個選用服務（從其他電腦遠端桌面時操作鎖定畫面用），其他功能相同；需要它的話，請照第 4 節從原始碼安裝。

## 1. 準備

| 項目 | 說明 |
|---|---|
| 作業系統 | Windows 10 22H2 或 Windows 11，x64 |
| [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | 建置用；裝了 SDK 就有執行需要的 Desktop Runtime |
| [Git](https://git-scm.com/download/win) | 取得原始碼；版本號也取自 git 的提交數 |
| WebView2 Runtime | Windows 11 內建；Windows 10 沒有的話從 [Microsoft](https://developer.microsoft.com/microsoft-edge/webview2/) 安裝 |
| 代理 CLI（至少一種） | 見下一節；也可以先不裝，開啟 app 後在「設定 → CLI」安裝 |
| 選用：ffmpeg | 放在 PATH 上時，附加的影片會擷取畫面給代理看；語音訊息的解碼也用它 |
| 選用：Python 3＋faster-whisper | 語音訊息（錄音轉逐字稿）用；沒有的話麥克風鈕不會出現 |

### 代理 CLI

每種代理都要用它自己的官方 CLI 與訂閱帳戶。只要裝你有訂閱的那幾種：

| 代理 | CLI | 安裝方式 |
|---|---|---|
| Claude Code | `claude` | [官方文件](https://docs.claude.com/claude-code) |
| Codex | `codex` | [openai/codex](https://github.com/openai/codex) |
| Grok Build | `grok` | [x.ai/cli](https://x.ai/cli)：`irm https://x.ai/cli/install.ps1 \| iex` |
| Antigravity | `agy` | [官方文件](https://antigravity.google/docs/cli) |

CLI 的登入不必先做，在 app 裡登入就好（見 [usage.md](usage.md) 的「帳戶」）。

## 2. 取得原始碼與建置

```powershell
git clone https://github.com/clodeku/myriagent.git
cd myriagent
dotnet build Myriagent.slnx -c Release
```

建置會產生桌面 app、伺服器與兩個測試專案，最後應該顯示「0 個錯誤」。想確認一切正常，可以跑單元測試（約 15 分鐘）：

```powershell
dotnet test Myriagent.slnx -c Release
```

## 3. 試用（不安裝）

```powershell
dotnet run --project src/Myriagent -c Release
```

這樣執行的是「開發版」：功能完整，但不會自動更新，也不能設定開機自動啟動。資料一樣放在 `%LOCALAPPDATA%\Myriagent\`（第 6 節），之後安裝時會沿用同一份帳戶與對話。

想用另一個資料夾試用、完全不碰平常的帳戶與對話，可以這樣執行：

```powershell
dotnet run --project src/Myriagent -c Release -- --data D:\myriagent-test
```

## 4. 安裝到這台電腦（建議）

受管理的安裝會放在 `%LOCALAPPDATA%\Programs\Myriagent\`，並建立開始選單捷徑「Clode Myriagent」、在「設定 → 應用程式」登記移除項目，之後才能設定開機自動啟動與自動更新。不需要系統管理員權限。

1. 以這次提交的版本號發佈一份：

   ```powershell
   $commit = git rev-parse HEAD
   $count = git rev-list --count HEAD
   dotnet publish src/Myriagent/Myriagent.csproj -c Release -r win-x64 --self-contained false -o out\desktop `
       -p:Version=0.2.$count -p:SourceRevisionId=$commit
   ```

   版本號是 `Myriagent.csproj` 的「主.次」加上提交數，所以每個新提交的版本都比較大。`SourceRevisionId` 讓 app 知道自己是哪一個提交；沒有它的建置會被當成開發版，不能安裝。

2. 執行 `out\desktop\Myriagent.exe`。
3. 到「設定 → 版本與更新」按「安裝到這台電腦」。app 會把自己複製到安裝位置，然後從那裡重新啟動。之後一律從開始選單的「Clode Myriagent」開啟。
4. 想要開機自動啟動，在「設定 → 一般」打開「開機時自動啟動」。

`out\desktop` 資料夾安裝完就可以刪掉。

### 做成一個安裝檔（給別台電腦或別人）

要把 app 給別台電腦或別人安裝，可以包成**一個 exe 的安裝程式**：自帶 .NET，對方不必先裝任何東西，也不需要系統管理員權限。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/setup/New-Setup.ps1                 # 單機版：不配對、不同步、不自動更新
powershell -NoProfile -ExecutionPolicy Bypass -File tools/setup/New-Setup.ps1 -Edition full   # 一般的 app（可以配對 Hub）
```

一般使用者直接用上面「下載安裝檔」那一份就好；這裡是要發給別人自己改過的版本、或不連任何伺服器的單機版時用。這樣建的安裝檔不會看 GitHub，不會自己更新（要的話照 [release.md](release.md) 的「公開發佈」）。

輸出在 `out\setup\`（安裝檔與 `setup.json`）。對方執行安裝檔、按「安裝」就好；已經裝過的話會換成這一版，帳戶與對話都保留。安裝檔沒有程式碼簽章，第一次執行時 Windows SmartScreen 會警告。Mac 的 DMG 用 `tools/mac/Build-MacApp.ps1` 或 `tools/mac/build-on-mac.sh` 建（第 9 節）。單機版與一般版的差別、運作方式與測試方法見 [tools/setup/README.md](../tools/setup/README.md)；要放在自己的 Hub 給人下載，見 [hub-setup.md](hub-setup.md) 的「放安裝檔給人下載」。

## 5. 更新

### 用安裝檔裝的，或配對了會發佈新版的 Hub：自動更新

用安裝檔裝的看這個專案在 GitHub 的發佈；配對到 Hub、而且 Hub 的主人用自己的金鑰發佈新版時，也看 Hub 的（[release.md](release.md)），取比較新的那一版。每台電腦在背景下載並驗證簽章，等你沒在使用時，讓所有對話停在安全點再換版。新版通過健康檢查才算數；失敗或之後連續閃退，會自動退回前一版。換版後，停下的對話會自動接續。

### 從原始碼安裝、沒有 Hub：手動更新

```powershell
git pull
# 照第 4 節第 1 步重新發佈（提交數會變大）
out\desktop\Myriagent.exe
```

新版會自動請正在執行的舊版交棒。舊版排空對話後結束，新版接手並提示你安裝；在「設定 → 版本與更新」按「安裝到這台電腦」即可。帳戶、對話與設定都會沿用。

## 6. 資料放在哪裡

| 位置 | 內容 |
|---|---|
| `%LOCALAPPDATA%\Myriagent\` | 資料根目錄：`settings.json`、`accounts.json`、`conversations\{對話}\`（紀錄、附件、排隊中的訊息、預設工作資料夾）、`usage\`、`schedules\`、`logs\` |
| `%LOCALAPPDATA%\Myriagent\accounts\{帳戶}\` | 在 app 裡新增的隔離帳戶的設定資料夾（Claude 的 `CLAUDE_CONFIG_DIR`、Codex 的 `CODEX_HOME`、Grok 的 `GROK_HOME`），內含該帳戶的登入憑證 |
| `~\.claude`、`~\.codex`、`~\.grok` | 這台電腦原本的 CLI 帳戶（app 稱為「預設帳戶」，直接沿用，不搬移） |
| `%LOCALAPPDATA%\Programs\Myriagent\` | 受管理的安裝：`versions\<版本>\`、指向目前版的 `current`、`updater-state.json` |

執行時加 `--data <資料夾>`，可以把資料根目錄換到別處。不同資料根目錄的 app 可以同時執行，彼此不影響。

### 使用問題記錄

app 當掉、出錯、操作失敗、代理的一輪失敗或畫面停住時，會在 `%LOCALAPPDATA%\Myriagent\logs\problems\` 記一筆，保留 90 天。它只存在這台電腦、不會自動傳出去；對話內容、檔案名稱、網址、帳戶與電腦名稱都不會寫進去。

到「設定 → 版本與更新 → 使用問題記錄」可以看最近的問題、匯出成文字檔、回報問題（在瀏覽器打開填好內容的 GitHub 新議題，你看過、按下送出才會公開）、清除，或把記錄整個關掉。詳細見 [problem-log.md](problem-log.md)。

## 7. 移除

到「設定 → 應用程式」找到「Clode Myriagent」，按「解除安裝」。移除只會刪掉程式、捷徑與開機自動啟動，**資料根目錄會保留**；確定不要了，再手動刪除 `%LOCALAPPDATA%\Myriagent\`。各 CLI 原本的 `~\.claude`、`~\.codex` 不受影響。

## 8. 安全須知

- 子程序一律剝除 `ANTHROPIC_API_KEY`、`OPENAI_API_KEY`、`XAI_API_KEY` 等環境變數，確保走訂閱額度，不會意外產生 API 費用。
- app 不會自己更新（refresh）Claude 的 OAuth 權杖，以免把 CLI 登出。閒置帳戶的權杖過期時，會借用同一個身分的其他權杖唯讀查用量；借不到時，會開一個不送訊息的 Claude 程序代查。後者每個帳戶每小時最多一次，可以在設定關掉。
- 介面有嚴格的 CSP，代理回覆的 Markdown 停用原始 HTML，外站圖片不自動載入；執行檔與腳本只在檔案總管（Mac 是 Finder）中選取，不直接執行；UNC 路徑一律不處理。
- 「完全自動」權限模式下，代理會不經詢問就執行指令、修改檔案。只在你信任、而且有備份的工作資料夾使用。

## 9. Mac 版

Mac 版和 Windows 版是同一份原始碼、同一個版本號，功能也相同，差別列在這一節最後。

### 需要什麼

| 項目 | 說明 |
|---|---|
| 系統 | macOS 14 以上、Apple 晶片（M 系列）。Intel 的 Mac 沒有 |
| 執行 | 不必另外安裝任何東西：.NET 包在 app 裡，畫面用系統內建的 WebKit |
| 代理 CLI | 同第 1 節，至少一種；也可以先不裝，開啟 app 後在「設定 → CLI」安裝 |
| 建置 | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 與 Xcode。也可以在 Windows 上建，再經 `ssh` 把簽章與打包交給一台裝了 Xcode 的 Mac（那台不必裝 .NET） |

### 建置

在 Mac 上：

```bash
git clone https://github.com/clodeku/myriagent.git
cd myriagent
tools/mac/build-on-mac.sh                       # 一般的 app，輸出在 out/mac：Clode Myriagent.app 與 .dmg
EDITION=standalone tools/mac/build-on-mac.sh    # 單機版（不配對、不同步、不自動更新）
```

這樣建出來的是開發版：功能完整，但不會自己更新。下載的安裝檔會。

### 安裝

下載的與自己建的裝法一樣：

1. 打開 `.dmg`，把「Clode Myriagent」拖進「應用程式」，之後從那裡開啟。
2. 從網路下載的 app 第一次打開會被系統擋下（app 沒有 Apple 的公證）：到「系統設定 → 隱私權與安全性」，往下找到這個 app、按「仍要打開」。自己建的、用 `scp` 或隨身碟拿過去的通常不會。
3. 用到語音訊息、遠端桌面時，系統會問要不要允許麥克風、螢幕錄製、輔助使用。沒用到就不會問。
4. 想要登入時自動啟動，在「設定 → 一般」打開。

關掉視窗後 app 留在選單列（畫面右上角），對話照樣在背景執行；要結束按 ⌘Q。

### 資料放在哪裡

| 位置 | 內容 |
|---|---|
| `~/Library/Application Support/Myriagent/` | 資料根目錄，內容同第 6 節 |
| `~/Library/Application Support/Myriagent/app/` | 自動更新下載的版本、前一版與更新的狀態 |
| `~/Library/LaunchAgents/app.myriagent.autostart.plist` | 打開「登入時自動啟動」才有 |
| `~/.claude`、`~/.codex`、`~/.grok` | 這台 Mac 原本的 CLI 帳戶，直接沿用、不搬移 |

### 移除

先在設定關掉「登入時自動啟動」，結束 app，再把「應用程式」裡的「Clode Myriagent」丟進垃圾桶。資料根目錄會保留；確定不要了再手動刪除。

### 和 Windows 版不同的地方

- 沒有「執行中的對話在換版時不停下來」的代理主機：換版時對話停在安全點，由新版自動接續。
- 遠端桌面看得到、也能操作這台 Mac，但鎖定畫面不行。
- 電腦狀態面板沒有 CPU 溫度；檔案傳輸沒有「網路芳鄰」（已經掛載的網路磁碟可以）。
- 排程頁讀的是你自己的 launchd 排程（`~/Library/LaunchAgents`）。
- 快速鍵的 Ctrl 換成 ⌘。
