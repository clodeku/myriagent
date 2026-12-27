<#
.SYNOPSIS
    Registers the automatic updates of an installed MyriagentHub: a scheduled task that runs MyriagentHubUpdater.exe tick,
    and the entry in Windows Settings > Apps (uninstall). Idempotent. ASCII only, Windows PowerShell 5.1.

.DESCRIPTION
    Run as Administrator (MyriagentHubUpdater.exe does it after every installation and update). The task runs as SYSTEM
    from the folder only administrators can write to; every five minutes it looks whether there is something to do and
    normally ends at once: updates are applied between 04:00 and 06:00, or when the owner asks for it on the hub's web page.
#>
[CmdletBinding()]
param(
    [string]$InstallRoot = 'C:\Services\MyriagentHub',
    [string]$DataRoot = 'C:\ProgramData\MyriagentHub',
    [string]$ServiceName = 'MyriagentHub',
    [Parameter(Mandatory = $true)][string]$Version
)

$ErrorActionPreference = 'Stop'
trap { [Console]::Out.WriteLine('ERROR ' + ($_.Exception.Message -replace '\s+', ' ')); exit 1 }
. (Join-Path $PSScriptRoot 'HubSetupCommon.ps1')
if (-not (Test-IsAdmin)) { throw 'Run as Administrator.' }
$InstallRoot = Assert-SafeRoot -Path $InstallRoot -Name 'InstallRoot'
$DataRoot = Assert-SafeRoot -Path $DataRoot -Name 'DataRoot'
if ($ServiceName -notmatch '^[A-Za-z][A-Za-z0-9_.-]{1,63}$') { throw "Invalid service name: $ServiceName" }
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$') { throw "Invalid version: $Version" }

$exe = Join-Path $InstallRoot 'current\MyriagentHubUpdater.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "$exe is missing" }
$roots = '--install-root "{0}" --data-root "{1}" --service-name {2}' -f $InstallRoot, $DataRoot, $ServiceName

$taskName = '{0} Updater' -f $ServiceName
$action = New-ScheduledTaskAction -Execute $exe -Argument ('tick ' + $roots)
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Minutes 5)
$principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 2)
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'Keeps Myriagent Hub up to date (https://github.com/clodeku/myriagent)' -Force | Out-Null
Write-Host ('scheduled task: {0}' -f $taskName)

$key = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{0}' -f $ServiceName
New-Item -Path $key -Force | Out-Null
$values = @{
    DisplayName     = 'Myriagent Hub'
    DisplayVersion  = $Version
    Publisher       = 'Clode Ku'
    DisplayIcon     = $exe
    InstallLocation = $InstallRoot
    UninstallString = '"{0}" uninstall {1}' -f $exe, $roots
    URLInfoAbout    = 'https://github.com/clodeku/myriagent'
}
foreach ($name in $values.Keys) { Set-ItemProperty -Path $key -Name $name -Value $values[$name] -Type String }
Set-ItemProperty -Path $key -Name 'NoModify' -Value 1 -Type DWord
Set-ItemProperty -Path $key -Name 'NoRepair' -Value 1 -Type DWord
Write-Host ('uninstall entry: {0}' -f $key)
exit 0
