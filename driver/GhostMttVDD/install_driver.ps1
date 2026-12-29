#Requires -RunAsAdministrator
param(
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

function Write-Info([string]$msg) {
    if (-not $Quiet) {
        Write-Host $msg
    }
}

# 1. Refuse to replace the UMDF driver while Ghost Mode is actively mirroring
$restoreJsonPath = Join-Path $env:LOCALAPPDATA 'GhostDisplay\restore_state.json'
if (Test-Path $restoreJsonPath) {
    try {
        $restoreState = Get-Content $restoreJsonPath -Raw | ConvertFrom-Json
        if ($restoreState.GhostModeActive -eq $true) {
            throw "Ghost Mode is currently active. Disengage Ghost Mode first, then re-run this installer."
        }
    }
    catch {
        if ($_.Exception.Message -like 'Ghost Mode is currently active*') { throw }
    }
}

$driverSrcDir = $PSScriptRoot
foreach ($req in @('MttVDD.dll', 'GhostIddExport.dll', 'mttvdd.inf', 'vdd_settings.xml')) {
    if (-not (Test-Path (Join-Path $driverSrcDir $req))) {
        throw "Missing required driver file: $req in $driverSrcDir"
    }
}

# 2. Prepare C:\VirtualDisplayDriver configuration and HKLM VDDPATH
$vddConfigDir = 'C:\VirtualDisplayDriver'
if (-not (Test-Path $vddConfigDir)) {
    New-Item -ItemType Directory -Path $vddConfigDir -Force | Out-Null
}

$dstXml = Join-Path $vddConfigDir 'vdd_settings.xml'
if (-not (Test-Path $dstXml)) {
    Copy-Item -Path (Join-Path $driverSrcDir 'vdd_settings.xml') -Destination $dstXml -Force
    Write-Info "[1/6] Created default $dstXml"
}
else {
    Write-Info "[1/6] Preserving existing $dstXml"
}

$regVddKey = 'HKLM:\SOFTWARE\MikeTheTech\VirtualDisplayDriver'
New-Item -Path $regVddKey -Force | Out-Null
New-ItemProperty -Path $regVddKey -Name 'VDDPATH' -Value $vddConfigDir -PropertyType String -Force | Out-Null

# Auto-detect discrete GPU (NVIDIA / AMD / discrete Arc) and populate adapter.txt + friendlyname if unset
$gpus = Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object {
    $n = $_.Name
    -not [string]::IsNullOrWhiteSpace($n) -and
    $n -notmatch 'Microsoft Basic|Virtual|MttVDD|Parsec|Citrix|Remote|Intel\(R\)|UHD Graphics|Iris'
}
$dgpu = $gpus | Where-Object { $_.Name -match 'NVIDIA|GeForce|Quadro|RTX|GTX|Radeon|AMD' } | Select-Object -First 1
if (-not $dgpu) {
    $dgpu = $gpus | Select-Object -First 1
}

if ($dgpu -and -not [string]::IsNullOrWhiteSpace($dgpu.Name)) {
    $dgpuName = $dgpu.Name.Trim()
    $adapterTxt = Join-Path $vddConfigDir 'adapter.txt'
    [IO.File]::WriteAllText($adapterTxt, $dgpuName, (New-Object Text.UTF8Encoding($false)))
    Write-Info "[2/6] Discrete GPU detected: $dgpuName (written to adapter.txt)"

    try {
        [xml]$xmlDoc = Get-Content -Path $dstXml -Raw -Encoding UTF8
        $fnNode = $xmlDoc.SelectSingleNode('/vdd_settings/gpu/friendlyname')
        if ($fnNode -and ([string]::IsNullOrWhiteSpace($fnNode.InnerText) -or $fnNode.InnerText.Trim() -eq 'default')) {
            $fnNode.InnerText = $dgpuName
            $utf8NoBom = New-Object Text.UTF8Encoding($false)
            $sw = New-Object IO.StreamWriter($dstXml, $false, $utf8NoBom)
            $xmlDoc.Save($sw)
            $sw.Dispose()
            Write-Info "      Updated vdd_settings.xml friendlyname -> $dgpuName"
        }
    }
    catch {
        Write-Info "      Skipped XML friendlyname update: $($_.Exception.Message)"
    }
}
else {
    Write-Info "[2/6] No discrete GPU matched WMI filter; leaving adapter.txt / friendlyname as configured."
}

# 3. Ensure local non-exportable UMDF code-signing certificate is created and trusted
$certSubject = 'CN=GhostDisplay Local UMDF Driver'
$cert = Get-ChildItem 'Cert:\LocalMachine\My' -ErrorAction SilentlyContinue |
    Where-Object { $_.HasPrivateKey -and $_.Subject -eq $certSubject } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    Write-Info "[3/6] Generating machine-local non-exportable UMDF code-signing certificate..."
    $cert = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject $certSubject `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -KeyExportPolicy NonExportable `
        -NotAfter (Get-Date).AddYears(10)
}
else {
    Write-Info "[3/6] Reusing existing certificate [$($cert.Thumbprint)]"
}

