# 發佈新版與自動更新

有兩種發佈方式，共用同一套套件格式、簽章與換版流程：

| | 公開發佈（GitHub Releases） | 從自己的 Hub 發佈 |
|---|---|---|
| 給誰 | 下載安裝檔的所有人 | 配對到你的 Hub 的電腦 |
| 內容 | 桌面 app 與 Hub，各有 Windows 與 Mac 的安裝檔與更新套件 | 只有桌面 app（Hub 另外更新，[hub-setup.md](hub-setup.md)） |
| 腳本 | `tools/release/Publish-GitHubRelease.ps1` | `tools/release/New-DesktopRelease.ps1` |
| 誰會自動更新 | 用這些安裝檔裝的（安裝檔裡寫了要看哪個專案） | 配對的、受管理安裝的電腦 |

用安裝檔裝的桌面 app 又配對了 Hub 時，兩邊都會看、取比較新的那一版。自己從原始碼建的不會看 GitHub，不會被換成別人發佈的版本。

**這個專案的公開發佈由維護者做**，一般使用者不需要看這份文件。你有自己的 fork、想發佈自己改過的版本，照下面設定自己的金鑰。

## 運作方式

```
建置的電腦                         Hub 主機                          每台電腦
New-DesktopRelease.ps1  ──三個檔──▶  admin-inbox\app-release\  ──通知──▶  下載 zip（只給配對過的電腦）
  打包＋以你的金鑰簽章              驗簽章、逐檔雜湊、版本            驗簽章與逐檔雜湊
                                    收進 app-releases\                沒在使用時讓對話停在安全點
                                                                      換版、健康檢查、失敗自動退回
```

- 一版有三個檔：`myriagent-<版本>.zip`、`.manifest.json`（每個檔的大小與 SHA-256）、`.manifest.sig`（manifest 的 ECDSA P-256 簽章）。有 Mac 的話，同一個版本另有三個 Mac 的檔（`myriagent-<版本>-osx-arm64.…`），見下方「Mac 版」。
- 桌面與 Hub **只信任編譯進程式的公鑰**（`src/Myriagent.Protocol/Update/ReleaseKeys.cs` 的 `ReleaseKeys.Production`），沒有任何設定或指令可以另外加入信任的金鑰。即使 Hub 主機被入侵，也不能推送沒有你簽章的版本。
- 這個 repo 的 `ReleaseKeys.Production` 是這個專案公開發佈用的公鑰，私鑰只在維護者的電腦。你的 fork 要換成自己的金鑰，否則你簽的版本 Hub 與桌面都不收。
- 版本號是 `src/Myriagent/Myriagent.csproj` 的「主.次」加上 git 的提交數（例如 `0.2.825`），所以每個新提交的版本都比較大。版本的全名另外帶提交的前 7 碼，例如 `0.2.100-1a2b3c4`。

## 一次性設定：建立你的簽章金鑰

1. 在**以後要用來發佈的那台電腦**，以平常的 Windows 帳號（不要用系統管理員）建立金鑰：

   ```powershell
   dotnet run --project tools/release-tool -c Release -- keygen --dpapi-file "$env:LOCALAPPDATA\MyriagentRelease\desktop-release-key.dpapi"
   ```

   私鑰以 DPAPI 加密寫進這個檔，只有這台電腦的這個 Windows 帳號解得開；畫面上不會印出私鑰。最後一行是公開的公鑰，例如：

   ```
   new ReleaseKey("0123456789abcdef", "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE...")
   ```

2. 把 `src/Myriagent.Protocol/Update/ReleaseKeys.cs` 的 `Production` 換成這一行（留著原本那一把，表示你的電腦也接受這個專案發佈的版本），提交到你自己的 repo（fork）：

   ```csharp
   public static IReadOnlyList<ReleaseKey> Production { get; } =
   [
       new ReleaseKey("0123456789abcdef", "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE..."),
   ];
   ```

