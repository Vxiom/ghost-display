using System.Text.Json;
using GhostDisplay.Core.Models;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string AppDataFolder { get; }
    public string SettingsPath { get; }
    public string RestoreStatePath { get; }
    public string WatchdogLogPath { get; }

    public SettingsStore(string? baseFolder = null)
    {
        AppDataFolder = baseFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GhostDisplay");
        Directory.CreateDirectory(AppDataFolder);
        SettingsPath = Path.Combine(AppDataFolder, "settings.json");
        RestoreStatePath = Path.Combine(AppDataFolder, "restore_state.json");
        WatchdogLogPath = Path.Combine(AppDataFolder, "watchdog.log");
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    if (!string.Equals(loaded.GhostModeStyle, "Mirror", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GhostModeStyle = "Mirror";
                        SaveSettings(loaded);
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if file is corrupt
        }
        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        TryWriteAtomic(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));
    }

    public DisplaySnapshot? LoadRestoreSnapshot(string? customPath = null)
    {
        var path = customPath ?? RestoreStatePath;
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<DisplaySnapshot>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void SaveRestoreSnapshot(DisplaySnapshot snapshot)
    {
        TryWriteAtomic(RestoreStatePath, JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    public void MarkGhostInactiveInSnapshot()
    {
        try
        {
            var snap = LoadRestoreSnapshot();
            if (snap == null) return;
            snap.GhostModeActive = false;
            SaveRestoreSnapshot(snap);
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsStore", "Failed to mark snapshot inactive", ex);
        }
    }

    public static void SetStartWithWindows(bool enabled, string exePath)
    {
        const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string valueName = "GhostDisplay";
        using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
        if (key == null) return;

        if (enabled)
        {
            key.SetValue(valueName, $"\"{exePath}\" --minimized");
        }
        else
        {
            key.DeleteValue(valueName, throwOnMissingValue: false);
        }
    }

    private static bool TryWriteAtomic(string path, string content)
    {
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("SettingsStore", $"Failed to save {Path.GetFileName(path)}", ex);
            return false;
        }
        finally
        {
            if (tmp != null)
            {
                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch { }
            }
        }
    }
}
