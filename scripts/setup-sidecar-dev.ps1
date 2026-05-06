param(
    [string]$Python = "python"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$sidecar = Join-Path $root "src\TranslatorSidecar"
$venv = Join-Path $sidecar ".venv"

if (-not (Test-Path $venv)) {
    & $Python -m venv $venv
}

$venvPython = Join-Path $venv "Scripts\python.exe"
& $venvPython -m pip install --upgrade pip
& $venvPython -m pip install -r (Join-Path $sidecar "requirements.txt")

Write-Host "Development sidecar Python ready at $venvPython"
