# tools/hub-setup：Hub 的安裝檔

把簽章過的 Hub 發佈套件（`tools/release/New-HubPackage.ps1` 做的 `.zip`、`.manifest.json`、`.manifest.sig`）包成一個安裝檔：

| 平台 | 產出 | 外殼 |
|---|---|---|
| Windows | `MyriagentHub-Windows-Setup.exe` | `Program.cs`（.NET Framework 4.8 的 WinForms，執行時要求系統管理員） |
| Mac | `MyriagentHub-Mac.dmg` | `mac/`（Objective-C 的小程式，在 Mac 上編譯與簽章；安裝時要求管理者密碼） |

外殼只做三件事：問網域與電子郵件、把套件解到只有系統管理員寫得到的暫存資料夾、執行裡面的 `MyriagentHubUpdater install`。
驗簽章、建立服務、啟動、等它正常、登記自動更新都在 `src/MyriagentHubUpdater`，之後的自動更新也是它。

平常不必自己執行：`tools/release/Publish-GitHubRelease.ps1` 會一次做好四個安裝檔（[docs/release.md](../../docs/release.md)）。單獨做一個（版本的格式是 `0.2.170-1a2b3c4`）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/release/New-HubPackage.ps1 -OutDir out\hub -Platform win-x64 -Release <版本> -Commit <40 碼> -KeyFile <簽章金鑰檔>
powershell -NoProfile -ExecutionPolicy Bypass -File tools/hub-setup/New-HubSetup.ps1 -PackageDir out\hub -Release <版本> -OutFile out\MyriagentHub-Windows-Setup.exe
```

## 沒有畫面的安裝

- Windows：`MyriagentHub-Windows-Setup.exe /quiet /domain:<網域> [/email:<信箱>]`
- Mac：`sudo ".../MyriagentHubSetup" --quiet --domain <網域> [--email <信箱>]`

已經裝過的不必帶網域（沿用原本的設定，等於更新）。結果寫在標準輸出，成功是 0。

## 測試

- `dotnet test tests/MyriagentHubUpdater.Tests`：安裝、更新、退回、簽章與雜湊的檢查、結束碼，用假的平台與假的更新來源，不需要系統管理員、不碰真的服務。
- 真的平台：`MyriagentHubUpdater` 收 `--install-root`、`--data-root`、`--service-name`、`--feed-origin`，可以用另一個名稱與暫存資料夾裝一份測試用的，不影響正式的那一份；測完以同樣的參數 `uninstall --delete-data`。
  Mac 上裝過、由 launchd 觸發更新過、壞的新版退回過。**Windows 上建立服務、防火牆規則與系統權限的排程還沒有在真的電腦上跑過。**
- `New-HubSetup.ps1 -Platform osx-arm64 -SnapshotDir <資料夾>` 另存 Mac 安裝視窗各個畫面的圖。
