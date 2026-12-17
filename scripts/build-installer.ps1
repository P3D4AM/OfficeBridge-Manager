#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the self-contained Windows x64 output and packages the Inno Setup installer.
.DESCRIPTION
    Run on a Windows machine with .NET 10 SDK and Inno Setup 6+ installed
    (ISCC.exe on PATH or in the default Program Files location).
    - Publishes the app (self-contained win-x64) into publish/win-x64.
    - Compiles installer/OfficeBridgeManager.iss into
      installer/OfficeBridgeManager-Setup-<version>.exe.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

Write-Host '== OfficeBridge Manager: build installer ==' -ForegroundColor Cyan

# 1) test + publish
dotnet test (Join-Path $repoRoot 'OfficeBridgeManager.sln')
if ($LASTEXITCODE -ne 0) { throw 'unit tests failed' }

dotnet publish (Join-Path $repoRoot 'src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj') `
    -c $Configuration -r win-x64 --self-contained true `
    -o (Join-Path $repoRoot 'publish/win-x64')
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

# 2) Inno Setup
$iscc = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
if (-not $iscc) {
    $candidates = @(
        "$env:ProgramFiles (x86)\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found — install from https://jrsoftware.org/isdl.php' }

Write-Host "Compiling installer with $iscc"
& $iscc (Join-Path $repoRoot 'installer/OfficeBridgeManager.iss')
if ($LASTEXITCODE -ne 0) { throw 'installer compilation failed' }

Get-ChildItem (Join-Path $repoRoot 'installer') -Filter 'OfficeBridgeManager-Setup-*.exe' |
    ForEach-Object { Write-Host "Built: $($_.FullName)" -ForegroundColor Green }
