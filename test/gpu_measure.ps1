param(
    [Parameter(Mandatory = $true)]
    [string]$Label,
    [int]$Seconds = 15
)

$ErrorActionPreference = 'Continue'
$csvPath = Join-Path $PSScriptRoot 'results.csv'

# Find dwm.exe process IDs
$dwmPids = @(Get-Process -Name dwm -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)

# Sample GPU Engine Utilization
Write-Host "Sampling GPU usage for '$Label' ($Seconds s)..."
$samples = @(Get-Counter '\GPU Engine(*)\Utilization Percentage' -SampleInterval 1 -MaxSamples $Seconds -ErrorAction SilentlyContinue)

if ($samples.Count -eq 0) {
    Write-Error "Failed to collect any GPU Engine counter samples."
    exit 1
}

# Read Dedicated Adapter Memory per LUID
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

# Aggregate per sample per LUID
$allLuids = [System.Collections.Generic.HashSet[string]]::new()
foreach ($l in $dedicatedBytes.Keys) { [void]$allLuids.Add($l) }

$perSampleMaps = @()
foreach ($s in $samples) {
    $map = @{}
    foreach ($c in $s.CounterSamples) {
        if ($c.InstanceName -match 'pid_(\d+)_luid_0x[0-9a-fA-F]+_(0x[0-9a-fA-F]+)_phys_\d+_eng_\d+_engtype_(.+)$') {
            $procId = [int]$matches[1]
            $luid = $matches[2].ToLowerInvariant()
            $eng = $matches[3].ToLowerInvariant()
            [void]$allLuids.Add($luid)
            if (-not $map.ContainsKey($luid)) {
                $map[$luid] = @{ '3d' = 0.0; 'copy' = 0.0; 'dwm3d' = 0.0 }
            }
            $val = [double]$c.CookedValue
            if ($eng -eq '3d') {
                $map[$luid]['3d'] += $val
                if ($dwmPids -contains $procId) {
                    $map[$luid]['dwm3d'] += $val
                }
            } elseif ($eng -eq 'copy') {
                $map[$luid]['copy'] += $val
            }
        }
    }
    foreach ($l in @($map.Keys)) {
        if ($map[$l]['3d'] -gt 100.0) { $map[$l]['3d'] = 100.0 }
        if ($map[$l]['copy'] -gt 100.0) { $map[$l]['copy'] = 100.0 }
        if ($map[$l]['dwm3d'] -gt 100.0) { $map[$l]['dwm3d'] = 100.0 }
    }
    $perSampleMaps += ,$map
}

$n = $perSampleMaps.Count
$agg = @{}
foreach ($l in $allLuids) {
    $sum3d = 0.0
    $sumCopy = 0.0
    $sumDwm = 0.0
    foreach ($m in $perSampleMaps) {
        if ($m.ContainsKey($l)) {
            $sum3d += $m[$l]['3d']
            $sumCopy += $m[$l]['copy']
            $sumDwm += $m[$l]['dwm3d']
        }
    }
    $agg[$l] = [pscustomobject]@{
        Luid    = $l
        Avg3D   = [math]::Round($sum3d / $n, 2)
        AvgCopy = [math]::Round($sumCopy / $n, 2)
        Dwm3D   = [math]::Round($sumDwm / $n, 2)
        DedMB   = if ($dedicatedBytes.ContainsKey($l)) { [math]::Round($dedicatedBytes[$l] / 1MB, 1) } else { 0.0 }
    }
}

# Label LUIDs:
# NVIDIA = largest dedicated usage > 100 MB
$nvidiaLuid = $null
$maxDed = 100.0 * 1MB
foreach ($l in $dedicatedBytes.Keys) {
    if ($dedicatedBytes[$l] -gt $maxDed) {
        $maxDed = $dedicatedBytes[$l]
        $nvidiaLuid = $l
    }
}

# Intel = non-NVIDIA LUID with dwm 3D activity (or highest non-NVIDIA 3D+Copy if dwm is 0)
$intelLuid = $null
$bestDwm = 0.0
foreach ($l in $allLuids) {
    if ($l -eq $nvidiaLuid) { continue }
    if ($agg[$l].Dwm3D -gt $bestDwm) {
        $bestDwm = $agg[$l].Dwm3D
        $intelLuid = $l
    }
}
if (-not $intelLuid) {
    $bestAct = 0.0
    foreach ($l in $allLuids) {
        if ($l -eq $nvidiaLuid) { continue }
        $act = $agg[$l].Avg3D + $agg[$l].AvgCopy
        if ($act -gt $bestAct) {
            $bestAct = $act
            $intelLuid = $l
        }
    }
}

# Query nvidia-smi
$nvLine = ''
$nvOut = & nvidia-smi --query-gpu=pstate,utilization.gpu,power.draw,temperature.gpu --format=csv,noheader 2>&1
if ($LASTEXITCODE -eq 0 -and $nvOut) {
    $nvLine = ($nvOut | Select-Object -First 1).ToString().Trim()
} else {
    $nvLine = "unavailable"
}

$ts = (Get-Date).ToString('yyyy-MM-ddTHH:mm:ss')
$rows = foreach ($l in ($allLuids | Sort-Object)) {
    $name = if ($l -eq $nvidiaLuid) { 'NVIDIA' } elseif ($l -eq $intelLuid) { 'Intel' } else { 'other' }
    [pscustomobject]@{
        Timestamp   = $ts
        Label       = $Label
        Luid        = $l
        Name        = $name
        Avg3D       = $agg[$l].Avg3D
        AvgCopy     = $agg[$l].AvgCopy
        Dwm3D       = $agg[$l].Dwm3D
        DedMB       = $agg[$l].DedMB
        NvidiaState = $nvLine
    }
}

$rows | Sort-Object Name | Format-Table Timestamp, Label, Luid, Name, Avg3D, AvgCopy, Dwm3D, DedMB, NvidiaState -AutoSize
$rows | Select-Object Timestamp, Label, Luid, Name, Avg3D, AvgCopy, Dwm3D, NvidiaState | Export-Csv -Path $csvPath -NoTypeInformation -Append -Encoding UTF8
Write-Host "Appended $($rows.Count) row(s) to $csvPath"
