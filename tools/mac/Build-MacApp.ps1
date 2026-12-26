<#
.SYNOPSIS
    Builds the macOS app from the development machine (Windows): publishes src/*.Mac for osx-arm64 with its own .NET,
    sends it to a Mac over ssh, builds the native shell there, assembles, signs and packs the .app and the .dmg
    (tools/mac/package.sh) and brings both back. ASCII only; Windows PowerShell 5.1 and PowerShell 7.

.DESCRIPTION
    The Mac needs Xcode (clang, codesign) and ssh access without a password prompt; nothing is installed on it. Its
    working folder is ~/<RemoteDir>: signing/ keeps the self-made signing identity and the last native build
    (never deleted), build-<n>/ is this build (deleted afterwards unless -KeepRemote).
    Output: <Out>/<Name>.dmg and <Out>/app/ (the contents of the .app, for myriagent-release package --rid osx-arm64).
    Without -Release the result is a development build: it runs, but it does not update itself.
    With -Repository (owner/name) an installed copy also updates itself from the GitHub Releases of that repository.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Build-MacApp.ps1 -Out out/mac
#>
[CmdletBinding()]
param(
    [string]$RepoDir = '',
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Name = 'Clode Myriagent',
    [string]$BundleId = 'app.myriagent',
    [string]$Version = '',
    [string]$Release = '',
    [string]$Commit = '',
    [string]$Edition = '',
    [string]$Repository = '',
    [string]$TestKeySpki = '',
    [string]$SshHost = 'mac',
    [string]$RemoteDir = 'myriagent-mac-build',
    [switch]$NoDownload,
    [switch]$KeepRemote
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot 'Mac.Common.ps1')

if ($RepoDir) { $repo = (Get-Item -LiteralPath $RepoDir -Force).FullName.TrimEnd('\') }
else { $repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..') -Force).FullName.TrimEnd('\') }
foreach ($pair in @(@($Name, '^[A-Za-z0-9 ]+$'), @($BundleId, '^[A-Za-z0-9.-]+$'), @($Version, '^([0-9]+\.[0-9]+\.[0-9]+)?$'), @($Release, '^[0-9A-Za-z.-]*$'),
        @($Commit, '^([0-9a-f]{40})?$'), @($Edition, '^[a-z]*$'), @($Repository, '^([A-Za-z0-9-]+/[A-Za-z0-9._-]+)?$'), @($RemoteDir, '^[A-Za-z0-9._-]+$'))) {
    if ($pair[0] -cnotmatch $pair[1]) { throw ('unexpected argument: {0}' -f $pair[0]) }
}

$project = @(Get-ChildItem -Path (Join-Path $repo 'src') -Directory -Filter '*.Mac')[0]
$csproj = Join-Path $project.FullName ($project.Name + '.csproj')
if ([System.IO.Path]::IsPathRooted($Out)) { $outDir = [System.IO.Path]::GetFullPath($Out) }
else { $outDir = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $Out)) }
[void][System.IO.Directory]::CreateDirectory($outDir)
$publish = Join-Path $outDir 'publish'
if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }

Write-Step ('publish {0} (osx-arm64)' -f $project.Name)
$arguments = @('publish', $csproj, '-c', 'Release', '-r', 'osx-arm64', '--self-contained', 'true', '-o', $publish, '-nodeReuse:false', '-v', 'quiet')
if ($Version) { $arguments += ('-p:Version={0}' -f $Version) }
if ($Commit) { $arguments += ('-p:SourceRevisionId={0}' -f $Commit) }
if ($Edition) { $arguments += ('-p:AppEdition={0}' -f $Edition) }
if ($Repository) { $arguments += ('-p:ReleaseRepository={0}' -f $Repository) }
if ($TestKeySpki) { $arguments += ('-p:MyriagentUpdateTestKeySpki={0}' -f $TestKeySpki) }
Invoke-Checked 'dotnet' $arguments

Write-Step ('assemble and sign on {0}' -f $SshHost)
$build = 'build-{0:yyyyMMddHHmmss}-{1}' -f (Get-Date), $PID
$remote = '{0}/{1}' -f $RemoteDir, $build
$archive = Join-Path $outDir 'to-mac.tar'
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
Invoke-Checked $tar @('-cf', $archive, '-C', $outDir, 'publish', '-C', $project.FullName, 'Native', 'Resources', '-C', (Join-Path $repo 'tools\mac'), 'package.sh', 'build-native.sh', 'signing-identity.sh')
Push-Location -LiteralPath $outDir
try {
    if ((Invoke-Remote $SshHost ('mkdir -p {0}' -f $remote)) -ne 0) { throw ('cannot create {0} on {1}' -f $remote, $SshHost) }
    Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', 'to-mac.tar', ('{0}:{1}/' -f $SshHost, $remote))
    Remove-Item -LiteralPath $archive -Force
    $releaseText = $Release
    if (-not $releaseText) { $releaseText = 'dev' }
    $versionText = $Version
    if (-not $versionText) { $versionText = '0.0.1' }
    # single quotes only: Windows PowerShell 5.1 does not escape double quotes for ssh.exe
    $code = Invoke-Remote $SshHost ("cd {0} && tar -xf to-mac.tar && rm to-mac.tar && mv Native native && mv Resources resources && bash package.sh . '{1}' {2} {3} {4} ../signing" -f $remote, $Name, $BundleId, $versionText, $releaseText)
    if ($code -ne 0) { throw ('package.sh exited with {0} on {1}' -f $code, $SshHost) }
    if (-not $NoDownload) {
        if ((Invoke-Remote $SshHost ("cd {0}/out && COPYFILE_DISABLE=1 tar -cf ../from-mac.tar '{1}.app' '{1}.dmg'" -f $remote, $Name)) -ne 0) { throw 'tar failed on the Mac' }
        Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', ('{0}:{1}/from-mac.tar' -f $SshHost, $remote), '.')
        if (Test-Path -LiteralPath (Join-Path $outDir 'app')) { Remove-Item -LiteralPath (Join-Path $outDir 'app') -Recurse -Force }
        Invoke-Checked $tar @('-xf', 'from-mac.tar', '-C', $outDir)
        Remove-Item -LiteralPath (Join-Path $outDir 'from-mac.tar') -Force
        [System.IO.Directory]::Move((Join-Path $outDir ($Name + '.app')), (Join-Path $outDir 'app'))
        Write-Host ('{0}  sha256 {1}' -f (Join-Path $outDir ($Name + '.dmg')), (Get-Sha256Hex (Join-Path $outDir ($Name + '.dmg'))))
    }
}
finally {
    Pop-Location
    if (-not $KeepRemote) { [void](Invoke-Remote $SshHost ('rm -rf {0}' -f $remote)) }
}
if ($KeepRemote) { Write-Host ('kept on {0}: ~/{1}/out/{2}.app' -f $SshHost, $remote, $Name) }
