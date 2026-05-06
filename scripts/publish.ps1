param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

Push-Location (Join-Path $root "src\PanelApp")
npm install
npm run build
Pop-Location

dotnet publish (Join-Path $root "src\DesktopHost\DesktopHost.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:Platform=x64 `
    -o (Join-Path $root "publish\TranslateBall")

Write-Host "Published to publish\TranslateBall"
