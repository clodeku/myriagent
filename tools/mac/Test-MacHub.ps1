<#
.SYNOPSIS
    Runs tests/MyriagentHub.Tests on a Mac from the development machine (Windows): the hub is one source for Windows and
    macOS, and these tests cover SQLite, TLS, files, processes and the whole server on the other platform.
    ASCII only; Windows PowerShell 5.1 and 7.

.DESCRIPTION
    Publishes tools/mac/hub-tests with its own .NET (nothing is installed on the Mac), sends it over ssh together with the
    source files the tests read, and runs it in five processes at the same time as the user logged in at the console.
    Tests of Windows-only behaviour skip themselves (TestSupport/PlatformFacts.cs). The folder on the Mac is deleted
    afterwards. A failed group is run once more: a few tests depend on time and fail only on a busy computer.
    Exit code 0 = all passed.

    -Acme additionally runs tools/acme-e2e there (Let's Encrypt TLS-ALPN-01 against a local test CA; downloads a pinned
    release and verifies its SHA-256).

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-MacHub.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-MacHub.ps1 -Filter Security.MacHubTests
#>
[CmdletBinding()]
param(
    [string]$SshHost = 'mac',
    [string]$Filter = '',
    [switch]$Acme
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot 'Mac.Common.ps1')
if ($Filter -cnotmatch '^[A-Za-z0-9_.|]*$') { throw ('unexpected argument: {0}' -f $Filter) }

$repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..') -Force).FullName.TrimEnd('\')
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$work = Join-Path ([System.IO.Path]::GetTempPath()) ('myriagent-tools\mac-hub-tests-{0}' -f $PID)
$remote = '/private/tmp/myriagent-mac-hub-tests-{0}' -f $PID
$common = @('-c', 'Release', '-r', 'osx-arm64', '--self-contained', 'true', '-nodeReuse:false', '-v', 'quiet')
$exitCode = 1
try {
    Write-Step 'publish'
    Invoke-Checked 'dotnet' (@('publish', (Join-Path $PSScriptRoot 'hub-tests\HubTests.csproj'), '-o', (Join-Path $work 'run')) + $common)
    # the tests start the hub as a program of its own next to them, with the web pages
    Invoke-Checked 'dotnet' (@('publish', (Join-Path $repo 'src\MyriagentHub\MyriagentHub.csproj'), '-o', (Join-Path $work 'run')) + $common)
    if ($Acme) { Invoke-Checked 'dotnet' (@('publish', (Join-Path $repo 'tools\acme-e2e\AcmeE2e.csproj'), '-o', (Join-Path $work 'acme')) + $common) }

    Write-Step ('send to {0}' -f $SshHost)
    $list = Join-Path $work 'sources.txt'
    $sources = & git -C $repo -c core.quotepath=off ls-files -co --exclude-standard -- '*.slnx' docs src tests tools .github '*.props' '*.targets' '*.md'
    if ($LASTEXITCODE -ne 0) { throw 'git ls-files failed' }
    [System.IO.File]::WriteAllLines($list, [string[]]@($sources | Where-Object { Test-Path -LiteralPath (Join-Path $repo $_) }), (New-Object System.Text.UTF8Encoding($false)))
    Invoke-Checked $tar @('-czf', (Join-Path $work 'sources.tgz'), '-C', $repo, '-T', $list)
    $parts = @('run')
    if ($Acme) { $parts += 'acme' }
    Invoke-Checked $tar (@('-czf', (Join-Path $work 'programs.tgz'), '-C', $work) + $parts + @('-C', $PSScriptRoot, 'run-hub-tests.sh'))
    if ((Invoke-Remote $SshHost ('mkdir -p {0}/repo' -f $remote)) -ne 0) { throw ('cannot create {0} on {1}' -f $remote, $SshHost) }
    Push-Location -LiteralPath $work
    try { Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', 'sources.tgz', 'programs.tgz', ('{0}:{1}/' -f $SshHost, $remote)) }
    finally { Pop-Location }

    Write-Step 'run'
    # single quotes only: Windows PowerShell 5.1 does not escape double quotes for ssh.exe
    $exitCode = Invoke-Remote $SshHost ("cd {0} && tar -xzf sources.tgz -C repo && tar -xzf programs.tgz -C repo && rm *.tgz && bash repo/run-hub-tests.sh {0} '{1}'" -f $remote, $Filter)
}
finally {
    [void](Invoke-Remote $SshHost ('rm -rf {0}' -f $remote))
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
exit $exitCode
