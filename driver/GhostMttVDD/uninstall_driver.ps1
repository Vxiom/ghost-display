#Requires -RunAsAdministrator
param(
    [switch]$RemoveCert = $true,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

function Write-Info([string]$msg) {
    if (-not $Quiet) {
        Write-Host $msg
    }
}

# 1. Remove any Root\MttVDD / MttVDD Display device instances
$removedDevices = 0
$dispDevices = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue
foreach ($dev in $dispDevices) {
    try {
        $hwProp = Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction SilentlyContinue
        if ($hwProp -and ($hwProp.Data | Where-Object { $_ -match 'MttVDD' })) {
            Write-Info "[1/3] Removing virtual display device: $($dev.InstanceId)"
            & pnputil.exe /remove-device "$($dev.InstanceId)" 2>&1 | Out-Null
            $removedDevices++
        }
    }
    catch { }
}
if ($removedDevices -eq 0) {
    Write-Info "[1/3] No MttVDD virtual display device instances found."
}

# 2. Remove OEM mttvdd.inf driver packages from DriverStore
Write-Info "[2/3] Checking DriverStore for MttVDD packages..."
$enumOut = & pnputil.exe /enum-drivers 2>&1
$publishedNames = @()
$curOem = $null
foreach ($line in $enumOut) {
    if ($line -match '^\s*Published Name\s*:\s*(\S+)') {
        $curOem = $Matches[1].Trim()
    }
    elseif ($curOem -and $line -match '^\s*Original Name\s*:\s*mttvdd\.inf\b') {
        $publishedNames += $curOem
        $curOem = $null
    }
    elseif ($line -match '^\s*$') {
        $curOem = $null
    }
}

foreach ($oem in ($publishedNames | Select-Object -Unique)) {
    Write-Info "      Deleting driver package $oem..."
    & pnputil.exe /delete-driver $oem /uninstall /force 2>&1 | Out-Null
}
if ($publishedNames.Count -eq 0) {
    Write-Info "      No MttVDD OEM INF packages present in DriverStore."
}

# 3. Remove machine-local UMDF signing certificate if requested
if ($RemoveCert) {
    Write-Info "[3/3] Removing local UMDF signing certificate (CN=GhostDisplay Local UMDF Driver)..."
    $certSubject = 'CN=GhostDisplay Local UMDF Driver'
    foreach ($storeName in @('My', 'Root', 'TrustedPublisher')) {
        $storePath = "Cert:\LocalMachine\$storeName"
        Get-ChildItem $storePath -ErrorAction SilentlyContinue |
            Where-Object { $_.Subject -eq $certSubject } |
            ForEach-Object {
                Remove-Item -Path $_.PSPath -Force -ErrorAction SilentlyContinue
            }
    }
}
else {
    Write-Info "[3/3] Keeping local UMDF certificate (-RemoveCert:`$false)."
}

Write-Info "MttVDD uninstall complete."
