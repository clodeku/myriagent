<#
.SYNOPSIS
    Builds everything people download from GitHub Releases - the installers of the app and of the hub, for Windows and
    for the Mac, and the signed packages installed copies update themselves from - and, with -Publish, releases them.
    ASCII only, Windows PowerShell 5.1 and PowerShell 7.

.DESCRIPTION
    Prerequisites: .NET 10 SDK, git, a Mac reachable with ssh without a password prompt (Apple silicon, Xcode), the signing
    key file whose public key is in ReleaseKeys.Production (docs/release.md) and, for -Publish, gh signed in with write
    access to -Repository. No GitHub Actions: everything is built on this computer and that Mac.

    One release is one git tag v<release> (for example v0.2.170-1a2b3c4) with these files:
      installers, always the same names so links to releases/latest/download/<name> keep working:
        Myriagent-Windows-Setup.exe, Myriagent-Mac.dmg, MyriagentHub-Windows-Setup.exe, MyriagentHub-Mac.dmg
      SHA256SUMS.txt
      update packages (zip, manifest.json, manifest.sig) of the app and of the hub, for both platforms. Installed apps and
        hubs look at releases/latest, check the signature against the key built into them and update themselves.

    The release is created as a draft, all files are uploaded and compared, and only then it becomes visible: an installed
    copy never sees half a release.

    Without -Publish nothing leaves this computer: the files are in -OutDir (default out\public).
    -Only win-app,mac-hub builds some of the four parts (win-app, mac-app, win-hub, mac-hub), to try them; -Publish needs all four.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\release\Publish-GitHubRelease.ps1 -Publish -NotesFile notes.md
#>
[CmdletBinding()]
param(
    [string]$Repository = 'clodeku/myriagent',
    [string]$KeyFile = (Join-Path $env:LOCALAPPDATA 'MyriagentRelease\desktop-release-key.dpapi'),
    [string]$OutDir = '',
    [string]$MacSshHost = 'mac',
    [string]$Only = 'win-app,mac-app,win-hub,mac-hub',
    [string]$NotesFile = '',
    [switch]$Publish,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot '..\mac\Mac.Common.ps1')
$parts = @('win-app', 'mac-app', 'win-hub', 'mac-hub')
$wanted = @($Only -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
foreach ($part in $wanted) { if ($parts -notcontains $part) { throw ('unknown part: {0}' -f $part) } }
$wanted = @($parts | Where-Object { $wanted -contains $_ })

function Get-NativeOutput([string]$File, [string[]]$Arguments) {
    $out = & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw ('{0} {1} exited with {2}' -f $File, ($Arguments -join ' '), $LASTEXITCODE) }
    return ([string]($out | Select-Object -Last 1)).Trim()
}

if ($Repository -cnotmatch '^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$') { throw ('unexpected repository: {0}' -f $Repository) }
if (-not (Test-Path -LiteralPath $KeyFile)) { throw ('signing key file not found: {0} (docs/release.md)' -f $KeyFile) }
if ($NotesFile) { $NotesFile = (Resolve-Path -LiteralPath $NotesFile).Path }
$repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..') -Force).FullName.TrimEnd('\')
$commit = Get-NativeOutput 'git' @('-C', $repo, 'rev-parse', 'HEAD')
$dirty = [bool](& git -C $repo status --porcelain)
if ($Publish) {
    # What people download has to be what the repository shows under that tag
    if ($dirty) { throw 'the checkout has uncommitted changes' }
    if ($wanted.Count -ne $parts.Count) { throw '-Publish needs all four parts' }
    Invoke-Checked 'git' @('-C', $repo, 'fetch', '--quiet', 'origin', 'main')
    if ((Get-NativeOutput 'git' @('-C', $repo, 'rev-parse', 'origin/main')) -ne $commit) { throw 'HEAD is not origin/main' }
    Invoke-Checked 'gh' @('auth', 'status', '--hostname', 'github.com')
}
elseif ($dirty) { Write-Warning 'the checkout has uncommitted changes: the files are labelled with the last commit but contain them' }

$count = [int](Get-NativeOutput 'git' @('-C', $repo, 'rev-list', '--count', 'HEAD'))
[xml]$project = [System.IO.File]::ReadAllText((Join-Path $repo 'src\Myriagent\Myriagent.csproj'))
$base = [string]($project.Project.PropertyGroup | ForEach-Object { $_.SelectSingleNode('Version') } | Where-Object { $_ } | ForEach-Object { $_.InnerText } | Select-Object -First 1)
if ($base -notmatch '^(\d+)\.(\d+)\.0$') { throw ('the csproj <Version> must be Major.Minor.0: {0}' -f $base) }
$version = '{0}.{1}.{2}' -f $Matches[1], $Matches[2], $count
$release = '{0}-{1}' -f $version, $commit.Substring(0, 7)
$tag = 'v' + $release
if (-not $OutDir) { $OutDir = Join-Path $repo 'out\public' }
$OutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
$work = Join-Path $repo 'out\public-work'
$installers = @{ 'win-app' = 'Myriagent-Windows-Setup.exe'; 'mac-app' = 'Myriagent-Mac.dmg'; 'win-hub' = 'MyriagentHub-Windows-Setup.exe'; 'mac-hub' = 'MyriagentHub-Mac.dmg' }

function Get-PackageFiles([string]$Part) {
    $stem = 'myriagent'
    if ($Part.EndsWith('hub')) { $stem = 'myriagenthub' }
    $stem = '{0}-{1}' -f $stem, $release
    if ($Part.StartsWith('mac')) { $stem += '-osx-arm64' }
    return @('.zip', '.manifest.json', '.manifest.sig') | ForEach-Object { $stem + $_ }
}

