using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using GhostDisplay.Core.Models;
using WinForms = System.Windows.Forms;

namespace GhostDisplay.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _toggleItem;
    private readonly WinForms.ToolStripMenuItem _statusItem;
    private Icon? _currentIcon;

    public event Action? OpenRequested;
    public event Action? ToggleRequested;
    public event Action? ReclaimRamRequested;
    public event Action? SafeLockRequested;
    public event Action? EmergencyRevertRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        var menu = new WinForms.ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = false,
            BackColor = Color.FromArgb(27, 28, 34),
            ForeColor = Color.FromArgb(244, 244, 248),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            Padding = new WinForms.Padding(4, 6, 4, 6),
            Renderer = new DarkGlassMenuRenderer()
        };

        _statusItem = CreateMenuItem("Ghost Mode · Off", enabled: false);
        _statusItem.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
        _statusItem.ForeColor = Color.FromArgb(148, 163, 184);

        _toggleItem = CreateMenuItem("Turn On Ghost Mode", shortcutHint: "Ctrl+Alt+G");
        var freeRamItem = CreateMenuItem("Free RAM Now");
        var lockItem = CreateMenuItem("Lock PC", shortcutHint: "Ctrl+Alt+L");
        var resetItem = CreateMenuItem("Reset Display", shortcutHint: "Ctrl+Alt+Shift+R");
        var openItem = CreateMenuItem("Open Ghost Display");
        var quitItem = CreateMenuItem("Quit");

        _toggleItem.Click += (_, _) => ToggleRequested?.Invoke();
        freeRamItem.Click += (_, _) => ReclaimRamRequested?.Invoke();
        lockItem.Click += (_, _) => SafeLockRequested?.Invoke();
        resetItem.Click += (_, _) => EmergencyRevertRequested?.Invoke();
        openItem.Click += (_, _) => OpenRequested?.Invoke();
        quitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(freeRamItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(lockItem);
        menu.Items.Add(resetItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(quitItem);

        _currentIcon = CreateIcon(GhostState.Standby);
        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _currentIcon,
            Text = "Ghost Display · Off",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                OpenRequested?.Invoke();
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    private static WinForms.ToolStripMenuItem CreateMenuItem(string text, string? shortcutHint = null, bool enabled = true)
    {
        return new WinForms.ToolStripMenuItem(text)
        {
            Enabled = enabled,
            ShortcutKeyDisplayString = shortcutHint ?? "",
            Padding = new WinForms.Padding(8, 5, 10, 5),
            ForeColor = Color.FromArgb(244, 244, 248)
        };
    }

    public void UpdateState(GhostState state, string subtitle)
    {
        string friendlyState = state switch
        {
            GhostState.Active => "On",
            GhostState.Activating => "Starting...",
            GhostState.Confirming => "Confirm",
            GhostState.PausedBattery => "Paused (Battery)",
            GhostState.PausedGame => "Paused (Game)",
            GhostState.PausedLock => "Paused (Locked)",
            GhostState.DriverMissing => "Setup Needed",
            GhostState.Error => "Needs Attention",
            _ => "Off"
        };

        string tip = $"Ghost Display · {friendlyState}";
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        _statusItem.Text = subtitle.Length > 48 ? subtitle[..48] : subtitle;
        _toggleItem.Text = state is GhostState.Active or GhostState.Confirming
            ? "Turn Off Ghost Mode"
            : "Turn On Ghost Mode";

        var oldIcon = _currentIcon;
        _currentIcon = CreateIcon(state);
        _notifyIcon.Icon = _currentIcon;
        oldIcon?.Dispose();
    }

    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(message))
                return;

            _notifyIcon.BalloonTipTitle = title.Length > 63 ? title[..63] : title;
            _notifyIcon.BalloonTipText = message.Length > 250 ? message[..250] : message;
            _notifyIcon.BalloonTipIcon = isWarning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(5000);
        }
        catch { }
    }

    private static Icon CreateIcon(GhostState state)
    {
        // Render 128x128 master and downscale for crisp anti-aliased tray pixels on any DPI
        using var master = new Bitmap(128, 128, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(master))
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            Color ghostColor = state is GhostState.Active or GhostState.Confirming or GhostState.Activating
                ? Color.FromArgb(255, 255, 255, 255)
                : Color.FromArgb(240, 236, 240, 248);

            using var ghostPath = BuildGhostSilhouettePath(62f, 64f, 66f);

            // Subtle dark outline so the white ghost reads cleanly on both light and dark taskbars
            using (var rimPen = new Pen(Color.FromArgb(140, 14, 17, 26), 6.5f) { LineJoin = LineJoin.Round })
                g.DrawPath(rimPen, ghostPath);

            using (var bodyBrush = new SolidBrush(ghostColor))
                g.FillPath(bodyBrush, ghostPath);

            using (var eyePath = new GraphicsPath())
            {
                AddPill(eyePath, 62f - 15f - 5.5f, 44f, 11f, 17f);
                AddPill(eyePath, 62f + 15f - 5.5f, 44f, 11f, 17f);
                using var eyeBrush = new SolidBrush(Color.FromArgb(255, 19, 23, 35));
                g.FillPath(eyeBrush, eyePath);
            }

            Color? badgeColor = state switch
            {
                GhostState.Active or GhostState.Confirming or GhostState.Activating => Color.FromArgb(255, 10, 132, 255),
                GhostState.PausedBattery or GhostState.PausedGame or GhostState.PausedLock => Color.FromArgb(255, 245, 166, 35),
                GhostState.DriverMissing or GhostState.Error => Color.FromArgb(255, 255, 95, 86),
                _ => null
            };

            if (badgeColor.HasValue)
            {
                using var haloBrush = new SolidBrush(Color.FromArgb(245, 18, 20, 28));
                g.FillEllipse(haloBrush, 80, 80, 42, 42);
                using var dotBrush = new SolidBrush(badgeColor.Value);
                g.FillEllipse(dotBrush, 85, 85, 32, 32);
            }
        }

        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var gs = Graphics.FromImage(bmp))
        {
            gs.SmoothingMode = SmoothingMode.HighQuality;
            gs.InterpolationMode = InterpolationMode.HighQualityBicubic;
            gs.PixelOffsetMode = PixelOffsetMode.HighQuality;
            gs.DrawImage(master, 0, 0, 32, 32);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath BuildGhostSilhouettePath(float cx, float cy, float scale)
    {
        PointF Pt(float nx, float ny) => new(cx + nx * scale, cy + ny * scale);
        var p = new GraphicsPath();
        p.AddBezier(Pt(-0.56f, -0.04f), Pt(-0.56f, -0.56f), Pt(-0.28f, -0.78f), Pt(0f, -0.78f));
        p.AddBezier(Pt(0f, -0.78f), Pt(0.28f, -0.78f), Pt(0.56f, -0.56f), Pt(0.56f, -0.04f));
        p.AddBezier(Pt(0.56f, -0.04f), Pt(0.56f, 0.24f), Pt(0.59f, 0.42f), Pt(0.59f, 0.58f));
        p.AddBezier(Pt(0.59f, 0.58f), Pt(0.59f, 0.76f), Pt(0.40f, 0.74f), Pt(0.30f, 0.56f));
        p.AddBezier(Pt(0.30f, 0.56f), Pt(0.24f, 0.46f), Pt(0.20f, 0.46f), Pt(0.14f, 0.58f));
        p.AddBezier(Pt(0.14f, 0.58f), Pt(0.07f, 0.73f), Pt(-0.07f, 0.73f), Pt(-0.14f, 0.58f));
        p.AddBezier(Pt(-0.14f, 0.58f), Pt(-0.20f, 0.46f), Pt(-0.24f, 0.46f), Pt(-0.30f, 0.56f));
        p.AddBezier(Pt(-0.30f, 0.56f), Pt(-0.40f, 0.74f), Pt(-0.59f, 0.76f), Pt(-0.59f, 0.58f));
        p.AddBezier(Pt(-0.59f, 0.58f), Pt(-0.59f, 0.42f), Pt(-0.56f, 0.24f), Pt(-0.56f, -0.04f));
        p.CloseFigure();
        return p;
    }

    private static void AddPill(GraphicsPath path, float x, float y, float w, float h)
    {
        float d = Math.Min(w, h);
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
    }

    private sealed class DarkGlassMenuRenderer : WinForms.ToolStripProfessionalRenderer
    {
        public DarkGlassMenuRenderer() : base(new DarkGlassColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Color.FromArgb(27, 28, 34));
            e.Graphics.FillRectangle(bg, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Color.FromArgb(52, 56, 68), 1f);
            var r = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            e.Graphics.DrawRectangle(pen, r);
        }

        protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed))
                return;

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            using var path = new GraphicsPath();
            float r = 10f;
            path.AddArc(rect.X, rect.Y, r, r, 180, 90);
            path.AddArc(rect.Right - r, rect.Y, r, r, 270, 90);
            path.AddArc(rect.Right - r, rect.Bottom - r, r, r, 0, 90);
            path.AddArc(rect.X, rect.Bottom - r, r, r, 90, 90);
            path.CloseFigure();

            using var fill = new SolidBrush(e.Item.Pressed
                ? Color.FromArgb(50, 56, 72)
                : Color.FromArgb(42, 46, 59));
            e.Graphics.FillPath(fill, path);
        }

        protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(Color.FromArgb(44, 47, 58), 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled)
                e.TextColor = Color.FromArgb(148, 163, 184);
            else if (e.TextRectangle.X > e.Item.Width / 2)
                e.TextColor = Color.FromArgb(128, 134, 150);
            else
                e.TextColor = Color.FromArgb(244, 244, 248);

            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkGlassColorTable : WinForms.ProfessionalColorTable
    {
        public override Color MenuBorder => Color.FromArgb(52, 56, 68);
        public override Color ToolStripDropDownBackground => Color.FromArgb(27, 28, 34);
        public override Color MenuItemSelected => Color.FromArgb(42, 46, 59);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color SeparatorDark => Color.FromArgb(44, 47, 58);
        public override Color SeparatorLight => Color.Transparent;
    }
}
