<#
.SYNOPSIS
    Removes MyriagentHub from this computer: scheduled task, service, firewall rule, event source, the entry in Windows
    Settings > Apps and the program folder. ASCII only, Windows PowerShell 5.1.

.DESCRIPTION
    Run as Administrator. The data (accounts, conversations, backups, secrets) stays in DataRoot unless -DeleteData is
    given: installing again picks it up. -WaitForProcess: the updater that started this script runs from the folder that is
    deleted, so the script starts itself once more with -FoldersOnly, which waits for the updater to end and deletes the folders.
#>
[CmdletBinding()]
param(
    [string]$InstallRoot = 'C:\Services\MyriagentHub',
    [string]$DataRoot = 'C:\ProgramData\MyriagentHub',
    [string]$ServiceName = 'MyriagentHub',
    [switch]$DeleteData,
    [int]$WaitForProcess = 0,
    [switch]$FoldersOnly
)

$ErrorActionPreference = 'Stop'
trap { [Console]::Out.WriteLine('ERROR ' + ($_.Exception.Message -replace '\s+', ' ')); exit 1 }
. (Join-Path $PSScriptRoot 'HubSetupCommon.ps1')
if (-not (Test-IsAdmin)) { throw 'Run as Administrator.' }
$InstallRoot = Assert-SafeRoot -Path $InstallRoot -Name 'InstallRoot'
$DataRoot = Assert-SafeRoot -Path $DataRoot -Name 'DataRoot'
if ($ServiceName -notmatch '^[A-Za-z][A-Za-z0-9_.-]{1,63}$') { throw "Invalid service name: $ServiceName" }
# only folders that look like ours are ever deleted
if ((Test-Path -LiteralPath $InstallRoot) -and -not (Test-Path -LiteralPath (Join-Path $InstallRoot 'releases'))) { throw "$InstallRoot does not look like a MyriagentHub installation" }
if ($DeleteData -and (Test-Path -LiteralPath $DataRoot) -and -not (Test-Path -LiteralPath (Join-Path $DataRoot 'config'))) { throw "$DataRoot does not look like the data of a MyriagentHub" }

$targets = @($InstallRoot)
if ($DeleteData) { $targets += $DataRoot }

function Remove-HubFolders {
    foreach ($target in $targets) {
        # rmdir removes the junction "current" without following it; files of a process that is just ending are retried
        for ($i = 0; $i -lt 30 -and (Test-Path -LiteralPath $target); $i++) {
            [void](Invoke-Native -FilePath (Join-Path $env:SystemRoot 'System32\cmd.exe') -ArgumentList @('/c', 'rmdir', '/s', '/q', $target) -NoThrow)
            if (Test-Path -LiteralPath $target) { Start-Sleep -Milliseconds 500 }
        }
        if (Test-Path -LiteralPath $target) { throw "could not delete $target" }
    }
}

if ($FoldersOnly) {
    if ($WaitForProcess -gt 0) { try { Wait-Process -Id $WaitForProcess -Timeout 60 -ErrorAction Stop } catch { } }
    Remove-HubFolders
    # the updater copied this script to its own folder in Windows\Temp: remove that too
    if ($PSScriptRoot -match '\\Temp\\MyriagentHub-[0-9a-f]{32}$') { Remove-Item -LiteralPath $PSScriptRoot -Recurse -Force }
    exit 0
}

$taskName = '{0} Updater' -f $ServiceName
if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Write-Host ('removed scheduled task {0}' -f $taskName)
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($service.Status -ne 'Stopped') {
        $service.Stop()
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
    [void](Invoke-Native -FilePath (Get-ScExe) -ArgumentList @('delete', $ServiceName))
    Write-Host ('removed service {0}' -f $ServiceName)
}
Get-NetFirewallRule -Name ('{0}-HTTPS-In' -f $ServiceName) -ErrorAction SilentlyContinue | Remove-NetFirewallRule
try { if ([System.Diagnostics.EventLog]::SourceExists($ServiceName)) { [System.Diagnostics.EventLog]::DeleteEventSource($ServiceName) } } catch { Write-Warning $_.Exception.Message }
$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{0}' -f $ServiceName
if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key -Recurse -Force }

if ($WaitForProcess -gt 0) {
    $again = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}" -InstallRoot "{1}" -DataRoot "{2}" -ServiceName {3} -WaitForProcess {4} -FoldersOnly' -f $PSCommandPath, $InstallRoot, $DataRoot, $ServiceName, $WaitForProcess
    if ($DeleteData) { $again += ' -DeleteData' }
    # no working directory in the folder that is about to be deleted
    Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList $again -WorkingDirectory $env:SystemRoot -WindowStyle Hidden | Out-Null
    Write-Host 'the folders are deleted when this program ends'
}
else {
    Remove-HubFolders
    Write-Host 'removed the folders'
}
