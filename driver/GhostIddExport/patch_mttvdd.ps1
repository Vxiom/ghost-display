param(
    [Parameter(Mandatory = $true)][string]$InputDll,
    [Parameter(Mandatory = $true)][string]$OutputDll
)

$ErrorActionPreference = 'Stop'
$srcPath = $InputDll
$dstPath = $OutputDll

$raw = [IO.File]::ReadAllBytes($srcPath)

# Verify expected PE header fields and target instruction sequence
$pe = [BitConverter]::ToInt32($raw, 0x3C)
if ([BitConverter]::ToUInt16($raw, $pe + 6) -ne 5) {
    throw "Unexpected NumberOfSections (expected 5)"
}

$expected = [byte[]]@(0x48, 0x8B, 0xD9, 0x48, 0x89, 0x4C, 0x24, 0x40)
$siteOff = 0x109A2
for ($i = 0; $i -lt $expected.Length; $i++) {
    if ($raw[$siteOff + $i] -ne $expected[$i]) {
        throw ("Mismatch at file offset 0x{0:X}: expected 0x{1:X2}, found 0x{2:X2}" -f ($siteOff + $i), $expected[$i], $raw[$siteOff + $i])
    }
}

# Strip trailing Authenticode signature starting at 0x3A800
$baseSize = 0x3A800
$newSize = 0x3AE00
$out = New-Object byte[] $newSize
[Array]::Copy($raw, 0, $out, 0, $baseSize)

# Zero Security Directory (DataDirectory[4])
$opt = $pe + 24
$ddBase = $opt + 112
[Array]::Copy([BitConverter]::GetBytes([uint32]0), 0, $out, $ddBase + 4*8, 4)
[Array]::Copy([BitConverter]::GetBytes([uint32]0), 0, $out, $ddBase + 4*8 + 4, 4)

# Patch call site at RVA 0x115A2 (file offset 0x109A2): call 0x3F000; nop; nop; nop
# rel32 = 0x3F000 - (0x115A2 + 5) = 0x2DA59
$patchCall = [byte[]]@(0xE8, 0x59, 0xDA, 0x02, 0x00, 0x90, 0x90, 0x90)
[Array]::Copy($patchCall, 0, $out, $siteOff, $patchCall.Length)

# Write .ghcode at VA=0x3F000, RawPtr=0x3A800, RawSize=0x200 (RX: 0x60000020)
# Preserves rbx=rcx (and zeros [rsp+0x40] BEFORE call -> actually note: at entry [rsp+0x40] is caller's [rsp+0x40] BEFORE ret pushes 8 bytes, so inside callee caller's [rsp+0x40] is [rsp+0x48]!)
# Stack check: caller had [rsp+0x40] = mov rbx, rcx (0); mov [rsp+0x40], rcx
# Inside callee after `call rel32`: return addr is at [rsp], so caller [rsp+0x40] is at [rsp+0x48]!
# At 0x3F02B: xor ebx, ebx; mov [rsp+0x48], rbx; ret
$ghCode = [byte[]]@(
    0x4D, 0x85, 0xFF,                         # test r15, r15
    0x74, 0x26,                               # jz   +0x26 -> 0x2B
    0x49, 0x8B, 0x47, 0x08,                   # mov  rax, [r15+0x08]
    0x48, 0x85, 0xC0,                         # test rax, rax
    0x74, 0x1D,                               # jz   +0x1D -> 0x2B
    0x48, 0x8B, 0x50, 0x18,                   # mov  rdx, [rax+0x18] (ID3D11Device*)
    0x48, 0x85, 0xD2,                         # test rdx, rdx
    0x74, 0x14,                               # jz   +0x14 -> 0x2B
    0x48, 0x83, 0xEC, 0x28,                   # sub  rsp, 0x28
    0x49, 0x8B, 0x0F,                         # mov  rcx, [r15]      (IDDCX_SWAPCHAIN)
    0x4D, 0x89, 0xF0,                         # mov  r8,  r14        (IDXGISurface*)
    0xFF, 0x15, 0xD9, 0x11, 0x00, 0x00,       # call qword ptr [rip+0x11D9] -> RVA 0x40200 (0x3F027 + 0x11D9 = 0x40200)
    0x48, 0x83, 0xC4, 0x28,                   # add  rsp, 0x28
    0x31, 0xDB,                               # xor  ebx, ebx
    0x48, 0x89, 0x5C, 0x24, 0x48,             # mov  [rsp+0x48], rbx
    0xC3                                      # ret
)
[Array]::Copy($ghCode, 0, $out, 0x3A800, $ghCode.Length)

