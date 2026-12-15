$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. "$PSScriptRoot\common.ps1"

$Tag = 'v0.5.6'
$Commit = '978576aa8400552a4ce9730838c635aa30db5e61'
$Url = "https://github.com/Rikorose/DeepFilterNet/archive/$Commit.tar.gz"
$Sha256 = '61A0E88025B70643805ED1E0C29B9B07693B538BE538DD189972FC15C1212075'
$Toolchain = '1.79.0-x86_64-pc-windows-msvc'
$Model = 'DeepFilterNet3_onnx.tar.gz'

$root = [IO.Path]::GetFullPath("$PSScriptRoot\..\.build\native")
$dl = "$root\src\dl"
$src = "$root\src\deepfilter"
$obj = "$root\obj\deepfilter"
$bin = "$root\bin"
New-Item -ItemType Directory -Force $dl, $bin | Out-Null

$cargoBin = "$env:USERPROFILE\.cargo\bin"
if (-not (Test-Path "$cargoBin\rustup.exe")) {
    winget install --id Rustlang.Rustup -e --silent --accept-source-agreements --accept-package-agreements
    if (-not (Test-Path "$cargoBin\rustup.exe")) {
        throw 'rustup install failed'
    }
}
$env:Path = "$cargoBin;$env:Path"
rustup toolchain install $Toolchain --profile minimal --no-self-update
if ($LASTEXITCODE) {
    throw "rustup toolchain install $Toolchain failed"
}

$archive = "$dl\DeepFilterNet-$Commit.tar.gz"
Get-Pinned $Url $archive $Sha256

Reset-Dir $src
& "$env:SystemRoot\System32\tar.exe" -xf $archive -C $src --exclude "DeepFilterNet-$Commit/DeepFilterNet/README.md"
if ($LASTEXITCODE) {
    throw 'tar failed'
}
$s = "$src\DeepFilterNet-$Commit"

$env:CARGO_TARGET_DIR = $obj
$env:RUSTFLAGS = '-C target-feature=+crt-static -C link-arg=/NODEFAULTLIB:libucrt.lib -C link-arg=ucrt.lib'
Push-Location $s
try {
    cargo "+$Toolchain" rustc --profile release-lto --locked -p deep_filter --lib --no-default-features --features capi --crate-type cdylib
    if ($LASTEXITCODE) {
        throw 'cargo rustc failed'
    }
}
finally {
    Pop-Location
    Remove-Item env:RUSTFLAGS
    Remove-Item env:CARGO_TARGET_DIR
}

Copy-Item "$obj\release-lto\df.dll" "$bin\deepfilter.dll" -Force
Copy-Item "$s\models\$Model" "$bin\$Model" -Force
Write-Host "Built $bin\deepfilter.dll ($((Get-Item "$bin\deepfilter.dll").Length) bytes), model $Model ($((Get-Item "$bin\$Model").Length) bytes)"
