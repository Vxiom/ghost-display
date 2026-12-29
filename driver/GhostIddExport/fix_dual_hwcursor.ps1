#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'

# 1. Refuse to swap the UMDF driver while Ghost Mode is actively mirroring
$restoreJsonPath = Join-Path $env:LOCALAPPDATA 'GhostDisplay\restore_state.json'
if (Test-Path $restoreJsonPath) {
    try {
        $restoreState = Get-Content $restoreJsonPath -Raw | ConvertFrom-Json
        if ($restoreState.GhostModeActive -eq $true) {
            throw "Ghost Mode is currently active. Please disengage Ghost Mode first, then re-run this script."
        }
    }
    catch {
        if ($_.Exception.Message -like 'Ghost Mode is currently active*') { throw }
    }
}

# 2. Locate the active GhostIddExport-patched MttVDD DriverStore package
$repoRoot = Join-Path $env:SystemRoot 'System32\DriverStore\FileRepository'
$candidateInf = Get-ChildItem -Path $repoRoot -Filter 'mttvdd.inf' -Recurse -ErrorAction SilentlyContinue |
    Where-Object {
        $dir = $_.DirectoryName
        (Test-Path (Join-Path $dir 'MttVDD.dll')) -and (Test-Path (Join-Path $dir 'GhostIddExport.dll'))
    } |
    Sort-Object { (Get-Item (Join-Path $_.DirectoryName 'MttVDD.dll')).LastWriteTimeUtc } -Descending |
    Select-Object -First 1

if (-not $candidateInf) {
    throw "Could not find an active MttVDD DriverStore folder containing MttVDD.dll and GhostIddExport.dll."
}

$srcDir = $candidateInf.DirectoryName
Write-Host "[1/6] Source DriverStore package: $srcDir"

# 3. Locate the existing trusted local UMDF signing certificate
$cert = Get-ChildItem 'Cert:\LocalMachine\My' |
    Where-Object {
        $_.HasPrivateKey -and
        $_.Subject -eq 'CN=GhostDisplay Local UMDF Driver'
    } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    throw "Signing certificate 'CN=GhostDisplay Local UMDF Driver' with private key was not found in Cert:\LocalMachine\My."
}
Write-Host "[2/6] Using signing certificate: $($cert.Subject) [$($cert.Thumbprint)]"

