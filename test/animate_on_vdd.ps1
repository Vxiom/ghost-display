param(
    [int]$X = 3286,
    [int]$Y = 0,
    [int]$Width = 800,
    [int]$Height = 600,
    [int]$DurationSeconds = 20
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$form = New-Object System.Windows.Forms.Form
$form.Text = "GhostDisplayRoutingProbe"
$form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$form.Location = New-Object System.Drawing.Point($X, $Y)
$form.Size = New-Object System.Drawing.Size($Width, $Height)
$form.TopMost = $false
$form.ShowInTaskbar = $false

$prop = $form.GetType().GetProperty("DoubleBuffered", [System.Reflection.BindingFlags]::Instance -bor [System.Reflection.BindingFlags]::NonPublic)
$prop.SetValue($form, $true, $null)

$script:tick = 0
$sw = [System.Diagnostics.Stopwatch]::StartNew()

$form.Add_Paint({
    param($sender, $e)
    $g = $e.Graphics
    $w = $sender.ClientSize.Width
    $h = $sender.ClientSize.Height
    $c1 = [System.Drawing.Color]::FromArgb(255, (($script:tick * 3) % 255), 40, 140)
    $c2 = [System.Drawing.Color]::FromArgb(255, 20, (($script:tick * 5) % 255), 220)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(0, 0)),
        (New-Object System.Drawing.Point($w, $h)),
        $c1, $c2
    )
    $g.FillRectangle($brush, 0, 0, $w, $h)
    $brush.Dispose()
    $boxX = ($script:tick * 11) % [Math]::Max(1, ($w - 120))
    $boxY = ($script:tick * 7) % [Math]::Max(1, ($h - 120))
    $g.FillRectangle([System.Drawing.Brushes]::White, $boxX, $boxY, 120, 120)
})

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 16
$timer.Add_Tick({
    $script:tick++
    $form.Invalidate()
    if ($sw.Elapsed.TotalSeconds -ge $DurationSeconds) {
        $timer.Stop()
        $form.Close()
    }
})
$timer.Start()

[System.Windows.Forms.Application]::Run($form)
