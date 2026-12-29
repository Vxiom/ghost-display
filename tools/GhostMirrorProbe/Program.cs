using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using GhostDisplay.Core.Services;

namespace GhostMirrorProbe;

internal static class Program
{
    private const string DefaultCsvPath = @"d:\My dream app\ghost-display\test\mirror_probe.csv";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--check-init", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            try
            {
                var info = MirrorEngine.CheckInit();
                Console.WriteLine(JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"CHECK_INIT_ERROR: {ex}");
                return 1;
            }
        }

        int durationSec = 45;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--duration", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out int parsed))
            {
                durationSec = parsed;
            }
        }

        var store = new SettingsStore();
        var topology = new DisplayTopologyService(store);
        var topo = topology.InspectTopology();

        if (!topo.VddActive || !topo.VddIsPrimary || topo.PhysicalPrimaryBounds.IsEmpty)
        {
            MessageBox.Show(
                "Please engage Ghost Mode in Ghost Display first (and toggle Window Shepherd & Mouse Fence OFF for this test), then run Test Mirror Mode again.",
                "Ghost Mirror Probe",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 1;
        }

        if (Process.GetProcessesByName("GhostDisplay.App").Length > 0)
        {
            var settings = store.LoadSettings();
            if (settings.EnableMouseFence || settings.EnableWindowShepherd)
            {
                MessageBox.Show(
                    "Window Shepherd and/or Mouse Fence are still turned ON in Ghost Display.\n\nPlease turn BOTH Window Shepherd OFF and Mouse Fence OFF in Ghost Display first so they don't push windows or your mouse off the RTX screen during the mirror test, then double-click Test Mirror Mode again.",
                    "Ghost Mirror Probe",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return 1;
            }
        }

        using var engine = new MirrorEngine(topo, DefaultCsvPath, durationSec);
        engine.Run();
        return 0;
    }
}
