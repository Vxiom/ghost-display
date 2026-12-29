using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Xml;
using GhostDisplay.Core.Logic;
using GhostDisplay.Core.Models;

namespace GhostDisplay.Core.Services;

public sealed class VddDriverService
{
    public const string DefaultXmlPath = @"C:\VirtualDisplayDriver\vdd_settings.xml";
    public const string DefaultAdapterTxtPath = @"C:\VirtualDisplayDriver\adapter.txt";
    public const string PipeName = "MTTVirtualDisplayPipe";
    public const int MaxVddMonitors = 4;

    public static bool TryWriteAdapterTxt(string? dgpuFriendlyName, string? pathOverride = null)
    {
        if (string.IsNullOrWhiteSpace(dgpuFriendlyName))
            return false;

        try
        {
            string targetPath = string.IsNullOrWhiteSpace(pathOverride) ? DefaultAdapterTxtPath : pathOverride;
            string trimmed = dgpuFriendlyName.Trim();
            string? dir = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return false;

            if (File.Exists(targetPath))
            {
                string existing = File.ReadAllText(targetPath, Encoding.UTF8).Trim();
                if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            File.WriteAllText(targetPath, trimmed, new UTF8Encoding(false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private readonly DxgiService _dxgi;

    public VddDriverService(DxgiService dxgi)
    {
        _dxgi = dxgi;
    }

    public static bool IsPipeAvailable()
    {
        try
        {
            return Directory.GetFiles(@"\\.\pipe\").Any(p =>
                p.EndsWith(PipeName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<VddModeRequirement> BuildRequiredModes(IReadOnlyList<PhysicalMonitorSnapshot> targets)
    {
        var list = new List<VddModeRequirement>();
        var seen = new HashSet<(uint W, uint H, uint Hz)>();

        void AddMode(uint w, uint h, uint rate)
        {
            if (seen.Add((w, h, rate)))
                list.Add(new VddModeRequirement(w, h, rate));
        }

        uint unifiedHz = targets.Count > 1
            ? DisplayLayoutCalculator.ComputeUnifiedVirtualRefreshHz(
                targets.Select(t => DisplayLayoutCalculator.ComputeRoundedRefreshHz(t.RefreshNum, t.RefreshDen)).ToList())
            : 0u;

        foreach (var t in targets)
        {
            if (t.Width == 0 || t.Height == 0) continue;
            uint hz = DisplayLayoutCalculator.ComputeRoundedRefreshHz(t.RefreshNum, t.RefreshDen);
            AddMode(t.Width, t.Height, hz);
            if (unifiedHz > 0 && unifiedHz != hz)
                AddMode(t.Width, t.Height, unifiedHz);

            if ((t.Rotation == 2 || t.Rotation == 4) &&
                t.SignalWidth > 0 && t.SignalHeight > 0 &&
                (t.SignalWidth != t.Width || t.SignalHeight != t.Height))
            {
                AddMode(t.SignalWidth, t.SignalHeight, hz);
                if (unifiedHz > 0 && unifiedHz != hz)
                    AddMode(t.SignalWidth, t.SignalHeight, unifiedHz);
            }
        }

        return list;
    }

    public DriverStatus GetStatus(TopologyInfo? topology = null, bool mirrorAllIgpu = false)
    {
        var (igpu, dgpu) = _dxgi.IdentifyHybridGpus();
        string targetName = dgpu?.Description ?? "";
        bool isHybridGpu = igpu != null && dgpu != null;

        var requiredTargets = topology is { PhysicalSnapshots.Count: > 0 }
            ? DisplayLayoutCalculator.SelectMonitorsToMirror(topology.PhysicalSnapshots, mirrorAllIgpu)
            : Array.Empty<PhysicalMonitorSnapshot>();

        int requiredCount = Math.Clamp(requiredTargets.Count, 1, MaxVddMonitors);
        var requiredModes = BuildRequiredModes(requiredTargets);

        bool xmlExists = File.Exists(DefaultXmlPath);
        string configuredName = "";
        int configuredCount = 0;
        bool hasAllModes = true;

        if (xmlExists)
        {
            try
            {
                var doc = new XmlDocument();
                doc.Load(DefaultXmlPath);
                configuredName = doc.SelectSingleNode("/vdd_settings/gpu/friendlyname")?.InnerText?.Trim() ?? "";
                int.TryParse(doc.SelectSingleNode("/vdd_settings/monitors/count")?.InnerText?.Trim(), out configuredCount);
                hasAllModes = CheckDocumentHasModes(doc, requiredModes);
            }
            catch
            {
                configuredName = "";
                configuredCount = 0;
                hasAllModes = false;
            }
        }
        else
        {
            hasAllModes = false;
        }

        bool pipeUp = IsPipeAvailable();
        bool installed = xmlExists || pipeUp || (topology?.HasVddPath ?? false);
        bool configuredForDgpu = !string.IsNullOrEmpty(targetName) &&
                                 string.Equals(configuredName, targetName, StringComparison.OrdinalIgnoreCase);

        var vddMonitors = topology?.VddMonitors ?? new List<VddMonitorSnapshot>();
        var dgpuLuids = _dxgi.GetDgpuLuids().ToHashSet();
        int igpuBoundCount = dgpu != null && dgpuLuids.Count > 0 && vddMonitors.Count > 0
            ? vddMonitors
                .Where(v => v.SourceAdapterLow != 0 && !dgpuLuids.Contains((v.SourceAdapterLow, v.SourceAdapterHigh)))
                .Select(v => (v.SourceAdapterLow, v.SourceAdapterHigh))
                .Distinct()
                .Count()
            : 0;

        var activeVddGdis = vddMonitors
            .Where(v => v.IsActive && !string.IsNullOrWhiteSpace(v.GdiDeviceName))
            .Select(v => v.GdiDeviceName)
            .ToList();

        string vddGdi = topology?.VddDeviceName ?? activeVddGdis.FirstOrDefault() ?? "";
        bool dxgiAttached = igpuBoundCount == 0 &&
            (activeVddGdis.Count > 0
                ? activeVddGdis.All(g => _dxgi.IsOutputAttachedToDgpu(g))
                : !string.IsNullOrEmpty(vddGdi) && _dxgi.IsOutputAttachedToDgpu(vddGdi));

        var adapterInv = VddAdapterManager.InspectMttAdapters();
        int distinctAdapters = vddMonitors
            .Select(v => (v.SourceAdapterLow, v.SourceAdapterHigh))
            .Distinct()
            .Count();

        return new DriverStatus
        {
            DriverInstalled = installed,
            SettingsXmlExists = xmlExists,
            ConfiguredFriendlyName = configuredName,
            TargetDgpuName = targetName,
            IsHybridGpu = isHybridGpu,
            ConfiguredForDgpu = configuredForDgpu,
            ConfiguredMonitorCount = configuredCount,
            RequiredMonitorCount = requiredCount,
            VddAdapterInstanceCount = adapterInv.InstanceCount,
            DistinctVddAdapterCount = distinctAdapters,
            AvailableVddCount = topology?.AvailableVddCount ?? 0,
            HasAllRequiredModes = hasAllModes,
            ActiveVddCount = topology?.ActiveVddCount ?? (topology?.VddActive == true ? 1 : 0),
            PipeAvailable = pipeUp,
            DxgiAttachedToDgpu = dxgiAttached,
            IgpuBoundVddCount = igpuBoundCount,
            VddGdiDeviceName = vddGdi
        };
    }

    public static string UpdateSettingsXml(
        string xmlContent,
        string dgpuFriendlyName,
        int minMonitorCount = 1,
        IReadOnlyList<VddModeRequirement>? requiredModes = null,
        bool forceExactCount = false)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xmlContent);

        var gpuNode = doc.SelectSingleNode("/vdd_settings/gpu/friendlyname")
            ?? throw new InvalidOperationException("Missing /vdd_settings/gpu/friendlyname element in vdd_settings.xml.");
        gpuNode.InnerText = dgpuFriendlyName;

        int clampedMin = Math.Clamp(minMonitorCount, 1, MaxVddMonitors);
        var countNode = doc.SelectSingleNode("/vdd_settings/monitors/count");
        if (countNode != null)
        {
            int cur = int.TryParse(countNode.InnerText.Trim(), out int parsed) ? parsed : 0;
            countNode.InnerText = (forceExactCount ? clampedMin : Math.Max(cur, clampedMin)).ToString();
        }

        if (requiredModes == null || requiredModes.Count == 0)
        {
            EnsureResolution(doc, "1920", "1080", "30");
            EnsureGlobalRefreshRate(doc, "144");
        }
        else
        {
            foreach (var mode in requiredModes)
            {
                string preferredHz = Math.Max(60u, mode.RefreshHz).ToString();
                EnsureResolution(doc, mode.Width.ToString(), mode.Height.ToString(), preferredHz);
                EnsureGlobalRefreshRate(doc, mode.RefreshHz.ToString());
            }
        }

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var ms = new MemoryStream();
        using (var sw = new StreamWriter(ms, utf8NoBom, leaveOpen: true))
        {
            doc.Save(sw);
        }
        return utf8NoBom.GetString(ms.ToArray());
    }

    public (bool Success, bool Reloaded, string Message) EnsureConfiguredForMonitorsAndReload(
        IReadOnlyList<PhysicalMonitorSnapshot> targets,
        int requiredCount,
        string? dgpuFriendlyName = null)
    {
        if (!File.Exists(DefaultXmlPath))
            return (false, false, $"Virtual Display Driver settings file not found at {DefaultXmlPath}.");

        var (igpu, dgpu) = _dxgi.IdentifyHybridGpus();
        string targetName = !string.IsNullOrWhiteSpace(dgpuFriendlyName)
            ? dgpuFriendlyName
            : dgpu?.Description ?? "";

        if (string.IsNullOrWhiteSpace(targetName))
            return (false, false, "No discrete GPU adapter was detected for VDD configuration.");

        int clampedCount = Math.Clamp(requiredCount, 1, MaxVddMonitors);
        var adapterInv = VddAdapterManager.InspectMttAdapters();
        bool isolatedMode = adapterInv.InstanceCount >= clampedCount && clampedCount > 1;
        int targetXmlCount = isolatedMode ? 1 : clampedCount;
        var requiredModes = BuildRequiredModes(targets);

        try
        {
            string existing = File.ReadAllText(DefaultXmlPath, Encoding.UTF8);
            var checkDoc = new XmlDocument();
            checkDoc.LoadXml(existing);

            string curGpu = checkDoc.SelectSingleNode("/vdd_settings/gpu/friendlyname")?.InnerText?.Trim() ?? "";
            int curCount = int.TryParse(checkDoc.SelectSingleNode("/vdd_settings/monitors/count")?.InnerText?.Trim(), out int pc) ? pc : 0;
            bool hasModes = CheckDocumentHasModes(checkDoc, requiredModes);
            bool countMatches = isolatedMode ? (curCount == 1) : (curCount >= clampedCount);

            if (string.Equals(curGpu, targetName, StringComparison.OrdinalIgnoreCase) &&
                countMatches &&
                hasModes)
            {
                TryWriteAdapterTxt(targetName);
                return (true, false, isolatedMode
                    ? $"VDD already configured for {targetName} ({adapterInv.InstanceCount} isolated adapters, 1 monitor each)."
                    : $"VDD already configured for {targetName} ({curCount} monitors).");
            }

            string bakPath = DefaultXmlPath + ".bak";
            if (!File.Exists(bakPath))
                File.Copy(DefaultXmlPath, bakPath, overwrite: false);

            string updated = UpdateSettingsXml(existing, targetName, targetXmlCount, requiredModes, forceExactCount: isolatedMode);
            File.WriteAllText(DefaultXmlPath, updated, new UTF8Encoding(false));
            TryWriteAdapterTxt(targetName);

            bool reloaded = SendReloadCommand();
            return (true, reloaded, reloaded
                ? $"Configured {targetXmlCount} virtual monitor(s) per adapter on {targetName} and reloaded driver."
                : $"Updated vdd_settings.xml for {targetName}.");
        }
        catch (UnauthorizedAccessException)
        {
            string existing = File.ReadAllText(DefaultXmlPath, Encoding.UTF8);
            string updated = UpdateSettingsXml(existing, targetName, targetXmlCount, requiredModes, forceExactCount: isolatedMode);
            var (ok, msg) = ConfigureElevatedWithXmlContent(updated, targetName);
            return (ok, ok, msg);
        }
        catch (Exception ex)
        {
            return (false, false, $"Failed to update VDD settings: {ex.Message}");
        }
    }

    public (bool Success, string Message) LaunchElevatedAdapterSplit(int targetCount)
    {
        int clamped = Math.Clamp(targetCount, 2, MaxVddMonitors);
        string? dgpuName = _dxgi.IdentifyHybridGpus().Dgpu?.Description;
        if (GhostDisplay.Core.Native.Win32Native.IsCurrentProcessElevated())
            return VddAdapterManager.SplitIntoIsolatedInstancesElevated(clamped, dgpuName);

        return LaunchElevatedSelfAction(
            $"--split-vdd {clamped}",
            "Elevation prompt was canceled or adapter split failed.");
    }

    public (bool Success, string Message) LaunchElevatedAdapterUnsplit(int monitorCount = 1)
    {
        int clamped = Math.Clamp(monitorCount, 1, MaxVddMonitors);
        string? dgpuName = _dxgi.IdentifyHybridGpus().Dgpu?.Description;
        if (GhostDisplay.Core.Native.Win32Native.IsCurrentProcessElevated())
            return VddAdapterManager.RemoveExtraInstancesElevated(clamped, dgpuName);

        return LaunchElevatedSelfAction(
            $"--unsplit-vdd {clamped}",
            "Elevation prompt was canceled or adapter merge failed.");
    }

    public (bool Success, string Message) RebindAdaptersToDgpu(string? dgpuFriendlyName = null)
    {
        string targetName = !string.IsNullOrWhiteSpace(dgpuFriendlyName)
            ? dgpuFriendlyName
            : _dxgi.IdentifyHybridGpus().Dgpu?.Description ?? "";

        if (GhostDisplay.Core.Native.Win32Native.IsCurrentProcessElevated())
            return VddAdapterManager.RestartAllMttAdaptersElevated(targetName);

        return LaunchElevatedSelfAction(
            "--rebind-vdd",
            "Elevation prompt was canceled or virtual adapter rebind failed.");
    }

    private static (bool Success, string Message) LaunchElevatedSelfAction(string actionArgs, string fallbackError)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "Could not locate application executable for elevated action.");

        string resultFile = Path.Combine(Path.GetTempPath(), $"gd_vdd_res_{Guid.NewGuid():N}.txt");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{actionArgs} --result-file \"{resultFile}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return (false, fallbackError);

            proc.WaitForExit(35000);
            string msg = File.Exists(resultFile) ? File.ReadAllText(resultFile, Encoding.UTF8).Trim() : "";
            bool ok = proc.HasExited && proc.ExitCode == 0;
            return (ok, string.IsNullOrEmpty(msg) ? (ok ? "Completed." : fallbackError) : msg);
        }
        catch (Exception ex)
        {
            return (false, $"Elevated action canceled or failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(resultFile)) File.Delete(resultFile);
            }
            catch { }
        }
    }

    public (bool Success, string Message) ConfigureForDgpuAndReload(
        string? dgpuFriendlyName = null,
        IReadOnlyList<PhysicalMonitorSnapshot>? targets = null,
        int minMonitorCount = 1)
    {
        var (ok, _, msg) = EnsureConfiguredForMonitorsAndReload(
            targets ?? Array.Empty<PhysicalMonitorSnapshot>(),
            minMonitorCount,
            dgpuFriendlyName);
        return (ok, msg);
    }

    public static bool SendReloadCommand()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            pipe.Connect(2500);
            var utf8NoBom = new UTF8Encoding(false);
            using var writer = new StreamWriter(pipe, utf8NoBom);
            writer.AutoFlush = true;
            writer.Write("RELOAD_DRIVER");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (bool Success, string Message) ConfigureElevatedWithXmlContent(string updatedXml, string targetName)
    {
        string tempXml = Path.Combine(Path.GetTempPath(), $"vdd_settings_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, updatedXml, new UTF8Encoding(false));
            string escSrc = tempXml.Replace("'", "''");
            string escDst = DefaultXmlPath.Replace("'", "''");
            string script = $@"
$dst = '{escDst}';
$bak = $dst + '.bak';
if (-not (Test-Path $bak)) {{ Copy-Item -LiteralPath $dst -Destination $bak -Force }};
Copy-Item -LiteralPath '{escSrc}' -Destination $dst -Force;";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(15000);
            if (proc is { ExitCode: 0 })
            {
                SendReloadCommand();
                return (true, $"Configured VDD for {targetName} (elevated) and reloaded driver.");
            }
            return (false, "Elevation prompt was canceled or failed.");
        }
        catch (Exception ex)
        {
            return (false, $"Elevated configuration canceled: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempXml)) File.Delete(tempXml);
            }
            catch { }
        }
    }

    private static bool CheckDocumentHasModes(XmlDocument doc, IReadOnlyList<VddModeRequirement> requiredModes)
    {
        if (requiredModes.Count == 0) return true;

        var globalRates = new HashSet<uint>();
        var globalNodes = doc.SelectNodes("/vdd_settings/global/g_refresh_rate");
        if (globalNodes != null)
        {
            foreach (XmlNode g in globalNodes)
            {
                if (uint.TryParse(g.InnerText.Trim(), out uint hz))
                    globalRates.Add(hz);
            }
        }

        var resolutions = new Dictionary<(uint W, uint H), HashSet<uint>>();
        var resNodes = doc.SelectNodes("/vdd_settings/resolutions/resolution");
        if (resNodes != null)
        {
            foreach (XmlNode r in resNodes)
            {
                if (uint.TryParse(r["width"]?.InnerText.Trim(), out uint w) &&
                    uint.TryParse(r["height"]?.InnerText.Trim(), out uint h))
                {
                    if (!resolutions.TryGetValue((w, h), out var rates))
                    {
                        rates = new HashSet<uint>();
                        resolutions[(w, h)] = rates;
                    }
                    if (uint.TryParse(r["refresh_rate"]?.InnerText.Trim(), out uint rHz))
                        rates.Add(rHz);
                }
            }
        }

        foreach (var req in requiredModes)
        {
            if (!resolutions.TryGetValue((req.Width, req.Height), out var resRates))
                return false;
            if (!globalRates.Contains(req.RefreshHz) && !resRates.Contains(req.RefreshHz))
                return false;
        }

        return true;
    }

    private static void EnsureResolution(XmlDocument doc, string w, string h, string preferredHz)
    {
        var resolutions = doc.SelectSingleNode("/vdd_settings/resolutions");
        if (resolutions == null) return;

        bool hasHighPref = uint.TryParse(preferredHz, out uint prefVal) && prefVal >= 60;
        foreach (XmlNode r in resolutions.SelectNodes("resolution")!)
        {
            if (r["width"]?.InnerText.Trim() == w && r["height"]?.InnerText.Trim() == h)
            {
                if (hasHighPref)
                {
                    var rateNode = r["refresh_rate"];
                    if (rateNode != null &&
                        uint.TryParse(rateNode.InnerText.Trim(), out uint existingHz) &&
                        existingHz <= 30)
                    {
                        rateNode.InnerText = preferredHz;
                    }
                }
                return;
            }
        }

        var resEl = doc.CreateElement("resolution");
        var wEl = doc.CreateElement("width"); wEl.InnerText = w;
        var hEl = doc.CreateElement("height"); hEl.InnerText = h;
        var rEl = doc.CreateElement("refresh_rate"); rEl.InnerText = preferredHz;
        resEl.AppendChild(wEl);
        resEl.AppendChild(hEl);
        resEl.AppendChild(rEl);
        resolutions.AppendChild(resEl);
    }

    private static void EnsureGlobalRefreshRate(XmlDocument doc, string hz)
    {
        var global = doc.SelectSingleNode("/vdd_settings/global");
        if (global == null) return;

        foreach (XmlNode g in global.SelectNodes("g_refresh_rate")!)
        {
            if (g.InnerText.Trim() == hz) return;
        }

        var el = doc.CreateElement("g_refresh_rate");
        el.InnerText = hz;
        global.AppendChild(el);
    }
}
