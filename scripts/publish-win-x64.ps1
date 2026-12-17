#Requires -Version 5.1
<#
.SYNOPSIS
    Publishes the self-contained Windows x64 build (no installer).
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Output = 'publish/win-x64'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

dotnet publish (Join-Path $repoRoot 'src/OfficeBridgeManager.App/OfficeBridgeManager.App.csproj') `
    -c $Configuration -r win-x64 --self-contained true `
    -o (Join-Path $repoRoot $Output)

Write-Host "Published to $repoRoot\$Output" -ForegroundColor Green

# Optional ZIP for distribution
if (Get-Command 'Compress-Archive' -ErrorAction SilentlyContinue) {
    $zip = Join-Path $repoRoot 'OfficeBridgeManager-win-x64.zip'
    Compress-Archive -Path (Join-Path $repoRoot "$Output\*") -DestinationPath $zip -Force
    Write-Host "Zip: $zip" -ForegroundColor Green
}