3. 要從自己的 Hub 發佈的話，以這個提交更新 Hub（[hub-setup.md](hub-setup.md) 第 4、7 節），Hub 才認得你的金鑰。
4. 每台電腦**手動安裝一次**含有這把公鑰的版本（[install.md](install.md) 第 4 節，或照下一節建出 zip 之後，在那台解壓並執行「安裝到這台電腦」），並且配對到 Hub。之後的版本就會自動更新。

## 公開發佈：四個安裝檔與 GitHub Releases

在有金鑰檔的那台 Windows 電腦，確認要發佈的提交已經建置、測試都通過，而且推上了 `main`，然後執行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\Publish-GitHubRelease.ps1                      # 只建置，輸出在 out\public，不發佈
powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\Publish-GitHubRelease.ps1 -Publish -NotesFile notes.md
```

- 需要：.NET 10 SDK、git、`gh`（登入過、對這個 repo 有寫入權限），以及一台 `ssh mac` 連得到的 Mac（Apple 晶片、裝了 Xcode；別的名稱用 `-MacSshHost`）。fork 加 `-Repository <擁有者>/<專案>`：它會寫進安裝檔，裝好的 app 與 Hub 就看那個專案的發佈。
- 不使用 GitHub Actions：全部在這台電腦與那台 Mac 上建，金鑰不離開這台電腦。
- 一次發佈是一個標籤 `v<版本>`（例如 `v0.2.170-1a2b3c4`），裡面有：
  - 四個安裝檔，檔名固定，所以 `releases/latest/download/<檔名>` 的連結一直有效：`Myriagent-Windows-Setup.exe`、`Myriagent-Mac.dmg`、`MyriagentHub-Windows-Setup.exe`、`MyriagentHub-Mac.dmg`；
  - `SHA256SUMS.txt`；
  - 四組更新套件（`.zip`、`.manifest.json`、`.manifest.sig`）：桌面 `myriagent-…`、Hub `myriagenthub-…`，Mac 的結尾是 `-osx-arm64`。
- 腳本先建成草稿，檔案全部傳完、大小與雜湊都對過才公開：裝好的程式不會看到只傳到一半的版本。
- 裝好的程式只看**最新的正式發佈**（`releases/latest`）：草稿與「預先發佈（pre-release）」不會被裝上。
- 發現剛發佈的版本有問題：把那個發佈改成草稿或刪掉，還沒更新的就不會再裝它；已經裝上的不會降版，要修正請再發佈一個新的提交。

桌面 app 每 6 小時左右檢查一次、沒人在用時換版；Hub 在凌晨換版（[hub-setup.md](hub-setup.md) 第 3 節）。

## 從自己的 Hub 發佈桌面 app

確認要發佈的提交已經建置、測試都通過（`dotnet test Myriagent.slnx -c Release`），然後在有金鑰檔的那台電腦執行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\New-DesktopRelease.ps1
```

腳本依序計算版本號、發佈桌面 app、確認沒有內嵌測試金鑰、打包、以你的金鑰簽章，再以 `ReleaseKeys.Production` 驗證一次。三個檔放在 `out\desktop-release\`。

**送進 Hub：**

- 建置的電腦就是 Hub 主機時，以系統管理員加上 `-Submit`，一次完成：

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\New-DesktopRelease.ps1 -Submit
  ```

- 不是同一台時，把 `out\desktop-release\` 複製到 Hub 主機，以系統管理員執行腳本最後印出的那一行：

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\Publish-DesktopRelease.ps1 -ArtifactDir <資料夾> -Release <版本> -ZipSha256 <…> -ManifestSha256 <…> -SigSha256 <…>
  ```

`Publish-DesktopRelease.ps1` 把三個檔放進 `C:\ProgramData\MyriagentHub\admin-inbox\app-release\`，然後等服務的回執。結束碼 0 表示收下了（`ingested`；同一版重送是 `already_ingested`）。收不下時，原因代碼寫在畫面上，詳細原因寫在 Hub 的服務記錄。常見的原因有：簽章不是內建的金鑰、版本沒有比已收的新、檔案雜湊不符。

### Mac 版

Windows 與 Mac 用**同一個版本號、同一把金鑰**，一次發佈兩個套件：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\New-DesktopRelease.ps1 -Mac             # 建兩個平台
powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\New-DesktopRelease.ps1 -Mac -Submit     # 建好並送進這台的 Hub
```

