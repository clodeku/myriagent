# 架設 MyriagentHub

MyriagentHub 是多電腦同步與網頁版的伺服器。架設之後可以：

- 讓多台電腦同步帳戶目錄、用量與對話，在任何一台都看得到其他電腦的對話；
- 用手機或任何瀏覽器打開網頁版（`https://<你的網域>/app/`），遠端看、遠端操作；
- 讓對話裡的代理用 `myriagent-remote` 在其他電腦執行指令；
- 建立協作人帳號、分享對話；
- 發佈桌面新版，讓所有電腦自動更新（[release.md](release.md)）。

只用一台電腦、不需要遠端的話，可以不架。

## 1. 你需要準備

| 項目 | 說明 |
|---|---|
| 一台長時間開機的電腦（Hub 主機） | **Windows**：Windows 10／11 或 Windows Server 2019 以上，x64。**Mac**：macOS 14 以上、Apple 晶片。可以和桌面 app 是同一台，但要一直開著。其他電腦是什麼平台都可以連 |
| 網域名稱 | 例如 `hub.example.com`，DNS 的 A（或 AAAA）記錄指到 Hub 主機的對外 IP |
| TCP 443 | 從網際網路連得到 Hub 主機的 443（家用網路要在路由器設定連接埠轉送）。憑證以 Let's Encrypt 的 TLS-ALPN-01 在 443 上驗證，**不能換成其他連接埠** |
| 443 沒有被占用 | IIS、其他網站伺服器、VPN 或代理程式不能聽 443；安裝時會檢查 |
| 磁碟空間 | 預設要保留 **40 GB** 可用空間：低於它時不收新的附件、不做備份（可調整，見第 8 節） |
| 權限 | Hub 主機的系統管理員（只在安裝時需要；服務本身以低權限的專用帳號執行） |

> 為什麼一定要公開的網域與正式憑證？桌面 app 只接受瀏覽器信任的 TLS 憑證；配對時還會另外釘選伺服器的身分金鑰，之後每次連線都會驗證。手機的瀏覽器也需要正式憑證才能使用網頁版。

## 2. 用安裝檔安裝（建議）

挑 Hub 主機的平台下載。兩種是同一份程式，功能相同；安裝檔自帶 .NET，不必先裝任何東西。

