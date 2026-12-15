$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. "$PSScriptRoot\common.ps1"

$native = [IO.Path]::GetFullPath("$PSScriptRoot\..\.build\native")
$models = "$native\bin\models"
$scripts = "$PSScriptRoot\export"
New-Item -ItemType Directory -Force $models | Out-Null

if (-not (Test-Path "$models\nsnet2_48k.onnx")) {
    $dir = "$native\src\export\nsnet2"
    $name = 'nsnet2-20ms-48k-baseline.onnx'
    Get-Pinned "https://raw.githubusercontent.com/microsoft/DNS-Challenge/5582dcf5ba43155621de72a035eb54a7d233af14/NSNet2-baseline/$name" "$dir\dl\$name" 'E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453'

    $requirements = "$PSScriptRoot\requirements-export.txt"
    $venv = "$native\venv-export"
    $python = "$venv\Scripts\python.exe"
    $stamp = "$venv\packages.txt"
    $want = Get-Content $requirements -Raw
    if (-not ((Test-Path $stamp) -and (Get-Content $stamp -Raw) -eq $want)) {
        if (Test-Path $venv) {
            Remove-Item -Recurse -Force $venv
        }
        & py -3.11 -m venv $venv
        if ($LASTEXITCODE) {
            throw "py -3.11 -m venv failed (Python 3.11 is required)"
        }
        & $python -m pip install --no-input --disable-pip-version-check --require-hashes --no-deps -r $requirements
        if ($LASTEXITCODE) {
            throw "pip install failed for venv-export"
        }
        Set-Content $stamp $want -NoNewline
    }

    & $python -I "$scripts\export_nsnet2.py" "$dir\dl\$name" "$models\nsnet2_48k.onnx"
    if ($LASTEXITCODE) {
        throw "export_nsnet2.py failed ($LASTEXITCODE)"
    }
}

Write-Host "Exported models are in $models"