# check-assembly, package, sign and verify the app of one platform (the hub: New-HubPackage.ps1)
function New-AppPackage([string]$PublishDir, [string]$Part) {
    $tool = @('run', '--project', (Join-Path $repo 'tools\release-tool'), '-c', 'Release', '--')
    $platform = @()
    $bundled = @('--self-contained')
    if ($Part -eq 'mac-app') { $platform = @('--platform', 'osx-arm64'); $bundled = @() }
    $manifest = Join-Path $OutDir (Get-PackageFiles $Part)[1]
    Invoke-Checked 'dotnet' ($tool + @('check-assembly', '--publish-dir', $PublishDir, '--release', $release, '--commit', $commit) + $platform)
    Invoke-Checked 'dotnet' ($tool + @('package', '--publish-dir', $PublishDir, '--release', $release, '--commit', $commit, '--out', $OutDir) + $platform + $bundled)
    Invoke-Checked 'dotnet' ($tool + @('sign', '--manifest', $manifest, '--out', ($manifest -replace '\.json$', '.sig'), '--key-file', $KeyFile))
    Invoke-Checked 'dotnet' ($tool + @('verify', '--dir', $OutDir, '--release', $release) + $platform)
}

if (-not $SkipBuild) {
    foreach ($dir in @($OutDir, $work)) { if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force } }
    [void][System.IO.Directory]::CreateDirectory($OutDir)
    foreach ($part in $wanted) {
        Write-Step ('{0} {1}' -f $part, $release)
        $installer = Join-Path $OutDir $installers[$part]
        switch ($part) {
            'win-app' {
                $publishDir = Join-Path $work 'app'
                & (Join-Path $repo 'tools\setup\New-Setup.ps1') -Edition full -Repository $Repository -OutDir (Join-Path $work 'setup') -PublishDir $publishDir -OutName $installers[$part]
                if ($LASTEXITCODE -ne 0) { throw 'New-Setup.ps1 failed' }
                Copy-Item -LiteralPath (Join-Path $work ('setup\' + $installers[$part])) -Destination $installer
                New-AppPackage $publishDir $part
            }
            'mac-app' {
                $macOut = Join-Path $work 'mac'
                & (Join-Path $repo 'tools\mac\Build-MacApp.ps1') -RepoDir $repo -Out $macOut -Version $version -Release $release -Commit $commit -Repository $Repository -SshHost $MacSshHost
                Copy-Item -LiteralPath @(Get-ChildItem -LiteralPath $macOut -Filter '*.dmg')[0].FullName -Destination $installer
                New-AppPackage (Join-Path $macOut 'app') $part
            }
            default {
                $platform = 'win-x64'
                if ($part -eq 'mac-hub') { $platform = 'osx-arm64' }
                & (Join-Path $PSScriptRoot 'New-HubPackage.ps1') -OutDir $OutDir -Release $release -Commit $commit -Platform $platform -KeyFile $KeyFile -Repository $Repository -MacSshHost $MacSshHost
                & (Join-Path $repo 'tools\hub-setup\New-HubSetup.ps1') -PackageDir $OutDir -Release $release -OutFile $installer -Platform $platform -MacSshHost $MacSshHost
            }
        }
    }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

Write-Step 'files'
$names = @()
foreach ($part in $wanted) { $names += $installers[$part] }
foreach ($part in $wanted) { $names += Get-PackageFiles $part }
foreach ($name in $names) { if (-not (Test-Path -LiteralPath (Join-Path $OutDir $name))) { throw ('{0} is missing in {1}' -f $name, $OutDir) } }
$sums = @($names | ForEach-Object { '{0}  {1}' -f (Get-Sha256Hex (Join-Path $OutDir $_)), $_ })
$sumsFile = Join-Path $OutDir 'SHA256SUMS.txt'
[System.IO.File]::WriteAllText($sumsFile, (($sums -join "`n") + "`n"), (New-Object System.Text.UTF8Encoding($false)))
foreach ($name in $names) { Write-Host ('{0,9:N1} MB  {1}' -f ((Get-Item -LiteralPath (Join-Path $OutDir $name)).Length / 1MB), $name) }
if (-not $Publish) {
    Write-Host ('{0} is in {1}; nothing was published (-Publish)' -f $release, $OutDir)
    exit 0
}

Write-Step ('publish {0} to {1}' -f $tag, $Repository)
$create = @('release', 'create', $tag, '--repo', $Repository, '--target', $commit, '--title', ('Clode Myriagent {0}' -f $version), '--draft')
if ($NotesFile) { $create += @('--notes-file', $NotesFile) } else { $create += '--generate-notes' }
Invoke-Checked 'gh' $create
$upload = @('release', 'upload', $tag, '--repo', $Repository, '--clobber', $sumsFile) + @($names | ForEach-Object { Join-Path $OutDir $_ })
Invoke-Checked 'gh' $upload
# GitHub reports the size and digest of what it stored
$assets = (& gh release view $tag --repo $Repository --json assets | Out-String | ConvertFrom-Json).assets
foreach ($line in $sums) {
    $sha, $name = $line -split '  ', 2
    $asset = @($assets | Where-Object { $_.name -eq $name })
    if ($asset.Count -ne 1 -or $asset[0].size -ne (Get-Item -LiteralPath (Join-Path $OutDir $name)).Length) { throw ('{0} was not uploaded completely; the draft {1} stays hidden' -f $name, $tag) }
    if ($asset[0].digest -and $asset[0].digest -ne ('sha256:' + $sha)) { throw ('{0} differs after the upload; the draft {1} stays hidden' -f $name, $tag) }
}
Invoke-Checked 'gh' @('release', 'edit', $tag, '--repo', $Repository, '--draft=false', '--latest')
Write-Host ('released: https://github.com/{0}/releases/tag/{1}' -f $Repository, $tag)
exit 0
