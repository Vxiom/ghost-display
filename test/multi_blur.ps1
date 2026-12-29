param(
    [int]$X = 50,
    [int]$Y = 50,
    [int]$Seconds = 9
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class DwmBlurMulti {
    [StructLayout(LayoutKind.Sequential)]
    public struct AccentPolicy {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct WindowCompositionAttributeData {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }
    [DllImport("user32.dll")]
    public static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);
}
"@

$forms = @()
for ($i = 0; $i -lt 6; $i++) {
    $f = New-Object System.Windows.Forms.Form
    $f.FormBorderStyle = 'None'
    $f.StartPosition = 'Manual'
    $f.Location = New-Object System.Drawing.Point(($X + $i * 12), ($Y + $i * 10))
    $f.Size = New-Object System.Drawing.Size(650, 450)
    $f.BackColor = [System.Drawing.Color]::FromArgb(255, 20, 40, 80)
    $f.ShowInTaskbar = $false
    $f.Add_Shown({
        param($s, $e)
        $a = New-Object DwmBlurMulti+AccentPolicy
        $a.AccentState = 4
        $a.GradientColor = 0x55223344
        $sz = [Runtime.InteropServices.Marshal]::SizeOf($a)
        $ptr = [Runtime.InteropServices.Marshal]::AllocHGlobal($sz)
        [Runtime.InteropServices.Marshal]::StructureToPtr($a, $ptr, $false)
        $d = New-Object DwmBlurMulti+WindowCompositionAttributeData
        $d.Attribute = 19
        $d.SizeOfData = $sz
        $d.Data = $ptr
        [void][DwmBlurMulti]::SetWindowCompositionAttribute($s.Handle, [ref]$d)
        [Runtime.InteropServices.Marshal]::FreeHGlobal($ptr)
    })
    $f.Show()
    $forms += $f
}

$script:t = 0
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$tm = New-Object System.Windows.Forms.Timer
$tm.Interval = 16
$tm.Add_Tick({
    $script:t++
    for ($i = 0; $i -lt $forms.Count; $i++) {
        $forms[$i].Left = $X + (($script:t * ($i + 3)) % 100)
        $forms[$i].Top = $Y + (($script:t * ($i + 2)) % 95)
    }
    if ($sw.Elapsed.TotalSeconds -ge $Seconds) {
        $tm.Stop()
        foreach ($frm in $forms) { $frm.Close() }
        [System.Windows.Forms.Application]::ExitThread()
    }
})
$tm.Start()
[System.Windows.Forms.Application]::Run()
