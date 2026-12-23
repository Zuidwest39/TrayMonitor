#requires -Version 5.1
<#
    Installs PawnIO 2.2.0 (official signed driver, https://pawnio.eu) for TrayMonitor.

    - Downloads the official installer from the namazso/PawnIO.Setup GitHub release.
    - Verifies the pinned SHA-256 hash and the Authenticode signature (namazso.eu).
    - Shows the standard Windows UAC prompt and installs silently ("-install -silent").

    Usage (normal PowerShell, no need to open it as administrator manually):
        powershell -ExecutionPolicy Bypass -File .\tools\install-pawnio.ps1
#>
[CmdletBinding()]
param(
    [string]$SetupPath
)

$ErrorActionPreference = 'Stop'

$Version = '2.2.0'
$Url = "https://github.com/namazso/PawnIO.Setup/releases/download/$Version/PawnIO_setup.exe"
$ExpectedSha256 = '1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032'

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-PawnIoInstalled {
    try {
        $device = Get-CimInstance Win32_PnPEntity -ErrorAction Stop |
            Where-Object { $_.Name -match '^PawnIO$' -or $_.DeviceID -eq 'ROOT\PAWNIO\0000' } |
            Select-Object -First 1
        if ($device) { return $true }
    } catch { }
    return $false
}

if (Test-PawnIoInstalled) {
    Write-Host 'PawnIO is already installed.'
    exit 0
}

if (-not (Test-IsAdministrator)) {
    # Ask Windows for elevation once; the elevated copy verifies and installs.
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($SetupPath) {
        $arguments += " -SetupPath `"$SetupPath`""
    }
    Write-Host 'Requesting administrator rights (confirm the UAC prompt)...'
    $powerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    Start-Process -FilePath $powerShell -Verb RunAs -ArgumentList $arguments
    exit 0
}

$target = if ($SetupPath) { $SetupPath } else { Join-Path $env:TEMP 'PawnIO_setup.exe' }

if (-not (Test-Path -LiteralPath $target)) {
    Write-Host "Downloading PawnIO $Version..."
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $target
}

$hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
if ($hash -ne $ExpectedSha256) {
    throw "PawnIO_setup.exe SHA-256 mismatch: $hash"
}

$signature = Get-AuthenticodeSignature -LiteralPath $target
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'namazso\.eu') {
    throw "PawnIO_setup.exe signature check failed ($($signature.Status), $($signature.SignerCertificate.Subject))."
}

Write-Host "Installing PawnIO $Version..."
$process = Start-Process -FilePath $target -ArgumentList '-install', '-silent' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw "PawnIO installer exited with code $($process.ExitCode)."
}

if (-not (Test-PawnIoInstalled)) {
    throw 'Installer finished, but the PawnIO device was not found.'
}

Write-Host 'PawnIO installed successfully. TrayMonitor will now use it for CPU temperature.'