- 要有一台 `ssh mac` 連得到、不必輸入密碼的 Mac（別的主機名稱用 `-MacSshHost`）：Apple 晶片、裝了 Xcode，不必裝 .NET。app 的簽章與打包在那台做，發佈金鑰留在 Windows 這台。
- 兩個平台都建成功才開始送：先送 Windows 的，再把 Mac 的附在同一個版本上。先送 Mac 的會被拒絕（`release_missing`）。手動送時，第二次執行 `Publish-DesktopRelease.ps1` 加 `-Platform osx-arm64`（腳本最後會印出完整的指令）。
- 只發 Windows 的那一版，Mac 會停在前一個有 Mac 套件的版本。
- 新的 Mac 第一次安裝用 `out\mac` 裡的 `.dmg`（[install.md](install.md) 第 9 節）；配對之後就會自動更新。
- Mac 換版時把「應用程式」裡的 app 整個換成新的一份，前一版留著；新版沒通過健康檢查或一直閃退，就換回前一版。

## 之後會發生什麼事

- Hub 收下之後，通知所有在線的電腦。離線的電腦下次連線時才看到。
- 每台電腦在背景下載、驗證，等你沒在使用時才換版：桌面沒人操作，也沒有從手機或網頁在用。執行中的對話會停在安全點（工具跑完，或正在等你回應）；背景工作還在跑時，會等它們結束。
- 新版第一次啟動要通過健康檢查才算數；失敗或之後連續閃退，會自動退回前一版。
- 換版後，停下的對話、排隊中的訊息、輸入框的草稿與彈出視窗都會恢復。
- 「設定 → 版本與更新」可以看狀態，也可以按「現在更新」或「取消這次」。不想自動更新的電腦，可以在這裡關掉「自動更新 Clode Myriagent」。

## 版本頁與撤回

在 Hub 的網頁打開 `https://<你的網域>/#releases`，可以看到：

- 收進來的各版本與目前提供給電腦的版本；
- 每台電腦的 app 版本與更新狀態；
- 下載 zip（新電腦第一次安裝時用）；
- 撤回一版。

也可以在 Hub 主機執行：

```powershell
C:\Services\MyriagentHub\current\MyriagentHub.exe admin app-releases
C:\Services\MyriagentHub\current\MyriagentHub.exe admin app-devices
C:\Services\MyriagentHub\current\MyriagentHub.exe admin app-release-withdraw 0.2.100-1a2b3c4
```

撤回目前提供的版本時，電腦會改成下載前一個可用的版本。撤回不能復原，要修正請發佈一個更新的版本。

## 更換金鑰

桌面只信任自己內建的公鑰，所以換金鑰要分兩步：

1. 建立新金鑰，把新公鑰**加進** `ReleaseKeys.Production`（保留舊的），以**舊金鑰**簽章發佈一版（過渡版）。公開發佈的 Hub 也一樣要先更新到過渡版。
2. 用 `admin app-devices` 確認每台電腦都更新到過渡版之後，往後的版本改用新金鑰簽章（`New-DesktopRelease.ps1 -KeyFile <新金鑰檔>`）。之後可以從清單移除舊公鑰。

**金鑰檔遺失或外洩**：遺失時不能再用它簽章；外洩時任何人都可能簽出你的電腦會接受的版本，請立刻處理：

1. 建立新金鑰，並以**只含新公鑰**的 `ReleaseKeys.Production` 更新 Hub（Hub 就不再收舊金鑰簽的版本）。
2. 每台電腦手動重新安裝含新公鑰的版本。

金鑰檔沒辦法複製到別台電腦使用（DPAPI 綁定這台電腦與這個帳號）。這是刻意的設計：只有這台電腦能發佈。