# Write .ghimp at VA=0x40000, RawPtr=0x3AA00, RawSize=0x400 (RW: 0xC0000040)
$impOff = 0x3AA00
# Copy existing 18 descriptors (18 * 20 = 360 = 0x168 bytes) from file offset 0x36170
[Array]::Copy($raw, 0x36170, $out, $impOff, 0x168)

# Write 19th IMAGE_IMPORT_DESCRIPTOR at RVA 0x40168 (file off 0x3AB68):
$dOff = $impOff + 0x168
[Array]::Copy([BitConverter]::GetBytes([uint32]0x40210), 0, $out, $dOff + 0, 4)  # OriginalFirstThunk
[Array]::Copy([BitConverter]::GetBytes([uint32]0),       0, $out, $dOff + 4, 4)  # TimeDateStamp
[Array]::Copy([BitConverter]::GetBytes([uint32]0),       0, $out, $dOff + 8, 4)  # ForwarderChain
[Array]::Copy([BitConverter]::GetBytes([uint32]0x40220), 0, $out, $dOff + 12, 4) # Name
[Array]::Copy([BitConverter]::GetBytes([uint32]0x40200), 0, $out, $dOff + 16, 4) # FirstThunk

# IAT at 0x40200 (off 0x3AC00) and ILT at 0x40210 (off 0x3AC10)
[Array]::Copy([BitConverter]::GetBytes([uint64]0x40240), 0, $out, $impOff + 0x200, 8)
[Array]::Copy([BitConverter]::GetBytes([uint64]0x40240), 0, $out, $impOff + 0x210, 8)

# DLL name at 0x40220 (off 0x3AC20)
$dllNameBytes = [Text.Encoding]::ASCII.GetBytes("GhostIddExport.dll`0")
[Array]::Copy($dllNameBytes, 0, $out, $impOff + 0x220, $dllNameBytes.Length)

# Hint/Name at 0x40240 (off 0x3AC40): uint16(0) + "GhostIdd_OnFrame\0"
$fnNameBytes = [Text.Encoding]::ASCII.GetBytes("GhostIdd_OnFrame`0")
[Array]::Copy($fnNameBytes, 0, $out, $impOff + 0x242, $fnNameBytes.Length)

# Helper to append a 40-byte IMAGE_SECTION_HEADER
function Write-SectionHeader([byte[]]$buf, [int]$off, [string]$name, [uint32]$vs, [uint32]$va, [uint32]$rs, [uint32]$rp, [int32]$ch) {
    $nb = [Text.Encoding]::ASCII.GetBytes($name)
    [Array]::Clear($buf, $off, 40)
    [Array]::Copy($nb, 0, $buf, $off, [Math]::Min(8, $nb.Length))
    [Array]::Copy([BitConverter]::GetBytes($vs), 0, $buf, $off + 8, 4)
    [Array]::Copy([BitConverter]::GetBytes($va), 0, $buf, $off + 12, 4)
    [Array]::Copy([BitConverter]::GetBytes($rs), 0, $buf, $off + 16, 4)
    [Array]::Copy([BitConverter]::GetBytes($rp), 0, $buf, $off + 20, 4)
    [Array]::Copy([BitConverter]::GetBytes($ch), 0, $buf, $off + 36, 4)
}

$optSize = [BitConverter]::ToUInt16($out, $pe + 20)
$secTable = $opt + $optSize
Write-SectionHeader $out ($secTable + 5 * 40) ".ghcode" 0x200 0x3F000 0x200 0x3A800 0x60000020
Write-SectionHeader $out ($secTable + 6 * 40) ".ghimp"  0x400 0x40000 0x400 0x3AA00 0xC0000040

# Update NumberOfSections = 7, SizeOfImage = 0x41000, CheckSum = 0, DD[1] Import Dir = (0x40000, 0x190)
[Array]::Copy([BitConverter]::GetBytes([uint16]7),       0, $out, $pe + 6, 2)
[Array]::Copy([BitConverter]::GetBytes([uint32]0x41000), 0, $out, $opt + 56, 4)
[Array]::Copy([BitConverter]::GetBytes([uint32]0),       0, $out, $opt + 64, 4)
[Array]::Copy([BitConverter]::GetBytes([uint32]0x40000), 0, $out, $ddBase + 1*8, 4)
[Array]::Copy([BitConverter]::GetBytes([uint32]0x190),   0, $out, $ddBase + 1*8 + 4, 4)

# Also strip IMAGE_DLLCHARACTERISTICS_GUARD_CF (0x4000) or keep? Keep intact because we only call via IAT [rip+...]!
[IO.File]::WriteAllBytes($dstPath, $out)
Write-Output ("Patched MttVDD.dll written OK: {0} bytes" -f $out.Length)
