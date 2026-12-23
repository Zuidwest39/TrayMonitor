#requires -Version 5.1
<#
    Installs TrayMonitor into an administrator-protected folder (default: C:\Program Files\TrayMonitor),
    registers autostart for the current user and starts the installed copy.

    Usage (normal PowerShell; the script requests administrator rights via UAC):
        powershell -ExecutionPolicy Bypass -File .\install-tray.ps1
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'TrayMonitor')
)

$ErrorActionPreference = 'Stop'

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Find-SourceDirectory {
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'TrayMonitor.exe')) {
        return $PSScriptRoot
    }

    $parent = Split-Path -Parent $PSScriptRoot
    $fromTools = Join-Path $parent 'dist'
    if (Test-Path -LiteralPath (Join-Path $fromTools 'TrayMonitor.exe')) {
        return $fromTools
    }

    throw "TrayMonitor.exe not found next to the script or in .\dist. Copy the whole dist folder (including PawnIo) first."
}

$sourceDir = Find-SourceDirectory
$sourceExe = Join-Path $sourceDir 'TrayMonitor.exe'
$sourcePawnIo = Join-Path $sourceDir 'PawnIo'
$sourceInstallPawnIo = Join-Path $sourceDir 'install-pawnio.ps1'
$sourceScript = $PSCommandPath

if (-not (Test-IsAdministrator)) {
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$sourceScript`" -InstallDir `"$InstallDir`""
    Write-Host 'Requesting administrator rights (confirm the UAC prompt)...'
    $powerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    Start-Process -FilePath $powerShell -Verb RunAs -ArgumentList $arguments
    exit 0
}

$targetExe = Join-Path $InstallDir 'TrayMonitor.exe'

# Stop a running copy gracefully so the executable can be replaced.
$running = @(Get-Process -Name 'TrayMonitor' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    foreach ($candidate in @($targetExe, $sourceExe)) {
        if (Test-Path -LiteralPath $candidate) {
            try {
                Start-Process -FilePath $candidate -ArgumentList '--exit' -Wait -WindowStyle Hidden -ErrorAction SilentlyContinue | Out-Null
            } catch { }
        }
    }

    Start-Sleep -Milliseconds 1200
    $stillRunning = @(Get-Process -Name 'TrayMonitor' -ErrorAction SilentlyContinue)
    if ($stillRunning.Count -gt 0) {
        $stillRunning | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 500
    }
}

Write-Host "Installing TrayMonitor to $InstallDir ..."
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
Copy-Item -LiteralPath $sourceExe -Destination $targetExe -Force

if (-not (Test-Path -LiteralPath $sourcePawnIo)) {
    throw "PawnIo folder not found in $sourceDir."
}

$targetPawnIo = Join-Path $InstallDir 'PawnIo'
if (Test-Path -LiteralPath $targetPawnIo) {
    Remove-Item -LiteralPath $targetPawnIo -Recurse -Force
}

Copy-Item -LiteralPath $sourcePawnIo -Destination $targetPawnIo -Recurse -Force

if (Test-Path -LiteralPath $sourceInstallPawnIo) {
    Copy-Item -LiteralPath $sourceInstallPawnIo -Destination (Join-Path $InstallDir 'install-pawnio.ps1') -Force
}

Copy-Item -LiteralPath $sourceScript -Destination (Join-Path $InstallDir 'install-tray.ps1') -Force

# Register the autostart entry for the installed path (Task Scheduler task when PawnIO is installed,
# HKCU Run otherwise). The app itself writes the task XML with the correct user SID and 10 s logon delay.
Write-Host 'Configuring autostart ...'
$autostart = Start-Process -FilePath $targetExe -ArgumentList '--set-autostart', 'on' -Wait -PassThru -WindowStyle Hidden
if ($autostart.ExitCode -ne 0) {
    throw "TrayMonitor failed to configure autostart (exit code $($autostart.ExitCode))."
}

# Start the installed application in the current user session.
Start-Process -FilePath $targetExe

Write-Host "TrayMonitor installed to $InstallDir."
Write-Host 'Autostart is enabled for the current user (10 s delay after logon).'
Write-Host 'You can now delete the old TrayMonitor\dist folder if it is no longer needed.'
