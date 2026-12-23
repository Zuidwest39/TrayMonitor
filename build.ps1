#requires -Version 5.1
<#
    Publishes TrayMonitor.

    Default: framework-dependent single-file exe in .\dist (~0.62 MiB).
             Requires .NET 10 Desktop Runtime (x64) on the target machine.

    -SelfContained: self-contained single-file exe in .\dist-selfcontained (~47 MiB).
             Runs without .NET installed; slower to copy, but portable.

    Both variants need the PawnIo folder and install-pawnio.ps1 next to the exe.
#>
[CmdletBinding()]
param(
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot

if ($SelfContained) {
    $outDir = Join-Path $PSScriptRoot 'dist-selfcontained'
    dotnet publish .\TrayMonitor.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $outDir
} else {
    $outDir = Join-Path $PSScriptRoot 'dist'
    dotnet publish .\TrayMonitor.csproj `
        -c Release `
        -r win-x64 `
        --self-contained false `
        -p:PublishSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $outDir
}

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exe = Join-Path $outDir 'TrayMonitor.exe'
if (Test-Path -LiteralPath $exe) {
    $size = [math]::Round((Get-Item -LiteralPath $exe).Length / 1MB, 2)
    Write-Host "Done: $exe ($size MB)"
} else {
    Write-Error "Publish output not found: $exe"
    exit 1
}
