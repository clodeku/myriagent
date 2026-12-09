<#
實機資料副本（2026-12-05）：把這台 app 的對話紀錄、帳戶、用量與設定（版面、主題；語音通知關掉）複製到工作資料夾，
以探針模式（不找 CLI、不送訊息）啟動一份 app，WebView2 開遠端偵錯埠，給 realcopy-idle.mjs、realcopy-anims.mjs 量實機版面的耗用。
合成的探針（perf-probe 的 many）量不到的東西——真的對話內容、使用者的窗格與分頁、電腦狀態面板的真實資料——在這裡都有。

用法（PowerShell 7）：
  pwsh -File tools/ui-probe/realcopy.ps1 -Setup                          # 複製資料（已經有就覆蓋）；沒給 -App 時另把受管安裝目前那一版複製到 <工作資料夾>\app
  pwsh -File tools/ui-probe/realcopy.ps1 [-App <app 資料夾>] [-Port 9555]  # 啟動並等它結束；-App 可以是建置輸出（src\Myriagent\bin\Release\net10.0-windows\win-x64）
同一個資料夾同時只能開一份（單一實例）；換版前後比較：結束（以 <工作資料夾>\copy.pid 的 PID 結束整棵樹）、換 -App 再啟動，等 100 秒左右穩定再量。

安全（一定要守）：
- 只讀真的資料根目錄、只寫工作資料夾；不複製附件（對話裡的圖片會破圖）、不複製 device.json（副本不會配對、不會連伺服器）。
- app 的 git 狀態讀取器會照自動拉取的規則動 repo（Git/GitAutoPullRules.cs），副本開的是使用者真的工作資料夾：
  PATH 最前面放一個一定失敗的假 git（System32 的 where.exe 的複本，帶參數執行就失敗），讀取器先找 PATH、找到它就不會改用 Program Files 的 git。
  拿掉這一步之前想清楚：GIT_DIR 擋不住（讀取器會剝掉它）。
- CLAUDE_CONFIG_DIR、CODEX_HOME、GROK_HOME 指到空的資料夾，剝掉這個 session 的 CLAUDE*／MYRIAGENT_* 等變數。
#>
param(
    [switch]$Setup,
    [string]$App,
    [int]$Port = 9555,
    [string]$Work = (Join-Path $env:TEMP 'myriagent-realcopy')
)
$ErrorActionPreference = 'Stop'
$src = Join-Path $env:LOCALAPPDATA 'Myriagent'
$data = Join-Path $Work 'data'

if ($Setup) {
    New-Item -ItemType Directory -Force $Work, $data | Out-Null
    if (-not $App) {
        $cur = (Get-Item (Join-Path $env:LOCALAPPDATA 'Programs\Myriagent\current')).Target
        if ($cur -is [array]) { $cur = $cur[0] }
        if (-not $cur) { $cur = Join-Path $env:LOCALAPPDATA 'Programs\Myriagent\current' }
        robocopy $cur (Join-Path $Work 'app') /E /NFL /NDL /NJH /NJS /NP | Out-Null
    }
    foreach ($f in 'accounts.json', 'usage-tokens.json') {
        $p = Join-Path $src $f
        if (Test-Path $p) { Copy-Item $p $data -Force }
    }
    foreach ($d in 'usage', 'usage-segments') {
        $p = Join-Path $src $d
        if (Test-Path $p) { robocopy $p (Join-Path $data $d) /E /NFL /NDL /NJH /NJS /NP | Out-Null }
    }
    # 設定：關掉語音通知，其餘照舊（版面、視窗位置、主題）
    $s = Get-Content (Join-Path $src 'settings.json') -Raw | ConvertFrom-Json
    foreach ($k in 'VoiceNotifications', 'voiceNotifications') { if ($s.PSObject.Properties[$k]) { $s.$k = $false } }
    $s | ConvertTo-Json -Depth 64 | Set-Content (Join-Path $data 'settings.json') -Encoding UTF8
    $conv = Join-Path $data 'conversations'
    New-Item -ItemType Directory -Force $conv | Out-Null
    $n = 0; $bytes = 0
    foreach ($dir in Get-ChildItem (Join-Path $src 'conversations') -Directory) {
        $dst = Join-Path $conv $dir.Name
        New-Item -ItemType Directory -Force $dst | Out-Null
        foreach ($f in 'meta.json', 'items.json', 'items.json.tail') {
            $p = Join-Path $dir.FullName $f
            if (Test-Path $p) { Copy-Item $p $dst -Force; $bytes += (Get-Item $p).Length }
        }
        $n++
    }
    $fake = Join-Path $Work 'fakegit'
    New-Item -ItemType Directory -Force $fake | Out-Null
    Copy-Item (Join-Path $env:SystemRoot 'System32\where.exe') (Join-Path $fake 'git.exe') -Force
    'conversations {0}, {1:N0} MB' -f $n, ($bytes / 1MB)
    return
}

if (-not $App) { $App = Join-Path $Work 'app' }
$exe = Join-Path $App 'Myriagent.exe'
if (-not (Test-Path $exe)) { throw "找不到 $exe（先跑 -Setup，或以 -App 指定建置輸出）" }
if (-not (Test-Path (Join-Path $data 'settings.json'))) { throw "還沒有副本的資料（先跑 -Setup）" }
$fake = Join-Path $Work 'fakegit'
if (-not (Test-Path (Join-Path $fake 'git.exe'))) { throw "沒有假的 git（先跑 -Setup）：不能讓副本找到真的 git" }

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.ArgumentList.Add('--data')
$psi.ArgumentList.Add($data)
$psi.UseShellExecute = $false
$psi.WorkingDirectory = $App
$envs = $psi.Environment
foreach ($k in @($envs.Keys)) {
    if ($k -like 'CLAUDE*' -or $k -like 'MYRIAGENT_*' -or $k -like 'ANTIGRAVITY_*' -or $k -like 'CODEX*' -or $k -like 'GROK*' -or $k -like 'MSYS*') { $envs.Remove($k) | Out-Null }
}
$empty = Join-Path $Work 'empty-home'
New-Item -ItemType Directory -Force $empty | Out-Null
$envs['CLAUDE_CONFIG_DIR'] = $empty
$envs['CODEX_HOME'] = $empty
$envs['GROK_HOME'] = $empty
$envs['WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS'] = "--remote-debugging-port=$Port"
$envs['MYRIAGENT_AGENT_PROBE'] = Join-Path $Work 'probe-out'
$envs['MYRIAGENT_AGENT_PROBE_NO_CLI'] = '1'
$envs['MYRIAGENT_AGENT_PROBE_SEND'] = '0'
$envs['MYRIAGENT_AGENT_PROBE_KEEP'] = '1'
# PATH 拿掉 Git 與 MSYS 的資料夾，最前面放一定失敗的假 git（說明見檔頭）
$path = ($envs['PATH'] -split ';' | Where-Object { $_ -and $_ -notmatch '\\Git\\' -and $_ -notmatch '/usr/bin' -and $_ -notmatch 'mingw' }) -join ';'
$envs['PATH'] = $fake + ';' + $path
$envs['GIT_DIR'] = Join-Path $Work 'no-such-git-dir'
$p = [System.Diagnostics.Process]::Start($psi)
"pid $($p.Id)"
Set-Content (Join-Path $Work 'copy.pid') $p.Id
$p.WaitForExit()
"exit $($p.ExitCode)"