$stageDir = Join-Path $env:TEMP ("GhostMttVddInstall_" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

try {
    # Trust public certificate only (.cer) in Root and TrustedPublisher (works with Secure Boot enabled)
    $cerPath = Join-Path $stageDir 'ghost_umdf_public.cer'
    Export-Certificate -Cert $cert -FilePath $cerPath -Type CERT | Out-Null

    foreach ($storeName in @('Root', 'TrustedPublisher')) {
        $storePath = "Cert:\LocalMachine\$storeName"
        $already = Get-ChildItem $storePath -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $cert.Thumbprint } |
            Select-Object -First 1
        if (-not $already) {
            Import-Certificate -FilePath $cerPath -CertStoreLocation $storePath | Out-Null
        }
    }
    Remove-Item -Path $cerPath -Force -ErrorAction SilentlyContinue

    # 4. Stage driver files, sign binaries + catalog
    $dllMtt = Join-Path $stageDir 'MttVDD.dll'
    $dllExp = Join-Path $stageDir 'GhostIddExport.dll'
    $infPath = Join-Path $stageDir 'mttvdd.inf'
    $catPath = Join-Path $stageDir 'MttVDD.cat'

    Copy-Item -Path (Join-Path $driverSrcDir 'MttVDD.dll') -Destination $dllMtt -Force
    Copy-Item -Path (Join-Path $driverSrcDir 'GhostIddExport.dll') -Destination $dllExp -Force
    Copy-Item -Path (Join-Path $driverSrcDir 'mttvdd.inf') -Destination $infPath -Force

    foreach ($bin in @($dllMtt, $dllExp)) {
        $sig = Set-AuthenticodeSignature -FilePath $bin -Certificate $cert -HashAlgorithm SHA256
        if ($sig.Status -ne 'Valid') {
            throw "Signing failed for $(Split-Path $bin -Leaf): $($sig.Status) ($($sig.StatusMessage))"
        }
    }

    New-FileCatalog -Path $stageDir -CatalogFilePath $catPath -CatalogVersion 2 | Out-Null
    if (-not (Test-Path $catPath)) {
        throw "New-FileCatalog did not create $catPath"
    }

    $sigCat = Set-AuthenticodeSignature -FilePath $catPath -Certificate $cert -HashAlgorithm SHA256
    if ($sigCat.Status -ne 'Valid') {
        throw "Signing failed for MttVDD.cat: $($sigCat.Status) ($($sigCat.StatusMessage))"
    }

    foreach ($checkFile in @($dllMtt, $dllExp, $catPath)) {
        $v = Get-AuthenticodeSignature -FilePath $checkFile
        if ($v.Status -ne 'Valid') {
            throw "Signature verification failed for $(Split-Path $checkFile -Leaf): $($v.Status)"
        }
    }
    Write-Info "[4/6] Signed and verified MttVDD.dll, GhostIddExport.dll, and MttVDD.cat cleanly."

    # 5. Install driver package into Windows DriverStore
    Write-Info "[5/6] Adding driver package to DriverStore via pnputil..."
    $pnpOut = & pnputil.exe /add-driver $infPath /install 2>&1
    $pnpExit = $LASTEXITCODE
    if (-not $Quiet) {
        $pnpOut | ForEach-Object { Write-Host "       $_" }
    }
    if ($pnpExit -ne 0 -and $pnpExit -ne 3010) {
        throw "pnputil /add-driver failed with exit code $pnpExit"
    }

    # Locate the installed mttvdd.inf in DriverStore for Root\MttVDD device creation if needed
    $repoRoot = Join-Path $env:SystemRoot 'System32\DriverStore\FileRepository'
    $installedInf = Get-ChildItem -Path $repoRoot -Filter 'mttvdd.inf' -Recurse -ErrorAction SilentlyContinue |
        Where-Object {
            (Test-Path (Join-Path $_.DirectoryName 'MttVDD.dll')) -and
            (Test-Path (Join-Path $_.DirectoryName 'GhostIddExport.dll'))
        } |
        Sort-Object { $_.LastWriteTimeUtc } -Descending |
        Select-Object -First 1

    # 6. Create Root\MttVDD root-enumerated display adapter if none is present yet
    $hasMttDevice = $false
    $dispDevices = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue
    foreach ($dev in $dispDevices) {
        try {
            $hwProp = Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction SilentlyContinue
            if ($hwProp -and ($hwProp.Data | Where-Object { $_ -match 'MttVDD' })) {
                $hasMttDevice = $true
                break
            }
        }
        catch { }
    }

    if (-not $hasMttDevice) {
        if (-not $installedInf) {
            throw "Driver package added, but installed mttvdd.inf was not located in DriverStore."
        }
        Write-Info "[6/6] Creating Root\MttVDD virtual display device instance..."
        $csharp = @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class GhostMttDeviceHelper {
    private const uint DICD_GENERATE_ID = 0x00000001u;
    private const uint SPDRP_HARDWAREID = 0x00000001u;
    private const uint DIF_REGISTERDEVICE = 0x00000019u;
    private const uint INSTALLFLAG_FORCE = 0x00000001u;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid ClassGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiCreateDeviceInfoW(
        IntPtr DeviceInfoSet, string DeviceName, ref Guid ClassGuid,
        string DeviceDescription, IntPtr hwndParent, uint CreationFlags, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(
        IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, uint Property, byte[] PropertyBuffer, uint PropertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint InstallFunction, IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(
        IntPtr hwndParent, string HardwareId, string FullInfPath, uint InstallFlags, out bool bRebootRequired);

    public static void CreateAndBind(string infPath) {
        Guid cls = new Guid("4D36E968-E325-11CE-BFC1-08002BE10318");
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == IntPtr.Zero || set == INVALID_HANDLE_VALUE)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try {
            SP_DEVINFO_DATA dev = new SP_DEVINFO_DATA();
            dev.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
            if (!SetupDiCreateDeviceInfoW(set, "DISPLAY", ref cls, null, IntPtr.Zero, DICD_GENERATE_ID, ref dev))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            byte[] hw = Encoding.Unicode.GetBytes("Root\\MttVDD\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref dev, SPDRP_HARDWAREID, hw, (uint)hw.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref dev))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            bool reboot = false;
            if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, "Root\\MttVDD", infPath, INSTALLFLAG_FORCE, out reboot))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally {
            SetupDiDestroyDeviceInfoList(set);
        }
    }
}
"@
        Add-Type -TypeDefinition $csharp -Language CSharp
        [GhostMttDeviceHelper]::CreateAndBind($installedInf.FullName)
        Write-Info "      Root\MttVDD adapter created and bound cleanly."
    }
    else {
        Write-Info "[6/6] Existing Root\MttVDD display adapter updated cleanly."
    }
}
finally {
    if (Test-Path $stageDir) {
        Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
