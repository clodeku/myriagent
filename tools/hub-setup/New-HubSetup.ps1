<#
.SYNOPSIS
    Builds the installer of the hub from a signed hub package made by tools/release/New-HubPackage.ps1:
    MyriagentHub-Windows-Setup.exe (-Platform win-x64) or MyriagentHub-Mac.dmg (-Platform osx-arm64).
    ASCII only, Windows PowerShell 5.1 and PowerShell 7.

.DESCRIPTION
    The installer contains the three files of the package. Running it asks for an administrator, unpacks them and runs
    MyriagentHubUpdater install, which checks the signature, creates the service, starts it and registers automatic updates.
    The Mac one is compiled and signed on a Mac reachable with ssh (mac/package-hub-setup.sh).
    -SnapshotDir (Mac only) also saves pictures of its window there, to look at it without a screen.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackageDir,
    [Parameter(Mandatory = $true)][string]$Release,
    [Parameter(Mandatory = $true)][string]$OutFile,
    [ValidateSet('win-x64', 'osx-arm64')][string]$Platform = 'win-x64',
    [string]$MacSshHost = 'mac',
    [string]$SnapshotDir = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot '..\mac\Mac.Common.ps1')
if ($Release -cnotmatch '^([0-9]+\.[0-9]+\.[0-9]+)-([0-9a-f]{7})$') { throw ('unexpected release: {0}' -f $Release) }
$version = $Matches[1]
$stem = 'myriagenthub-{0}' -f $Release
if ($Platform -ne 'win-x64') { $stem += '-' + $Platform }
$PackageDir = (Resolve-Path -LiteralPath $PackageDir).Path
$files = @('.zip', '.manifest.json', '.manifest.sig') | ForEach-Object { $stem + $_ }
foreach ($file in $files) {
    if (-not (Test-Path -LiteralPath (Join-Path $PackageDir $file))) { throw ('{0} is missing in {1}' -f $file, $PackageDir) }
}
$repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..') -Force).FullName.TrimEnd('\')
$OutFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)
[void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($OutFile))
$work = Join-Path $repo ('out\hub-setup-{0}' -f $Platform)
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
Write-Step ('build the {0} installer of {1}' -f $Platform, $Release)
if ($Platform -eq 'win-x64') {
    Invoke-Checked 'dotnet' @('build', (Join-Path $PSScriptRoot 'HubSetup.csproj'), '-c', 'Release', '-o', $work, ('-p:PackageDir={0}' -f $PackageDir), ('-p:PackageStem={0}' -f $stem),
        ('-p:Version={0}' -f $version), '-nodeReuse:false', '-p:UseSharedCompilation=false', '-v', 'quiet')
    [System.IO.File]::Copy((Join-Path $work 'MyriagentHubSetup.exe'), $OutFile, $true)
}
else {
    [void][System.IO.Directory]::CreateDirectory((Join-Path $work 'package'))
    foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $PackageDir $file) -Destination (Join-Path $work 'package') }
    $resources = Join-Path $repo 'src\Myriagent.Mac\Resources'
    $remote = 'myriagent-mac-build/hub-setup-{0:yyyyMMddHHmmss}-{1}' -f (Get-Date), $PID
    Invoke-Checked (Join-Path $env:SystemRoot 'System32\tar.exe') @('-cf', (Join-Path $work 'to-mac.tar'), '-C', $work, 'package', '-C', (Join-Path $PSScriptRoot 'mac'), 'package-hub-setup.sh', 'main.m',
        '-C', (Join-Path $repo 'tools\mac'), 'signing-identity.sh', '-C', $resources, 'AppIcon.icns')
    if ((Invoke-Remote $MacSshHost ('mkdir -p {0}' -f $remote)) -ne 0) { throw ('cannot create {0} on {1}' -f $remote, $MacSshHost) }
    $snapshot = ''
    if ($SnapshotDir) { $snapshot = ' --snapshot' }
    Push-Location -LiteralPath $work
    try {
        Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', 'to-mac.tar', ('{0}:{1}/' -f $MacSshHost, $remote))
        if ((Invoke-Remote $MacSshHost ('cd {0} && tar -xf to-mac.tar && rm to-mac.tar && bash package-hub-setup.sh . {1} ../signing{2}' -f $remote, $version, $snapshot)) -ne 0) { throw 'building the installer on the Mac failed' }
        Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', ('{0}:{1}/out/MyriagentHub-Mac.dmg' -f $MacSshHost, $remote), '.')
        [System.IO.File]::Copy((Join-Path $work 'MyriagentHub-Mac.dmg'), $OutFile, $true)
        if ($SnapshotDir) {
            Invoke-Checked 'scp' @('-q', '-r', '-o', 'BatchMode=yes', ('{0}:{1}/out/shots' -f $MacSshHost, $remote), '.')
            $SnapshotDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SnapshotDir)
            [void][System.IO.Directory]::CreateDirectory($SnapshotDir)
            Copy-Item -Path (Join-Path $work 'shots\*.png') -Destination $SnapshotDir -Force
        }
    }
    finally {
        Pop-Location
        [void](Invoke-Remote $MacSshHost ('rm -rf {0}' -f $remote))
    }
}
Remove-Item -LiteralPath $work -Recurse -Force
Write-Host ('{0}  {1:N1} MB  sha256 {2}' -f $OutFile, ((Get-Item -LiteralPath $OutFile).Length / 1MB), (Get-Sha256Hex $OutFile))
