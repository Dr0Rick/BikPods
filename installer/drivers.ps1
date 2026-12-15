param(
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'

$packages = @{ 'ntapd.inf' = 'NTAPD'; 'nta2dpvm.inf' = 'NTA2DPVM' }
$services = 'NTAPD', 'NTA2DPVM'
$hardwareIds = 'WPods\NTA2DPVM', 'Root\NTA2DPVM'
$record = Join-Path $PSScriptRoot 'installed.txt'
$certSubject = 'CN=WPods Test Signing'
$certStores = 'Root', 'TrustedPublisher'

function Get-StorePackages {
    $recorded = @(Get-Content $record -ErrorAction Ignore)
    $found = @{}
    foreach ($driver in Get-WindowsDriver -Online) {
        $inf = (Split-Path $driver.OriginalFileName -Leaf).ToLowerInvariant()
        if ($packages.ContainsKey($inf) -and ($driver.ProviderName -eq $packages[$inf] -or $driver.Driver -in $recorded)) {
            $found[$driver.Driver] = $driver
        }
    }
    $found
}

function Get-OurDevices {
    Get-PnpDevice -ErrorAction Ignore | Where-Object {
        $_.Service -in $services -or @($_.HardwareID | Where-Object { $_ -in $hardwareIds }).Count -gt 0
    }
}

$failed = $false
$restart = $false
try {
    foreach ($device in Get-OurDevices) {
        pnputil /remove-device $device.InstanceId | Out-Host
        $failed = $failed -or ($LASTEXITCODE -notin 0, 3010)
        $restart = $restart -or ($LASTEXITCODE -eq 3010)
    }
    foreach ($name in (Get-StorePackages).Keys) {
        pnputil /delete-driver $name /uninstall | Out-Host
        $failed = $failed -or ($LASTEXITCODE -notin 0, 3010)
        $restart = $restart -or ($LASTEXITCODE -eq 3010)
    }
} catch {
    Write-Host $_
    $failed = $true
} finally {
    foreach ($certStore in $certStores) {
        foreach ($trusted in Get-ChildItem "Cert:\LocalMachine\$certStore") {
            if ($trusted.Subject -eq $certSubject) {
                Remove-Item $trusted.PSPath
                Write-Host "Removed certificate $($trusted.Thumbprint) from LocalMachine\$certStore"
            }
        }
    }
}
if ($failed) {
    exit 1
}
Remove-Item $record -ErrorAction Ignore
foreach ($name in 'NTAPD', 'NTA2DPVM') {
    Remove-Item (Join-Path $PSScriptRoot $name) -Recurse -Force -ErrorAction Ignore
}
if ($restart) {
    exit 3010
}
exit 0
