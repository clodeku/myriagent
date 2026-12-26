<#
.SYNOPSIS
    Builds the package of one hub release for Windows or for the Mac: MyriagentHub and MyriagentHubUpdater in one folder with
    their own .NET, zip, manifest and signature (what the installers contain and what installed hubs download).
    ASCII only, Windows PowerShell 5.1 and PowerShell 7.

.DESCRIPTION
    -Platform osx-arm64 signs the programs on a Mac reachable with ssh (tools/mac/sign-hub.sh; Apple silicon does not run
    unsigned programs). Output in -OutDir: myriagenthub-<release>[-osx-arm64].zip, .manifest.json, .manifest.sig.
    Without -KeyFile the package is not signed (only for looking at it; nothing installs it).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutDir,
    [Parameter(Mandatory = $true)][string]$Release,
    [Parameter(Mandatory = $true)][string]$Commit,
    [ValidateSet('win-x64', 'osx-arm64')][string]$Platform = 'win-x64',
    [string]$KeyFile = '',
    [string]$Repository = '',
    [string]$MacSshHost = 'mac'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot '..\mac\Mac.Common.ps1')
if ($Release -cnotmatch '^([0-9]+\.[0-9]+\.[0-9]+)-([0-9a-f]{7})$') { throw ('unexpected release: {0}' -f $Release) }
$version = $Matches[1]; $build = $Matches[2]
if ($Commit -cnotmatch '^[0-9a-f]{40}$' -or -not $Commit.StartsWith($build)) { throw ('unexpected commit: {0}' -f $Commit) }

$repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..') -Force).FullName.TrimEnd('\')
$work = Join-Path $repo ('out\hub-{0}' -f $Platform)
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
$publish = Join-Path $work 'publish'
# The updater first: both share the .NET files, the hub also brings ASP.NET Core
foreach ($project in @('MyriagentHubUpdater', 'MyriagentHub')) {
    Write-Step ('publish {0} ({1})' -f $project, $Platform)
    $arguments = @('publish', (Join-Path $repo ('src\{0}\{0}.csproj' -f $project)), '-c', 'Release', '-r', $Platform, '--self-contained', 'true', '-o', $publish,
        ('-p:Version={0}' -f $version), ('-p:SourceRevisionId={0}' -f $Commit), ('-p:MyriagentHubBuild={0}' -f $build), '-p:DebugType=none',
        ('-p:PathMap={0}\=/_/' -f $repo), '-nodeReuse:false', '-p:UseSharedCompilation=false', '-v', 'quiet')
    if ($Repository) { $arguments += ('-p:ReleaseRepository={0}' -f $Repository) }
    Invoke-Checked 'dotnet' $arguments
}
if ($Platform -eq 'win-x64') {
    # The scripts the updater runs (docs/hub-setup.md uses the same ones when building from source)
    $setup = Join-Path $publish 'setup'
    [void][System.IO.Directory]::CreateDirectory($setup)
    foreach ($file in @('tools\hub\HubSetupCommon.ps1', 'tools\hub\Setup-MyriagentHub.ps1', 'tools\hub\Register-HubUpdater.ps1', 'tools\hub\Uninstall-MyriagentHub.ps1', 'tools\deploy\Install-MyriagentHubRelease.ps1')) {
        Copy-Item -LiteralPath (Join-Path $repo $file) -Destination $setup
    }
}
else {
    Write-Step ('sign on {0}' -f $MacSshHost)
    $remote = 'myriagent-mac-build/hub-{0:yyyyMMddHHmmss}-{1}' -f (Get-Date), $PID
    $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
    Invoke-Checked $tar @('-cf', (Join-Path $work 'to-mac.tar'), '-C', $work, 'publish', '-C', (Join-Path $repo 'tools\mac'), 'sign-hub.sh', 'signing-identity.sh')
    if ((Invoke-Remote $MacSshHost ('mkdir -p {0}' -f $remote)) -ne 0) { throw ('cannot create {0} on {1}' -f $remote, $MacSshHost) }
    Push-Location -LiteralPath $work
    try {
        Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', 'to-mac.tar', ('{0}:{1}/' -f $MacSshHost, $remote))
        if ((Invoke-Remote $MacSshHost ('cd {0} && tar -xf to-mac.tar && rm to-mac.tar && bash sign-hub.sh publish ../signing && COPYFILE_DISABLE=1 tar -cf from-mac.tar publish' -f $remote)) -ne 0) { throw 'signing on the Mac failed' }
        Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', ('{0}:{1}/from-mac.tar' -f $MacSshHost, $remote), '.')
        Remove-Item -LiteralPath $publish -Recurse -Force
        Invoke-Checked $tar @('-xf', 'from-mac.tar')
        Remove-Item -LiteralPath 'from-mac.tar', 'to-mac.tar' -Force
    }
    finally {
        Pop-Location
        [void](Invoke-Remote $MacSshHost ('rm -rf {0}' -f $remote))
    }
}

Write-Step 'package'
[void][System.IO.Directory]::CreateDirectory($OutDir)
$tool = @('run', '--project', (Join-Path $repo 'tools\release-tool'), '-c', 'Release', '--')
$platformArgs = @('--product', 'hub')
if ($Platform -ne 'win-x64') { $platformArgs += @('--platform', $Platform) }
Invoke-Checked 'dotnet' ($tool + @('check-assembly', '--publish-dir', $publish, '--release', $Release, '--commit', $Commit) + $platformArgs)
Invoke-Checked 'dotnet' ($tool + @('package', '--publish-dir', $publish, '--release', $Release, '--commit', $Commit, '--out', $OutDir) + $platformArgs)
if ($KeyFile) {
    $stem = 'myriagenthub-{0}' -f $Release
    if ($Platform -ne 'win-x64') { $stem += '-' + $Platform }
    $manifest = Join-Path $OutDir ($stem + '.manifest.json')
    Invoke-Checked 'dotnet' ($tool + @('sign', '--manifest', $manifest, '--out', (Join-Path $OutDir ($stem + '.manifest.sig')), '--key-file', $KeyFile, '--product', 'hub'))
    Invoke-Checked 'dotnet' ($tool + @('verify', '--dir', $OutDir, '--release', $Release) + $platformArgs)
}
Remove-Item -LiteralPath $work -Recurse -Force