# 4. Stage a clean working copy
$stageDir = Join-Path $env:TEMP ("GhostMttVddHwCursorFix_" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $srcDir 'MttVDD.dll') -Destination (Join-Path $stageDir 'MttVDD.dll') -Force
    Copy-Item -Path (Join-Path $srcDir 'GhostIddExport.dll') -Destination (Join-Path $stageDir 'GhostIddExport.dll') -Force
    Copy-Item -Path (Join-Path $srcDir 'mttvdd.inf') -Destination (Join-Path $stageDir 'mttvdd.inf') -Force

    # 5. Patch MttVDD.dll: replace hardcoded named event "VirtualDisplayDriverMouse" (lea r9, [rip+0x21DC3])
    #    with anonymous per-process event (xor r9d, r9d; nop; nop; nop; nop) so isolated WUDFHost processes never collide.
    $dllPath = Join-Path $stageDir 'MttVDD.dll'
    $raw = [IO.File]::ReadAllBytes($dllPath)

    $pe = [BitConverter]::ToInt32($raw, 0x3C)
    $magic = [BitConverter]::ToUInt16($raw, $pe + 24)
    if ($magic -ne 0x20B) {
        throw ("Unexpected PE optional header magic 0x{0:X} (expected PE32+ 0x20B)." -f $magic)
    }

    $patchOff = 0xB91E
    $expected = [byte[]]@(0x4C, 0x8D, 0x0D, 0xC3, 0x1D, 0x02, 0x00)
    $replacement = [byte[]]@(0x45, 0x33, 0xC9, 0x90, 0x90, 0x90, 0x90)

    $matchesExpected = $true
    $matchesPatched = $true
    for ($i = 0; $i -lt $expected.Length; $i++) {
        if ($raw[$patchOff + $i] -ne $expected[$i]) {
            $matchesExpected = $false
        }
        if ($raw[$patchOff + $i] -ne $replacement[$i]) {
            $matchesPatched = $false
        }
    }

    if ($matchesPatched) {
        Write-Host "[3/6] Active MttVDD.dll is already patched for dual-adapter hardware cursor."
        return
    }
    if (-not $matchesExpected) {
        throw ("Unexpected opcode bytes at MttVDD.dll+0x{0:X}: {1}" -f $patchOff, ([BitConverter]::ToString($raw[$patchOff..($patchOff + $expected.Length - 1)])))
    }

    # Strip existing Authenticode signature cleanly via Security Directory (DataDirectory[4])
    $opt = $pe + 24
    $ddBase = $opt + 112
    $secTableOff = [BitConverter]::ToUInt32($raw, $ddBase + 4 * 8)
    $secTableLen = [BitConverter]::ToUInt32($raw, $ddBase + 4 * 8 + 4)

    $trimmedLen = $raw.Length
    if ($secTableOff -gt 0 -and $secTableLen -gt 0 -and $secTableOff -lt $raw.Length) {
        $trimmedLen = [int]$secTableOff
    }
    $patched = New-Object byte[] $trimmedLen
    [Array]::Copy($raw, 0, $patched, 0, $trimmedLen)

    # Zero PE CheckSum and Security Directory before re-signing
    [Array]::Copy([BitConverter]::GetBytes([uint32]0), 0, $patched, $opt + 64, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0), 0, $patched, $ddBase + 4 * 8, 4)
    [Array]::Copy([BitConverter]::GetBytes([uint32]0), 0, $patched, $ddBase + 4 * 8 + 4, 4)

    [Array]::Copy($replacement, 0, $patched, $patchOff, $replacement.Length)
    [IO.File]::WriteAllBytes($dllPath, $patched)
    Write-Host "[3/6] Patched MttVDD.dll at file offset 0xB91E (anonymous per-process mouse event)."

    # Bump DriverVer in staged mttvdd.inf so pnputil upgrades existing Root\MttVDD instances cleanly
    $infPath = Join-Path $stageDir 'mttvdd.inf'
    $infText = [IO.File]::ReadAllText($infPath)
    $newInfText = [regex]::Replace(
        $infText,
        '(?im)^DriverVer\s*=.*$',
        'DriverVer = 12/27/2026,11.30.4.438')
    if ($newInfText -eq $infText) {
        throw "Could not locate DriverVer line in mttvdd.inf."
    }
    [IO.File]::WriteAllText($infPath, $newInfText, [Text.Encoding]::ASCII)

    # Sign MttVDD.dll, regenerate MttVDD.cat, sign MttVDD.cat, and verify both before touching DriverStore
    $sigDll = Set-AuthenticodeSignature -FilePath $dllPath -Certificate $cert -HashAlgorithm SHA256
    if ($sigDll.Status -ne 'Valid') {
        throw "MttVDD.dll signature failed: $($sigDll.Status) ($($sigDll.StatusMessage))"
    }

    $catPath = Join-Path $stageDir 'MttVDD.cat'
    $catRes = New-FileCatalog -Path $stageDir -CatalogFilePath $catPath -CatalogVersion 2
    if (-not (Test-Path $catPath)) {
        throw "New-FileCatalog did not create $catPath"
    }

    $sigCat = Set-AuthenticodeSignature -FilePath $catPath -Certificate $cert -HashAlgorithm SHA256
    if ($sigCat.Status -ne 'Valid') {
        throw "MttVDD.cat signature failed: $($sigCat.Status) ($($sigCat.StatusMessage))"
    }

    $verifyDll = Get-AuthenticodeSignature -FilePath $dllPath
    $verifyCat = Get-AuthenticodeSignature -FilePath $catPath
    if ($verifyDll.Status -ne 'Valid' -or $verifyCat.Status -ne 'Valid') {
        throw "Signature verification failed (DLL=$($verifyDll.Status), CAT=$($verifyCat.Status))."
    }
    Write-Host "[4/6] Signed and verified MttVDD.dll and MttVDD.cat cleanly."

    # 6. Install / upgrade driver package in Windows DriverStore
    Write-Host "[5/6] Installing updated MttVDD package via pnputil..."
    $pnpOut = & pnputil.exe /add-driver $infPath /install 2>&1
    $pnpExit = $LASTEXITCODE
    $pnpOut | ForEach-Object { Write-Host "       $_" }
    if ($pnpExit -ne 0 -and $pnpExit -ne 3010) {
        throw "pnputil exited with code $pnpExit"
    }

    Write-Host "[6/6] Done (pnputil exit=$pnpExit). Re-engage Ghost Mode (and restart NotchPixel once if already open)."
}
finally {
    if (Test-Path $stageDir) {
        Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
