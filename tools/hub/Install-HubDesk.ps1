<#
.SYNOPSIS
    Builds the MyriagentDesk service from this source tree and installs (or updates) it in hub mode, so MyriagentHub
    can show and drive this computer's console through the app's remote desktop. ASCII only, Windows PowerShell 5.1.

.DESCRIPTION
    Run as Administrator on the hub computer, from the same source tree you deploy the hub from:

        powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Install-HubDesk.ps1
        powershell -NoProfile -ExecutionPolicy Bypass -File tools\hub\Install-HubDesk.ps1 -Uninstall

    MyriagentHub runs as a low-privilege virtual account in session 0 and cannot reach any desktop. MyriagentDesk
    runs as LocalSystem and opens a helper in the console session that captures the screen and injects input; with
    hub mode (install --hub-service MyriagentHub) it also accepts the MyriagentHub service (its service SID, session 0)
    as a client. The hub card in the device panel then offers Remote desktop (within a minute).

    Steps: dotnet publish src\MyriagentDeskService into a fresh folder under this administrator's TEMP, run
    MyriagentDesk.exe install --hub-service <HubServiceName> there (copies the service files to
    %ProgramFiles%\Myriagent\DeskService, writes hub.json, starts the service), check the service is running and
    hub.json exists, delete the temporary folder.

    The service needs the .NET 10 runtime (the SDK you build the hub with includes it). It cannot update itself on
    the hub computer (no app runs there to hand it new files): run this script again after you update the hub.

    Check without a viewer: C:\Services\MyriagentHub\current\MyriagentHub.exe admin desk-check
#>
[CmdletBinding()]
param(
    [string]$HubServiceName = 'MyriagentHub',
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$deskServiceName = 'MyriagentDesk'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$project = Join-Path $repo 'src\MyriagentDeskService\MyriagentDeskService.csproj'
$exitCode = 1
$stage = $null

try {
    do {
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            Write-Host 'ERROR: run this as an administrator (elevated).'
            break
        }
        if ($HubServiceName -notmatch '^[A-Za-z][A-Za-z0-9_-]{0,63}$') {
            Write-Host ('ERROR: not a service name: {0}' -f $HubServiceName)
            break
        }
        if (-not [System.IO.File]::Exists($project)) {
            Write-Host ('ERROR: {0} not found (run the script from the source tree).' -f $project)
            break
        }
        if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
            Write-Host 'ERROR: dotnet (the .NET 10 SDK) is not on PATH.'
            break
        }

        $stage = Join-Path ([System.IO.Path]::GetTempPath()) ('hubdesk-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
        Write-Host 'Building MyriagentDesk ...'
        & dotnet publish $project -c Release -o $stage --nologo -v quiet | Out-Host
        if ($LASTEXITCODE -ne 0) {
            Write-Host ('ERROR: dotnet publish exited with {0}.' -f $LASTEXITCODE)
            break
        }

        $exe = Join-Path $stage 'MyriagentDesk.exe'
        if ($Uninstall) {
            Write-Host 'Uninstalling the MyriagentDesk service ...'
            & $exe uninstall | Out-Host
        }
        else {
            Write-Host ('Installing the MyriagentDesk service in hub mode for {0} ...' -f $HubServiceName)
            & $exe install --hub-service $HubServiceName | Out-Host
        }
        $code = $LASTEXITCODE
        if ($code -ne 0) {
            Write-Host ('ERROR: MyriagentDesk.exe exited with {0} (see %ProgramFiles%\Myriagent\DeskService\logs).' -f $code)
            break
        }

        $service = Get-Service -Name $deskServiceName -ErrorAction SilentlyContinue
        if ($Uninstall) {
            if ($null -ne $service) {
                Write-Host 'ERROR: the service is still registered.'
                break
            }
            Write-Host 'OK: the MyriagentDesk service is removed.'
        }
        else {
            $hubFile = Join-Path $env:ProgramFiles 'Myriagent\DeskService\hub.json'
            if ($null -eq $service -or $service.Status -ne 'Running') {
                Write-Host 'ERROR: the MyriagentDesk service is not running.'
                break
            }
            if (-not [System.IO.File]::Exists($hubFile)) {
                Write-Host ('ERROR: {0} was not written.' -f $hubFile)
                break
            }
            Write-Host ('OK: MyriagentDesk is running in hub mode ({0}).' -f [System.IO.File]::ReadAllText($hubFile).Trim())
            Write-Host 'MyriagentHub sees it within a minute; the hub card in the device panel then offers Remote desktop.'
        }
        $exitCode = 0
    } while ($false)
}
finally {
    if ($stage -and [System.IO.Directory]::Exists($stage)) {
        try { [System.IO.Directory]::Delete($stage, $true) } catch { Write-Host ('Note: could not delete {0}: {1}' -f $stage, $_.Exception.Message) }
    }
}

exit $exitCode
