$ErrorActionPreference = 'Stop'

$logDir = Join-Path $env:LOCALAPPDATA 'GhostDisplay'
$appLog = Join-Path $logDir 'ghost_app.log'
$perfLog = Join-Path $logDir 'mirror_perf.log'

Write-Host "=== Ghost Display Session Verification ==="

if (-not (Test-Path $appLog)) {
    Write-Host "ghost_app.log not found at $appLog"
    exit 1
}

$allLines = Get-Content -LiteralPath $appLog
$lastStartIdx = -1
for ($i = $allLines.Count - 1; $i -ge 0; $i--) {
    if ($allLines[$i] -match 'Starting GhostDisplay') {
        $lastStartIdx = $i
        break
    }
}

if ($lastStartIdx -lt 0) {
    Write-Host "No 'Starting GhostDisplay' line found in ghost_app.log."
    exit 1
}

$sessionLines = $allLines[$lastStartIdx..($allLines.Count - 1)]
Write-Host "Session start line ($($lastStartIdx + 1)):"
Write-Host "  $($sessionLines[0])"

$firstEngageIdx = $sessionLines.Count - 1
for ($i = 0; $i -lt $sessionLines.Count; $i++) {
    if ($sessionLines[$i] -match 'SetDisplayConfig \(activate\)|EnableGhostMode total=') {
        $firstEngageIdx = $i
        break
    }
}

$preEngageLines = $sessionLines[0..$firstEngageIdx]
$rebindHits = @($preEngageLines | Where-Object { $_ -match '(?i)rebind|Rebound' })
Write-Host ""
Write-Host ("Startup -> First Engage Rebind lines: {0} ({1})" -f $rebindHits.Count, $(if ($rebindHits.Count -eq 0) { 'PASS - none' } else { 'WARN - found' }))
foreach ($hit in $rebindHits) {
    Write-Host "  $hit"
}

Write-Host ""
Write-Host "AppStartup windowShown:"
$startupLines = @($sessionLines | Where-Object { $_ -match 'AppStartup windowShown=' })
if ($startupLines.Count -eq 0) { Write-Host "  (none recorded)" }
foreach ($l in $startupLines) { Write-Host "  $l" }

Write-Host ""
Write-Host "EnableGhostMode timings:"
$engageLines = @($sessionLines | Where-Object { $_ -match 'EnableGhostMode total=' })
if ($engageLines.Count -eq 0) { Write-Host "  (none recorded)" }
foreach ($l in $engageLines) { Write-Host "  $l" }

Write-Host ""
Write-Host "[GlassCursor] Native probe summary:"
$probeLines = @($sessionLines | Where-Object { $_ -match '\[GlassCursor\] Native probe' })
if ($probeLines.Count -eq 0) { Write-Host "  (none recorded in latest session — ensure Ghost Mode stopped cleanly)" }
foreach ($l in $probeLines) { Write-Host "  $l" }

Write-Host ""
if (-not (Test-Path $perfLog)) {
    Write-Host "mirror_perf.log not found at $perfLog"
} else {
    $perfLines = @(Get-Content -LiteralPath $perfLog)
    $sampleLines = @($perfLines | Where-Object { $_ -match 'iDWM=([\d\.]+)%\s+iTotal=([\d\.]+)%\s+\|\s+dDWM=([\d\.]+)%' })
    Write-Host "mirror_perf.log total samples: $($sampleLines.Count)"
    if ($sampleLines.Count -le 2) {
        Write-Host "  Not enough samples (>2 needed after excluding first 2 warmup rows)."
    } else {
        $steady = $sampleLines[2..($sampleLines.Count - 1)]
        $iDwmVals = New-Object System.Collections.Generic.List[double]
        $iTotVals = New-Object System.Collections.Generic.List[double]
        $dDwmVals = New-Object System.Collections.Generic.List[double]
        foreach ($row in $steady) {
            if ($row -match 'iDWM=([\d\.]+)%\s+iTotal=([\d\.]+)%\s+\|\s+dDWM=([\d\.]+)%') {
                [void]$iDwmVals.Add([double]::Parse($Matches[1], [System.Globalization.CultureInfo]::InvariantCulture))
                [void]$iTotVals.Add([double]::Parse($Matches[2], [System.Globalization.CultureInfo]::InvariantCulture))
                [void]$dDwmVals.Add([double]::Parse($Matches[3], [System.Globalization.CultureInfo]::InvariantCulture))
            }
        }
        $iDwmStat = $iDwmVals | Measure-Object -Average -Maximum
        $iTotStat = $iTotVals | Measure-Object -Average -Maximum
        $dDwmStat = $dDwmVals | Measure-Object -Average -Maximum
        Write-Host ("Steady samples evaluated (excluding first 2): {0}" -f $steady.Count)
        Write-Host ("  iDWM   : avg={0:F2}%  max={1:F2}%" -f $iDwmStat.Average, $iDwmStat.Maximum)
        Write-Host ("  iTotal : avg={0:F2}%  max={1:F2}%" -f $iTotStat.Average, $iTotStat.Maximum)
        Write-Host ("  dDWM   : avg={0:F2}%  max={1:F2}%" -f $dDwmStat.Average, $dDwmStat.Maximum)
    }
}
