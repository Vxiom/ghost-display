using System.Diagnostics;
using System.Text;
using GhostDisplay.Core.Logic;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class NotchPixelGlassService
{
    private const string CleanSafetyJson =
        """{"TrialSurface":"","TrialStartedAt":null,"RunningSince":null,"LastAliveAt":null,"Crashes":[],"RevertedFrom":""}""";

    private const string NotchAumid = "KOREINDUSTRIES.NotchPixel_qgfctd1hmk5vm!NotchPixel";

    private const string BorderlessConsentRegPath =
        @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\graphicsCaptureWithoutBorder\KOREINDUSTRIES.NotchPixel_qgfctd1hmk5vm";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _sync = new();

    public string RoamingDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "NotchPixel");

    public string SettingsPath => Path.Combine(RoamingDir, "settings.json");
    public string BackupPath => Path.Combine(RoamingDir, "settings.json.ghostdisplay.orig");
    public string LogPath => Path.Combine(RoamingDir, "notchpixel.log");
    public string RunningMarkerPath => Path.Combine(RoamingDir, "running.marker");
    public string SurfaceSafetyPath => Path.Combine(RoamingDir, "surface-safety.json");
    private static string RestoreTaskbarFlagPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostDisplay",
        "notch_restore_taskbar_every_screen.flag");

    public bool IsConfigured() => File.Exists(SettingsPath);

    public bool IsRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("NotchPixel");
            bool running = procs.Length > 0;
            foreach (var p in procs)
                p.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    public bool HasBorderlessCaptureConsent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(BorderlessConsentRegPath, writable: false);
            return key?.GetValue("Value") is string val &&
                   string.Equals(val, "Allow", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool IsLastStartOnIntel()
    {
        try
        {
            if (!File.Exists(LogPath))
                return false;

            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int maxTailBytes = 32 * 1024;
            if (fs.Length > maxTailBytes)
                fs.Seek(-maxTailBytes, SeekOrigin.End);

            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return NotchPixelGlassMath.IsLastNotchStartOnIntel(sr.ReadToEnd());
        }
        catch
        {
            return false;
        }
    }

    public bool EnsureNormalLiveGlassOnDgpu(bool allowRestartIfRunningOnIgpu, out string summary) =>
        EnsureGlassMode(allowRestartIfRunningOnIgpu, windowCaptureMode: false, out summary);

    public bool EnsureLowGpuGlassForGhostMode(bool allowRestartIfRunningOnIgpu, out string summary) =>
        EnsureGlassMode(allowRestartIfRunningOnIgpu, windowCaptureMode: true, out summary);

    private bool EnsureGlassMode(bool allowRestartIfRunningOnIgpu, bool windowCaptureMode, out string summary)
    {
        summary = "";
        lock (_sync)
        {
            if (!IsConfigured())
                return false;

            bool clearedEnv = false;
            try
            {
                string? envVal = Environment.GetEnvironmentVariable("NOTCHPIXEL_SCREEN_GLASS", EnvironmentVariableTarget.User);
                if (!string.IsNullOrEmpty(envVal))
                {
                    Environment.SetEnvironmentVariable("NOTCHPIXEL_SCREEN_GLASS", null, EnvironmentVariableTarget.User);
                    clearedEnv = true;
                }
            }
            catch { }

            string rawJson;
            try
            {
                rawJson = File.ReadAllText(SettingsPath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("NotchGlass", $"Failed to read NotchPixel settings: {ex.Message}");
                return false;
            }

            var eval = NotchPixelGlassMath.EvaluateSettingsJson(rawJson);
            if (!eval.IsValid)
                return false;

            try
            {
                if (!File.Exists(BackupPath))
                    File.WriteAllText(BackupPath, rawJson, Utf8NoBom);
            }
            catch { }

            var (updatedJson, changed) = windowCaptureMode
                ? NotchPixelGlassMath.ApplyLowGpuGlassJson(rawJson, preferAcrylic: false)
                : NotchPixelGlassMath.ApplyNormalLiveGlassJson(rawJson, suppressMultiScreenTaskbar: true);

            if (!windowCaptureMode && eval.TaskbarEveryScreen)
            {
                try
                {
                    string? flagDir = Path.GetDirectoryName(RestoreTaskbarFlagPath);
                    if (!string.IsNullOrEmpty(flagDir))
                        Directory.CreateDirectory(flagDir);
                    File.WriteAllText(RestoreTaskbarFlagPath, "1", Utf8NoBom);
                }
                catch { }
            }

            if (changed)
            {
                try
                {
                    string tmpPath = SettingsPath + ".tmp";
                    File.WriteAllText(tmpPath, updatedJson, Utf8NoBom);
                    File.Move(tmpPath, SettingsPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("NotchGlass", $"Failed to update NotchPixel settings: {ex.Message}");
                    return false;
                }
            }

            bool running = IsRunning();
            bool onIntel = running && allowRestartIfRunningOnIgpu && IsLastStartOnIntel();
            bool needsRestart = running && (changed || clearedEnv || onIntel);

            if (needsRestart)
            {
                RestartNotchPixelCleanly();
                summary = changed
                    ? (windowCaptureMode
                        ? "Enabled window-capture glass and moved NotchPixel to graphics card"
                        : "Restored normal live glass on graphics card")
                    : "Moved NotchPixel glass to graphics card";
            }
            else if (changed || clearedEnv)
            {
                summary = windowCaptureMode
                    ? "Enabled low-GPU window-capture glass in NotchPixel settings"
                    : "Restored normal live glass in NotchPixel settings";
            }

            if (changed || clearedEnv || needsRestart)
            {
                string modeLabel = windowCaptureMode ? "EnsureLowGpuGlass" : "EnsureNormalLiveGlassOnDgpu";
                AppLogger.Info(
                    "NotchGlass",
                    $"{modeLabel} changed={changed} clearedEnv={clearedEnv} restarted={needsRestart} consent={HasBorderlessCaptureConsent()}");
                return true;
            }

            return false;
        }
    }

    public bool RestoreAfterGhostMode(out string summary)
    {
        summary = "";
        lock (_sync)
        {
            if (!File.Exists(RestoreTaskbarFlagPath))
                return false;

            try { File.Delete(RestoreTaskbarFlagPath); } catch { }

            if (!IsConfigured())
                return false;

            string rawJson;
            try
            {
                rawJson = File.ReadAllText(SettingsPath, Encoding.UTF8);
            }
            catch
            {
                return false;
            }

            var (updatedJson, changed) = NotchPixelGlassMath.RestoreTaskbarEveryScreenJson(rawJson);
            if (changed)
            {
                try
                {
                    string tmpPath = SettingsPath + ".tmp";
                    File.WriteAllText(tmpPath, updatedJson, Utf8NoBom);
                    File.Move(tmpPath, SettingsPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("NotchGlass", $"Failed to restore NotchPixel TaskbarEveryScreen: {ex.Message}");
                    return false;
                }
            }

            bool running = IsRunning();
            if (changed && running)
                RestartNotchPixelCleanly();

            if (changed)
            {
                summary = "Restored NotchPixel multi-screen taskbar setting";
                AppLogger.Info("NotchGlass", $"RestoreAfterGhostMode restored TaskbarEveryScreen=true restarted={running}");
                return true;
            }

            return false;
        }
    }

    private void RestartNotchPixelCleanly()
    {
        var procs = Process.GetProcessesByName("NotchPixel");
        try
        {
            foreach (var p in procs)
            {
                try { p.CloseMainWindow(); } catch { }
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3500)
            {
                if (procs.All(p =>
                    {
                        try { return p.HasExited; }
                        catch { return true; }
                    }))
                {
                    break;
                }
                Thread.Sleep(80);
            }

            foreach (var p in procs)
            {
                try
                {
                    if (!p.HasExited)
                        p.Kill(entireProcessTree: true);
                }
                catch { }
            }

            Thread.Sleep(300);
        }
        finally
        {
            foreach (var p in procs)
                p.Dispose();
        }

        try
        {
            if (File.Exists(RunningMarkerPath))
                File.Delete(RunningMarkerPath);
        }
        catch { }

        try
        {
            File.WriteAllText(SurfaceSafetyPath, CleanSafetyJson, Utf8NoBom);
        }
        catch { }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $@"shell:AppsFolder\{NotchAumid}")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("NotchGlass", $"Failed to relaunch NotchPixel: {ex.Message}");
        }
    }
}
