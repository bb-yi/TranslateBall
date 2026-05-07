param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SkipEmbeddedPython,
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $root "publish\TranslateBall"
$sidecarDir = Join-Path $root "src\TranslatorSidecar"
$embeddedPython = Join-Path $sidecarDir "runtime\python\python.exe"

function Assert-PathExists {
    param(
        [string]$Path,
        [string]$Message
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        throw $Message
    }
}

try {
    if (-not $SkipEmbeddedPython -and -not (Test-Path -LiteralPath $embeddedPython)) {
        & (Join-Path $PSScriptRoot "prepare-embedded-python.ps1")
        if ($LASTEXITCODE -ne 0) {
            throw "prepare-embedded-python.ps1 failed with exit code $LASTEXITCODE."
        }
    }

    Assert-PathExists -Path $embeddedPython -Message "Embedded Python is missing at $embeddedPython. Run scripts\prepare-embedded-python.ps1 or pass -SkipEmbeddedPython only for local diagnostics."
    & $embeddedPython -c "from argostranslate import package, translate"
    if ($LASTEXITCODE -ne 0) {
        throw "Embedded Python cannot import TranslatorSidecar dependencies. Run scripts\prepare-embedded-python.ps1."
    }

    Push-Location (Join-Path $root "src\PanelApp")
    try {
        if (Test-Path -LiteralPath "package-lock.json") {
            npm ci
        }
        else {
            npm install
        }
        if ($LASTEXITCODE -ne 0) {
            throw "npm dependency install failed with exit code $LASTEXITCODE."
        }

        npm run build
        if ($LASTEXITCODE -ne 0) {
            throw "Panel build failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    if (Test-Path -LiteralPath $publishDir) {
        Remove-Item -LiteralPath $publishDir -Recurse -Force
    }

    $publishArgs = @(
        "publish",
        (Join-Path $root "src\DesktopHost\DesktopHost.csproj"),
        "-c", $Configuration,
        "-r", $Runtime,
        "--self-contained", "true",
        "-p:PublishSingleFile=false",
        "-p:Platform=x64",
        "-o", $publishDir
    )
    if ($NoRestore) {
        $publishArgs += "--no-restore"
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $requiredFiles = @(
        "DesktopHost.exe",
        "PanelApp\dist\index.html",
        "TranslatorSidecar\translator_sidecar.py",
        "TranslatorSidecar\runtime\python\python.exe"
    )
    foreach ($relativePath in $requiredFiles) {
        Assert-PathExists -Path (Join-Path $publishDir $relativePath) -Message "Publish output is incomplete. Missing $relativePath."
    }

    Write-Host "Published to $publishDir"
}
catch {
    Write-Error $_
    exit 1
}
