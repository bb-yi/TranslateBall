param(
    [string]$PythonVersion = "3.13.2"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$sidecar = Join-Path $root "src\TranslatorSidecar"
$runtime = Join-Path $sidecar "runtime\python"
$cache = Join-Path $root ".tmp\python-runtime"
$zipPath = Join-Path $cache "python-embed.zip"
$getPip = Join-Path $cache "get-pip.py"
$versionNoDots = $PythonVersion.Replace(".", "")
$embedUrl = "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-embed-amd64.zip"

New-Item -ItemType Directory -Force -Path $cache | Out-Null
if (Test-Path $runtime) {
    Remove-Item -LiteralPath $runtime -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $runtime | Out-Null

Invoke-WebRequest -Uri $embedUrl -OutFile $zipPath
Expand-Archive -LiteralPath $zipPath -DestinationPath $runtime -Force

$pth = Join-Path $runtime "python$versionNoDots._pth"
if (Test-Path $pth) {
    $content = Get-Content -Raw -LiteralPath $pth
    $content = $content -replace "#import site", "import site"
    Set-Content -LiteralPath $pth -Value $content -NoNewline
}

Invoke-WebRequest -Uri "https://bootstrap.pypa.io/get-pip.py" -OutFile $getPip
$embeddedPython = Join-Path $runtime "python.exe"
& $embeddedPython $getPip
& $embeddedPython -m pip install -r (Join-Path $sidecar "requirements.txt")

Write-Host "Embedded Python runtime ready at $runtime"
