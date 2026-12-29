param(
    [Parameter(Mandatory = $true)]
    [string]$Tag,
    [Parameter(Mandatory = $true)]
    [int]$X,
    [Parameter(Mandatory = $true)]
    [int]$Y
)

$ErrorActionPreference = 'Continue'
$csvPath = Join-Path $PSScriptRoot 'results.csv'
$blurScript = Join-Path $PSScriptRoot 'multi_blur.ps1'

$dwmProc = Get-Process -Name dwm -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $dwmProc) {
    Write-Error "dwm.exe process not found."
    exit 1
}
$dwmPid = $dwmProc.Id

Write-Host "Starting 6x Acrylic blur probe '$Tag' at ($X, $Y)..."
$p = Start-Process powershell -ArgumentList "-ExecutionPolicy Bypass -File `"$blurScript`" -X $X -Y $Y -Seconds 10" -PassThru
Start-Sleep -Seconds 2

$samples = @(Get-Counter "\GPU Engine(pid_${dwmPid}_*)\Utilization Percentage" -SampleInterval 1 -MaxSamples 5 -ErrorAction SilentlyContinue)

if (-not $p.HasExited) {
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
}

# Resolve LUIDs (prefer known, fallback to Dedicated Usage if changed)
$dedicatedBytes = @{}
$memSamples = Get-Counter '\GPU Adapter Memory(*)\Dedicated Usage' -ErrorAction SilentlyContinue
if ($memSamples) {
    foreach ($c in $memSamples.CounterSamples) {
        if ($c.InstanceName -match 'luid_0x[0-9a-fA-F]+_(0x[0-9a-fA-F]+)_phys_\d+') {
            $luid = $matches[1].ToLowerInvariant()
            $val = [double]$c.CookedValue
            if (-not $dedicatedBytes.ContainsKey($luid) -or $val -gt $dedicatedBytes[$luid]) {
                $dedicatedBytes[$luid] = $val
            }
        }
    }
}

$allLuids = [System.Collections.Generic.HashSet[string]]::new()
$perSample = @()
foreach ($s in $samples) {
    $map = @{}
    foreach ($c in $s.CounterSamples) {
        if ($c.InstanceName -match 'luid_0x[0-9a-fA-F]+_(0x[0-9a-fA-F]+)_phys_\d+_eng_\d+_engtype_(.*)$') {
            $luid = $matches[1].ToLowerInvariant()
            $eng = $matches[2].ToLowerInvariant()
            [void]$allLuids.Add($luid)
            if (-not $map.ContainsKey($luid)) {
                $map[$luid] = @{ '3d' = 0.0; 'copy' = 0.0 }
            }
            $val = [double]$c.CookedValue
            if ($eng -eq '3d') {
                $map[$luid]['3d'] += $val
            } elseif ($eng -eq 'copy') {
                $map[$luid]['copy'] += $val
            }
        }
    }
    foreach ($l in @($map.Keys)) {
        if ($map[$l]['3d'] -gt 100.0) { $map[$l]['3d'] = 100.0 }
        if ($map[$l]['copy'] -gt 100.0) { $map[$l]['copy'] = 100.0 }
    }
    $perSample += ,$map
}

$n = [Math]::Max(1, $perSample.Count)
$stats = @{}
foreach ($l in $allLuids) {
    $sum3d = 0.0
    $sumCopy = 0.0
    foreach ($m in $perSample) {
        if ($m.ContainsKey($l)) {
            $sum3d += $m[$l]['3d']
            $sumCopy += $m[$l]['copy']
        }
    }
    $stats[$l] = @{
        '3d'   = [math]::Round($sum3d / $n, 4)
        'copy' = [math]::Round($sumCopy / $n, 4)
    }
}

# Identify Intel and NVIDIA LUIDs
$intelLuid = if ($allLuids.Contains('0x00012886')) { '0x00012886' } else { $null }
$nvidiaLuid = if ($allLuids.Contains('0x00012cd1')) { '0x00012cd1' } else { $null }

if (-not $nvidiaLuid) {
    $maxDed = 100.0 * 1MB
    foreach ($l in $dedicatedBytes.Keys) {
        if ($dedicatedBytes[$l] -gt $maxDed) {
            $maxDed = $dedicatedBytes[$l]
            $nvidiaLuid = $l
        }
    }
}
if (-not $intelLuid) {
    # Non-NVIDIA, non-Microsoft Basic Render Driver (small/no dedicated VRAM and active)
    $best = -1.0
    foreach ($l in $allLuids) {
        if ($l -eq $nvidiaLuid) { continue }
        $ded = if ($dedicatedBytes.ContainsKey($l)) { $dedicatedBytes[$l] } else { 0.0 }
        if ($ded -gt 0 -and $stats[$l]['3d'] -gt $best) {
            $best = $stats[$l]['3d']
            $intelLuid = $l
        }
    }
    if (-not $intelLuid) {
        foreach ($l in $allLuids) {
            if ($l -eq $nvidiaLuid) { continue }
            if ($stats[$l]['3d'] -gt $best) {
                $best = $stats[$l]['3d']
                $intelLuid = $l
            }
        }
    }
}

$nvLine = ''
$nvOut = & nvidia-smi --query-gpu=pstate,utilization.gpu,power.draw,temperature.gpu --format=csv,noheader 2>&1
if ($LASTEXITCODE -eq 0 -and $nvOut) {
    $nvLine = ($nvOut | Select-Object -First 1).ToString().Trim()
} else {
    $nvLine = 'unavailable'
}

$ts = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
$rows = foreach ($l in ($allLuids | Sort-Object)) {
    $name = if ($l -eq $nvidiaLuid) { 'NVIDIA' } elseif ($l -eq $intelLuid) { 'Intel' } else { 'other' }
    [pscustomobject]@{
        Timestamp   = $ts
        Label       = $Tag
        Luid        = $l
        Name        = $name
        Avg3D       = $stats[$l]['3d']
        AvgCopy     = $stats[$l]['copy']
        Dwm3D       = $stats[$l]['3d']
        NvidiaState = $nvLine
    }
}

Write-Host "=== $Tag ($nvLine) ==="
$rows | Sort-Object Name | Format-Table Timestamp, Label, Luid, Name, Dwm3D, AvgCopy, NvidiaState -AutoSize
$rows | Select-Object Timestamp, Label, Luid, Name, Avg3D, AvgCopy, Dwm3D, NvidiaState | Export-Csv -Path $csvPath -NoTypeInformation -Append -Encoding UTF8
Write-Host "Appended $($rows.Count) row(s) to $csvPath"
