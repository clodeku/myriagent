<#
.SYNOPSIS
    Runs tests/*.Mac.Tests on a Mac from the development machine (Windows): publishes the test program with its own .NET,
    sends it over ssh and runs it as the user logged in at the Mac's console. ASCII only; Windows PowerShell 5.1 and 7.

.DESCRIPTION
    These are the tests that need a real macOS (processes, app bundle swap, file guard, launchd...). HOME points to a
    folder below the temporary one, so the user's own data is never touched; the folder is deleted afterwards.
    Nothing needs to be installed on the Mac. Exit code 0 = all passed.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-Mac.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File tools/mac/Test-Mac.ps1 -Filter *SingleInstance*
#>
[CmdletBinding()]
param(
    [string]$SshHost = 'mac',
    [string]$Filter = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
. (Join-Path $PSScriptRoot 'Mac.Common.ps1')
if ($Filter -cnotmatch '^[A-Za-z0-9_.*]*$') { throw ('unexpected argument: {0}' -f $Filter) }

$repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\..') -Force).FullName.TrimEnd('\')
$project = @(Get-ChildItem -Path (Join-Path $repo 'tests') -Directory -Filter '*.Mac.Tests')[0]
$app = @(Get-ChildItem -Path (Join-Path $repo 'src') -Directory -Filter '*.Mac')[0]
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$work = Join-Path ([System.IO.Path]::GetTempPath()) ('myriagent-tools\mac-tests-{0}' -f $PID)
$remote = '/private/tmp/myriagent-mac-tests-{0}' -f $PID
$exitCode = 1
try {
    Write-Step ('publish {0}' -f $project.Name)
    Invoke-Checked 'dotnet' @('publish', (Join-Path $project.FullName ($project.Name + '.csproj')), '-c', 'Release', '-r', 'osx-arm64', '--self-contained', 'true', '-o', (Join-Path $work 'tests'), '-nodeReuse:false', '-v', 'quiet')

    Write-Step ('run on {0}' -f $SshHost)
    Invoke-Checked (Join-Path $env:SystemRoot 'System32\tar.exe') @('-cf', (Join-Path $work 'tests.tar'), '-C', $work, 'tests', '-C', (Join-Path $repo 'tools\mac'), 'run-tests.sh', 'build-native.sh', '-C', $app.FullName, 'Native')
    if ((Invoke-Remote $SshHost ('mkdir -p {0}' -f $remote)) -ne 0) { throw ('cannot create {0} on {1}' -f $remote, $SshHost) }
    Push-Location -LiteralPath $work
    try { Invoke-Checked 'scp' @('-q', '-o', 'BatchMode=yes', 'tests.tar', ('{0}:{1}/' -f $SshHost, $remote)) }
    finally { Pop-Location }
    # single quotes only: Windows PowerShell 5.1 does not escape double quotes for ssh.exe
    $exitCode = Invoke-Remote $SshHost ("cd {0} && tar -xf tests.tar && rm tests.tar && bash run-tests.sh {0} {1} '{2}'" -f $remote, $project.Name, $Filter)
}
finally {
    [void](Invoke-Remote $SshHost ('rm -rf {0}' -f $remote))
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
exit $exitCode
