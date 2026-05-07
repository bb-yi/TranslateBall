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
$versionParts = $PythonVersion.Split(".")
$majorMinorNoDots = "$($versionParts[0])$($versionParts[1])"
$embedUrl = "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-embed-amd64.zip"
$getPipUrl = "https://bootstrap.pypa.io/get-pip.py"

function Invoke-Checked {
    param(
        [scriptblock]$Command,
        [string]$Message
    )

    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "$Message Exit code: $LASTEXITCODE."
    }
}

function Invoke-Download {
    param(
        [string]$Uri,
        [string]$OutFile,
        [string]$Description
    )

    for ($attempt = 1; $attempt -le 3; $attempt += 1) {
        try {
            Invoke-WebRequest -Uri $Uri -OutFile $OutFile
            return
        }
        catch {
            if ($attempt -eq 3) {
                throw "Failed to download $Description from $Uri. $($_.Exception.Message)"
            }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

New-Item -ItemType Directory -Force -Path $cache | Out-Null
if (-not (Test-Path -LiteralPath $zipPath)) {
    Invoke-Download -Uri $embedUrl -OutFile $zipPath -Description "embedded Python"
}
if (-not (Test-Path -LiteralPath $getPip)) {
    Invoke-Download -Uri $getPipUrl -OutFile $getPip -Description "get-pip.py"
}

if (Test-Path $runtime) {
    Remove-Item -LiteralPath $runtime -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $runtime | Out-Null

Expand-Archive -LiteralPath $zipPath -DestinationPath $runtime -Force

$pth = Join-Path $runtime "python$majorMinorNoDots._pth"
if (Test-Path $pth) {
    $lines = Get-Content -LiteralPath $pth
    if ($lines -notcontains "Lib\site-packages") {
        $head = $lines | Select-Object -First 2
        $tail = $lines | Select-Object -Skip 2
        $lines = @($head) + "Lib\site-packages" + @($tail)
    }
    $lines = $lines | ForEach-Object {
        if ($_ -eq "#import site") {
            "import site"
        }
        else {
            $_
        }
    }
    [System.IO.File]::WriteAllText($pth, (($lines -join "`r`n") + "`r`n"), [System.Text.UTF8Encoding]::new($false))
}

$embeddedPython = Join-Path $runtime "python.exe"
Invoke-Checked -Message "get-pip.py failed." -Command { & $embeddedPython $getPip }
Invoke-Checked -Message "pip is not available in the embedded runtime." -Command { & $embeddedPython -m pip --version }
Invoke-Checked -Message "Installing TranslatorSidecar requirements failed." -Command { & $embeddedPython -m pip install -r (Join-Path $sidecar "requirements.txt") }
Invoke-Checked -Message "Embedded Python cannot import argostranslate." -Command { & $embeddedPython -c "from argostranslate import package, translate; print('argostranslate ok')" }

Write-Host "Embedded Python runtime ready at $runtime"