> Windows 版 Hub 的安裝檔是新的：安裝、更新與退回的流程有自動測試，但還沒有在真的 Windows 主機上完整跑過一次（Mac 版跑過）。裝的時候遇到問題請到 [Issues](https://github.com/clodeku/myriagent/issues) 回報；急著用的話可以改用第 4 節的從原始碼安裝。

| Hub 主機 | 安裝檔 |
|---|---|
| Windows | [MyriagentHub-Windows-Setup.exe](https://github.com/clodeku/myriagent/releases/latest/download/MyriagentHub-Windows-Setup.exe) |
| Mac | [MyriagentHub-Mac.dmg](https://github.com/clodeku/myriagent/releases/latest/download/MyriagentHub-Mac.dmg) |

### Windows

1. 執行 `MyriagentHub-Windows-Setup.exe`。SmartScreen 警告時按「其他資訊 → 仍要執行」（安裝檔沒有程式碼簽章），再同意系統管理員權限。
2. 填網域名稱（電子郵件可以不填），按「安裝」。
3. 完成後畫面上有**網址、帳號與隨機產生的密碼**。把密碼記下來，按「開啟網頁」登入。

安裝程式會建立 Windows 服務 `MyriagentHub`（開機自動啟動）、只開放給這個服務的防火牆規則，以及自動更新的排程。請把「設定 → 系統 → 電源」的自動睡眠關掉：電腦睡著時 Hub 也連不到。

### Mac

1. 打開 `MyriagentHub-Mac.dmg`，執行裡面的安裝程式。第一次會被系統擋下（沒有 Apple 的公證）：到「系統設定 → 隱私權與安全性」按「仍要打開」。
2. 填網域名稱（電子郵件可以不填），按「安裝」，輸入這台 Mac 的管理者密碼。
3. 完成後畫面上有**網址、帳號與隨機產生的密碼**。把密碼記下來，按「開啟網頁」登入。

安裝程式會建立 launchd 的系統服務 `app.myriagent.hub`（開機就啟動，不必有人登入），以專用的隱藏帳號 `_myriagenthub` 執行。執行期間這台 Mac 不會自動睡眠；筆電請接著電源、不要闔上。

第一次安裝之後大約要一分鐘才會拿到正式的憑證，這之前瀏覽器會顯示不安全的警告。從另一台電腦或手機的行動網路打開 `https://hub.example.com/healthz`，看到 `{"status":"ok",…}` 就表示裝好了；一直是憑證錯誤時見第 10 節的「憑證」。

### 沒有畫面的主機

Windows，在系統管理員的命令提示字元（結果寫在標準輸出，要導到檔案才看得到；第一次登入的密碼也在裡面，看完請刪掉）：

```bat
MyriagentHub-Windows-Setup.exe /quiet /domain:hub.example.com /email:you@example.com > result.txt
```

Mac，經 `ssh`：

```bash
hdiutil attach MyriagentHub-Mac.dmg
sudo "/Volumes/Myriagent Hub/Install Myriagent Hub.app/Contents/MacOS/MyriagentHubSetup" --quiet --domain hub.example.com --email you@example.com
hdiutil detach "/Volumes/Myriagent Hub"
```

### 已經從原始碼安裝過

直接執行安裝檔、按「更新」，會換成這一版並開始自動更新；設定、帳號、對話與配對都保留。

## 3. 自動更新與移除

用安裝檔裝的 Hub 會自己更新：

- 每天凌晨 04:00～06:00 檢查 [GitHub 的發佈](https://github.com/clodeku/myriagent/releases)，有新版就下載，**驗過簽章與每個檔的雜湊才換**。那段時間沒開機的話，超過 36 小時沒檢查時白天也會做。
- 換版前先通知已連線的電腦，再停止服務、複製一份資料庫、換上新版。停機通常 10 秒左右，桌面會自動重連。
- 新版在 90 秒內沒有正常運作，就**自動換回原本那一版**，之後不再試同一版。
- 在 Hub 網頁的「版本」頁（`https://<你的網域>/#releases`）的「Hub 更新」看得到目前的版本與上次的結果，也可以按「立即更新」或關掉「自動更新」。

在 Hub 主機上也可以用指令（Windows 用系統管理員的 PowerShell，Mac 前面加 `sudo`）：

| 作用 | Windows | Mac |
|---|---|---|
| 狀態 | `C:\Services\MyriagentHub\current\MyriagentHubUpdater.exe status` | `/usr/local/myriagenthub/current/MyriagentHubUpdater status` |
| 現在就更新 | `… update` | `… update` |
| 只檢查 | `… update --check` | `… update --check` |
| 開關自動更新 | `… auto off`、`… auto on` | 同左 |

也可以重新下載安裝檔、按「更新」。同一版再執行一次可以改網域、修復沒有在執行的 Hub，或讓自己編輯過的設定檔生效：需要時會重新啟動服務。

**移除**：Windows 在「設定 → 應用程式」解除安裝「Myriagent Hub」；Mac 再打開一次安裝程式、按「移除 Hub…」。資料（帳號、對話、備份）會留著，之後再安裝會沿用。要連資料一起刪除，改用 `MyriagentHubUpdater uninstall --delete-data`（不能復原）。Mac 會留下 `_myriagenthub` 這個不能登入的隱藏帳號：macOS 不允許安裝程式刪除帳號。

## 4. 從原始碼安裝（Windows）

想用自己改過的版本、或想在每次更新前先看過，可以在 Hub 主機上自己建置。這樣裝的 Hub **不會自動更新**，更新見第 7 節。另外需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 與 [Git](https://git-scm.com/download/win)。Mac 請用安裝檔；要建自己的 Mac 安裝檔見 [release.md](release.md)。

### 取得原始碼

以系統管理員開啟 PowerShell：

```powershell
git clone https://github.com/clodeku/myriagent.git C:\src\myriagent
cd C:\src\myriagent
```

### 一次性設定

先乾跑看看會做哪些事（不會改任何東西）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Setup-MyriagentHub.ps1 -Domain hub.example.com -AcmeEmail you@example.com -WhatIf
```

沒問題就正式執行（拿掉 `-WhatIf`）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Setup-MyriagentHub.ps1 -Domain hub.example.com -AcmeEmail you@example.com
```

腳本做的事（每一步都先檢查現況，重跑是安全的）：

1. 檢查 TCP 443 有沒有被別的程式占用。
2. 建立資料夾：程式在 `C:\Services\MyriagentHub\`，資料在 `C:\ProgramData\MyriagentHub\`。
3. 建立 Windows 服務 `MyriagentHub`：虛擬帳戶 `NT SERVICE\MyriagentHub`、延遲自動啟動、失敗時自動重啟。
4. 只在這兩個資料夾設權限：移除繼承，只有 Administrators、SYSTEM 與服務帳戶能存取；程式資料夾另外讓一般使用者讀取（從「設定 → 應用程式」移除時要執行裡面的程式），資料夾裡沒有密碼與資料。
5. 確認服務帳戶能以服務身分登入；不行的話，自動改用替代方案。
6. 防火牆規則 `MyriagentHub-HTTPS-In`：允許 TCP 443 輸入，只限這個服務。
7. 事件記錄來源 `MyriagentHub`。
8. 寫入設定檔 `C:\ProgramData\MyriagentHub\config\appsettings.Production.json`（網域、連接埠 443、開啟 Let's Encrypt）。已經存在就不改。

`-AcmeEmail` 可以省略。填了的話，Let's Encrypt 會在憑證有問題時寫信通知你。

### 安裝第一版

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Update-MyriagentHub.ps1
```

腳本會依序：

1. 以目前的提交建置 MyriagentHub。自含式發佈，Hub 主機不必另外安裝 ASP.NET Core 執行階段。
2. 打包成發佈套件（zip，加上逐檔 SHA-256 的 manifest）。
3. 安裝：預檢新版能不能讀現有的資料、停止服務、停機複製資料庫、把 `current` 改指到新版、啟動，並在 60 秒內通過健康閘門（`running.json`、隔離自檢、`/healthz` 都要正常）。沒通過的話，自動退回上一版。

結束碼 0 表示已經上線。第一次啟動時，服務會先向 Let's Encrypt 的測試環境驗證一次，通過後再申請正式憑證，大約一分鐘。

### 確認

從另一台電腦（或手機的行動網路）打開：

```
https://hub.example.com/healthz      → {"status":"ok","build":"<提交前 7 碼>"}
https://hub.example.com/             → 登入頁
```

瀏覽器顯示憑證錯誤的話，表示正式憑證還沒申請成功，見第 10 節的「憑證」。

## 5. 第一次登入：立刻改密碼

擁有者帳號是 `admin`。第一次的密碼看你怎麼裝：

- **用安裝檔裝的**：隨機產生，安裝完成的畫面上有。沒記到的話，在你換密碼之前，重新執行一次安裝檔就會再顯示。
- **從原始碼裝的**：預設密碼 `changeme2026`。

1. 打開 `https://hub.example.com/`，以 `admin` 與那組密碼登入。
2. 在「帳戶」頁的「改密碼」設定新密碼（至少 8 個字元）。

所有使用這份原始碼的人都知道預設密碼，所以一定要改。擁有者還在用預設密碼時，桌面會拒絕層級較高的遠端操作。忘記密碼時，可以在 Hub 主機上執行 `admin reset-owner` 改回預設密碼（第 8 節）。

## 6. 配對電腦

每台要同步的電腦都配對一次：

1. 在那台電腦的 Clode Myriagent 開啟「設定 → 多電腦同步」。
2. 「Hub 網址」填 `https://hub.example.com`，「這台的名稱」可以留空（用電腦名稱），按「連接到 Hub」。
3. 畫面會顯示配對碼、一個網址與這台的指紋。在手機或任何已登入 Hub 的瀏覽器打開那個網址（或在 Hub 的「核准電腦的配對」輸入配對碼）。
4. 確認核准頁顯示的指紋和電腦上的相同，再按核准（要再輸入一次密碼）。

配對完成後，這台電腦的帳戶清單、用量與對話會開始同步。之後：

- **網頁版**：`https://hub.example.com/app/`。手機可以把它加到主畫面。
- **遠端操作的權限**：在每台電腦的「設定 → 多電腦同步」選擇其他電腦能不能操作這台（不接受、只能查看、可以操作），另外還有「允許遠端使用完全自動」「允許其他電腦的代理在這台執行指令」兩個開關，預設都是關的。這些都只能在那台電腦本機修改，伺服器無法替它打開。
- **撤銷電腦**：在 Hub 網頁的「電腦」頁撤銷或刪除。在電腦上「解除配對」只會刪掉那台保存的同步資料，伺服器上還是要另外撤銷。

## 7. 更新 Hub（從原始碼安裝的）

用安裝檔裝的會自動更新，見第 3 節。

```powershell
cd C:\src\myriagent
git pull
powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Update-MyriagentHub.ps1
```

更新時，服務會先通知已連線的電腦稍後重連，再停機換版；停機通常不到 10 秒，桌面會自動重連。新版沒通過健康閘門就自動退回，資料庫在換版前另外複製一份到 `backups\predeploy-<版本>\`。

**手動切回某一版**（舊版還留在 `C:\Services\MyriagentHub\releases\` 裡，預設保留最近 3 版）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\Services\MyriagentHub\tools\Install-MyriagentHubRelease.ps1 -SwitchTo 0.2.0-1a2b3c4
```

注意：退回只會換回程式，不會還原資料庫。新版的資料庫遷移只會新增欄位與資料表，所以前一版照樣讀得懂。

## 8. 管理指令

所有管理指令都在 Hub 主機上，以系統管理員執行（沒有任何網路管理端點）：

```powershell
C:\Services\MyriagentHub\current\MyriagentHub.exe admin <指令>        # Windows
```

```bash
sudo /usr/local/myriagenthub/current/MyriagentHub admin <指令>         # Mac
```

| 指令 | 作用 |
|---|---|
| `status` | 服務狀態、版本、憑證、伺服器身分指紋（桌面要你確認伺服器身分時，和它比對） |
| `reset-owner` | 擁有者 `admin` 的密碼改回預設、登出所有瀏覽器 |
| `backup-now` | 立刻備份一次 |
| `restore --from <備份資料夾>` | 從備份還原（先停止服務，見下面的「停止與啟動服務」） |
| `cert-renew [--force]` | 清掉失敗的退避、立刻重新檢查憑證；`--force` 直接續期 |
| `rotate-hub-identity` | 輪換伺服器身分金鑰（各電腦下次連線時自動改釘） |
| `drain`／`undrain` | 暫停／恢復接受新的同步工作（維護前用） |
| `selftest` | 重跑隔離自檢 |
| `verify-audit` | 驗證稽核記錄的雜湊鏈 |
| `app-releases`、`app-devices`、`app-release-withdraw <版本>` | 桌面發佈：列出版本、各電腦的版本、撤回一版（[release.md](release.md)） |
| `desk-check` | Hub 主機的遠端桌面走一遍（連服務、在主控台開幫手、擷取主螢幕一張存進 `diag\`、注入一個沒有作用的按鍵），回每一步的結果；見下面的「從其他電腦遠端桌面到 Hub 主機」 |
| `stop` | 正常停止服務（Mac 會自己再啟動，要停下來見下面） |

### 停止與啟動服務

| | Windows | Mac |
|---|---|---|
| 停止 | `Stop-Service MyriagentHub` | `sudo launchctl bootout system/app.myriagent.hub` |
| 啟動 | `Start-Service MyriagentHub` | `sudo launchctl bootstrap system /Library/LaunchDaemons/app.myriagent.hub.plist` |
| 重新啟動 | `Restart-Service MyriagentHub` | `sudo launchctl kickstart -k system/app.myriagent.hub` |

### 資料夾與記錄

下表以 Windows 的資料夾寫；Mac 的資料根是 `/Library/Application Support/MyriagentHub/`、程式在 `/usr/local/myriagenthub/`，底下的內容相同。

| 位置 | 內容 |
|---|---|
| `C:\ProgramData\MyriagentHub\config\` | 設定檔（換版不會被覆蓋） |
| `…\db\` | `hub.db`（帳號、電腦、稽核）、`sync.db`（同步資料），SQLite |
| `…\secrets\` | 伺服器身分金鑰、ACME 帳戶金鑰、TLS 憑證、Data Protection 金鑰（加密，只有這台電腦解得開） |
| `…\backups\daily\` | 每日備份（本機時間 03:30；保留 7 份每日加 4 份每週，合計 100 GB 以內） |
| `…\blobs\` | 附件、縮圖等內容 |
| `…\diag\myriagenthub-yyyyMMdd.log` | 服務記錄（JSON 行，保留 14 天） |
| `C:\Services\MyriagentHub\logs\` | 安裝與更新的記錄（`updater-*.log`、`deploy-*.log`） |
| Windows 事件檢視器 → 應用程式 | 來源 `MyriagentHub` 的啟動、停止與錯誤（Mac 只有上面的記錄檔） |

### 遇到問題時：下載問題記錄

登入 Hub 的網頁，打開版本頁（`https://<你的網域>/#releases`），最下面的「使用問題記錄」可以下載一個文字檔：最近 14 天的警告與錯誤、更新失敗的原因，網址、信箱、IP、路徑、電腦與協作人的名稱都已經換掉。用安裝檔裝的 Hub 另有「回報問題」，會開好 GitHub 的新議題。都不會自動傳出去（見 [problem-log.md](problem-log.md)）。

### 放安裝檔給人下載（選用）

Hub 可以把 `tools/setup/New-Setup.ps1` 建出來的安裝檔（見 [install.md](install.md) 的「做成一個安裝檔」）放在 `https://<你的網域>/myriagent` 給人下載，不用登入：

1. 以系統管理員把安裝檔複製到 `C:\ProgramData\MyriagentHub\downloads\myriagent\`（資料夾由服務啟動時建立）。
2. 再把同一次建置的 `setup.json` 放進去、檔名改成 `latest.json`。**先放 exe、最後才放 `latest.json`**：兩者對得上（檔名、大小）服務才給下載。
3. 刪掉資料夾裡舊版的安裝檔。
4. 選用：Mac 的 `.dmg`（`tools/mac/Build-MacApp.ps1 -Edition standalone -Version <版本> -Out out\mac`）也可以放在同一個資料夾，檔名不能有空白，同樣最後才放它的說明檔 `latest-mac.json`。下載頁就會同時列出 Windows 與 Mac；沒放就只有 Windows。

   ```powershell
   $dir = 'C:\ProgramData\MyriagentHub\downloads\myriagent'; $version = '0.2.900'; $file = "Myriagent-$version.dmg"
   Copy-Item 'out\mac\Clode Myriagent.dmg' "$dir\$file"
   [ordered]@{ file = $file; version = $version; size = (Get-Item "$dir\$file").Length; sha256 = (Get-FileHash "$dir\$file").Hash.ToLower() } |
       ConvertTo-Json | Set-Content "$dir\latest-mac.json" -Encoding ascii
   ```

不必重啟服務。`/myriagent` 是下載頁（寫版本、大小、SHA-256 與安裝方式），`/myriagent/latest.json`（Mac 是 `latest-mac.json`）是目前的版本資訊，`/myriagent/download/<檔名>` 是安裝檔本身（支援續傳；同時最多 4 個下載，超過的回 503 請對方稍後再試）。三個都是匿名的；沒有放檔、或 `latest.json` 不合格時都回 404。要撤下就刪掉 `latest.json`（只撤下 Mac 的就刪 `latest-mac.json`）。

### 從其他電腦遠端桌面到 Hub 主機（選用，只有 Windows）

電腦狀態面板裡 Hub 主機的卡片按右鍵「遠端桌面…」，就能從桌面版或瀏覽器版看與操作 Hub 主機的主控台（含鎖定畫面與系統管理員確認畫面）。Hub 服務本身以低權限帳戶執行、碰不到桌面，所以要在 Hub 主機另外裝遠端桌面服務 `MyriagentDesk` 的**伺服器模式**：

```powershell
cd C:\src\myriagent
powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Install-HubDesk.ps1             # 建置並以伺服器模式安裝（系統管理員）
C:\Services\MyriagentHub\current\MyriagentHub.exe admin desk-check                            # 不必有看的一方就能確認
powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Install-HubDesk.ps1 -Uninstall  # 移除
```

- 服務以 LocalSystem 執行，只收 Hub 服務（`NT SERVICE\MyriagentHub`，工作階段 0）連進來，在**主控台**的工作階段開幫手擷取畫面、注入輸入；有人在看時主控台上方有提示列。裝好之後一分鐘內卡片的選單出現「遠端桌面…」。
- **代價**：Hub 程式被攻破＝能操作 Hub 主機的主控台。不需要這個功能就不要裝。
- 服務不會自己更新（Hub 主機上沒有 app 送新版給它）：更新 Hub 之後要讓服務跟上，就重跑同一支腳本。
- 主控台要有人登入過（登入畫面本身也看得到）；完全沒有工作階段時選單會說明原因。

### 常用設定

設定寫在 `C:\ProgramData\MyriagentHub\config\appsettings.Production.json` 的 `Hub` 區段，改完重新啟動服務。Mac 是 `/Library/Application Support/MyriagentHub/config/appsettings.Production.json`。完整清單見 [src/MyriagentHub/README.md](../src/MyriagentHub/README.md)。

```json
{
  "Hub": {
    "ServerDomain": "hub.example.com",
    "DataDir": "C:\\ProgramData\\MyriagentHub",
    "HttpsPort": 443,
    "Acme": { "Enabled": true, "Directory": "https://acme-v02.api.letsencrypt.org/directory", "Email": "" },
    "Backup": { "DailyAt": "03:30", "MinFreeBytes": 42949672960 },
    "Media": { "MinFreeBytes": 42949672960 },
    "Session": { "IdleHours": 720, "AbsoluteDays": 180 }
  }
}
```

磁碟比較小的話，可以調低 `Backup:MinFreeBytes` 與 `Media:MinFreeBytes`（單位是位元組；預設 40 GB）。附件（blob）沒有總量的配額，唯一的把關是它所在磁碟區的可用空間下限；網頁上傳的單檔上限是 1 GB（`Media:MaxUploadBytes`）。

系統磁碟不夠大時，可以把附件放到另一個本機磁碟：`Media:StorageDir` 設成那個磁碟上的資料夾（例 `"StorageDir": "E:\\MyriagentHub"`），附件就放在它底下的 `blobs\`、收到一半的暫存檔在 `tmp\`。資料夾要先建好，並讓服務帳戶（`NT SERVICE\MyriagentHub`）能修改；已經有附件時，停止服務、把資料根的 `blobs\` 整個複製過去、再加設定並啟動。

擁有者登入之後閒置 30 天、或登入滿 180 天要重新登入（`Session:IdleHours` 預設 720、`Session:AbsoluteDays` 預設 180）；想縮短就在這裡改小。已登入的瀏覽器可以在帳號頁逐一撤銷。

## 9. 安全模型

- **單一擁有者**：伺服器只有一個擁有者帳號 `admin`，另外可以建立只能使用被分享對話的協作人帳號。工作階段在伺服器端，cookie 使用 `__Host-` 前綴與 `SameSite=Strict`；登入有限流。
- **配對要你核准**：電腦配對時以裝置金鑰（盡量放在 TPM）證明身分，核准頁顯示指紋給你比對；伺服器的身分金鑰在配對時被電腦釘選，之後被冒名會被擋下。
- **AI 帳戶的憑證不上伺服器**：Claude、Codex、Grok、Antigravity 的登入只存在各自的電腦。伺服器沒有、也不轉送任何 AI 帳戶的權杖。
- **遠端操作由電腦本機把關**：伺服器簽發的每一個遠端指令都帶有效期限與目標，電腦會重新驗證並套用自己的政策，至多執行一次，並留下本機的遠端操作紀錄。`myriagent-remote` 一律以那台電腦的一般權限執行，app 以系統管理員執行時整個不接受；判斷為高風險的指令，要那台的人在現場同意。
- **服務以低權限執行**：Windows 是虛擬帳戶、Mac 是專用的隱藏帳號，只能讀寫自己的資料夾、改不了程式本身。每次啟動都會跑唯讀的隔離自檢，確認它碰不到不該碰的位置。
- **更新只認簽章**：自動更新以系統管理員執行，和服務分開；新版要有發佈者的簽章、每個檔的雜湊都對、而且比目前的新才會裝。GitHub 帳號或 Hub 被入侵都不能讓它裝上沒有簽章的版本。
- **對話內容**：伺服器會保存同步過來的對話內容（以便網頁版與其他電腦閱讀）。上傳之前，桌面會遮蔽常見格式的權杖與金鑰。Hub 主機請比照存放原始碼與工作資料的電腦，做好防護。

## 10. 疑難排解

**安裝時說 443 被占用**：Windows 用 `Get-NetTCPConnection -LocalPort 443 -State Listen`、Mac 用 `sudo lsof -nP -iTCP:443 -sTCP:LISTEN` 找出是哪個程式（常見的是 IIS 的 Default Web Site、其他網站伺服器或代理程式），停掉或改連接埠後重試。

**憑證**：瀏覽器顯示憑證錯誤，或 `admin status` 顯示仍是自簽憑證時：

1. 從外部確認網域解析到 Hub 主機的對外 IP，而且 443 連得到（防火牆、路由器的連接埠轉送）。
2. DNS 有 CAA 記錄的話，要允許 `letsencrypt.org`。
3. 看 `diag\myriagenthub-*.log` 裡 ACME 的錯誤。修好之後執行 `admin cert-renew`。
4. 連續失敗時服務會退避，不會一直打 Let's Encrypt（以免碰到它的速率限制）。

**自動更新沒有成功**：「版本」頁的「Hub 更新」有上次的結果；詳細的過程在程式資料夾的 `logs` 裡的 `updater-*.log`。換回原本那一版之後，等下一個新版出來才會再試；想馬上重試同一版就按「立即更新」。

**`Update-MyriagentHub.ps1` 結束碼 2（已退回）**：新版沒通過健康閘門。看 `C:\Services\MyriagentHub\logs\deploy-*.log` 與事件檢視器裡的錯誤。第一次安裝失敗時，服務會留在停止狀態。

**結束碼 4（需要系統管理員處理）**：服務停不下來，或退回失敗。依訊息用 `sc query MyriagentHub` 查看狀態；服務停止之後，用 `-SwitchTo` 切到已知可用的版本。

**電腦顯示「伺服器身分換了」**：在 Hub 主機執行 `admin status`，比對畫面上的指紋。相同才在電腦上確認；不同表示連到的不是你的伺服器，不要確認。

**忘記擁有者密碼**：`admin reset-owner` 會改回預設密碼 `changeme2026`；登入後立刻改掉。

**磁碟快滿**：低於 40 GB 時不收新的附件（網頁上傳回 507），備份也會跳過。清出空間，或照第 8 節調低下限。
