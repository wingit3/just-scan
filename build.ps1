# Builds Just Scan into a single portable JustScan.exe in .\dist
#
# Needs the .NET 8 SDK (https://dotnet.microsoft.com/download/dotnet/8.0).
# No other tools, no NuGet packages, no admin rights.

param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    throw 'The .NET 8 SDK was not found. Install it from https://dotnet.microsoft.com/download/dotnet/8.0 and run this script again.'
}

Write-Host 'Generating the application icon...'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'build\make-icon.ps1')

Write-Host 'Running tests...'
& $dotnet.Source run --project (Join-Path $root 'tests\JustScan.Tests\JustScan.Tests.csproj') -c $Configuration

if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)" }

Write-Host 'Publishing Just Scan...'
& $dotnet.Source publish (Join-Path $root 'JustScan.csproj') `
    -c $Configuration `
    -o (Join-Path $root 'dist') `
    -p:DebugType=none

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

$exe = Join-Path $root 'dist\JustScan.exe'
if (-not (Test-Path $exe)) { throw 'Build finished but dist\JustScan.exe is missing.' }

$size = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host ''
Write-Host "Done: $exe ($size MB)" -ForegroundColor Green
Write-Host 'Just copy that one file anywhere and run it. No installer needed.'
