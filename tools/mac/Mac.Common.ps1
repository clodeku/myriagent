<#
.SYNOPSIS
    Small helpers of tools/mac/*.ps1 (dot-sourced). ASCII only; Windows PowerShell 5.1 and PowerShell 7.

.DESCRIPTION
    Native commands are called without 2>&1: with ErrorActionPreference Stop, Windows PowerShell 5.1 turns the first
    stderr line of a redirected native command into a terminating error. Remote command lines never contain double
    quotes: 5.1 does not escape embedded quotes when it passes an argument to ssh.exe.
#>

function Write-Step([string]$Text) {
    Write-Host ''
    Write-Host ('==> {0}' -f $Text) -ForegroundColor Cyan
}

# Runs a native command; its output goes to the host, never into the caller's return value. Throws on a non-zero exit code.
function Invoke-Checked([string]$File, [string[]]$Arguments) {
    & $File @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw ('{0} {1} exited with {2}' -f $File, ($Arguments -join ' '), $LASTEXITCODE) }
}

# ssh to the Mac (never asks for anything). Output goes to the console; returns the exit code.
function Invoke-Remote([string]$SshHost, [string]$Command) {
    & ssh -o BatchMode=yes -o ConnectTimeout=20 $SshHost $Command | Out-Host
    return $LASTEXITCODE
}

function Get-Sha256Hex([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($Path)
    try { return ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
}
