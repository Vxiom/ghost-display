using System.Security;
using System.Text.Json;
using Microsoft.Win32;

namespace GhostDisplay.Core.Services;

public static class LockScreenPolicyService
{
    public const string DefaultSubKeyPath = @"SOFTWARE\Policies\Microsoft\Windows\Personalization";
    public const string ValueName = "NoLockScreen";

    public static string DefaultBackupPath =>
        Path.Combine(SecureDesktopMirrorService.CommonFolder, "lock_policy_backup.json");

    public sealed record LockPolicyBackup(bool KeyExisted, bool ValueExisted, int PreviousValue);

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static bool _loggedAccessDenied;

    public static bool EnableSkipLockCurtain(string? backupPathOverride = null) =>
        EnableSkipLockCurtainInRoot(
            Registry.LocalMachine,
            DefaultSubKeyPath,
            backupPathOverride ?? DefaultBackupPath);

    public static bool RestoreIfModified(string? backupPathOverride = null) =>
        RestoreIfModifiedInRoot(
            Registry.LocalMachine,
            DefaultSubKeyPath,
            backupPathOverride ?? DefaultBackupPath);

    public static bool EnableSkipLockCurtainInRoot(RegistryKey root, string subKeyPath, string backupPath)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath) || string.IsNullOrWhiteSpace(backupPath))
            return false;

        lock (Sync)
        {
            try
            {
                if (!File.Exists(backupPath))
                {
                    bool keyExisted = false;
                    bool valueExisted = false;
                    int previousValue = 0;

                    using (var existingKey = root.OpenSubKey(subKeyPath, writable: false))
                    {
                        if (existingKey != null)
                        {
                            keyExisted = true;
                            object? raw = existingKey.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                            if (raw != null)
                            {
                                valueExisted = true;
                                try
                                {
                                    previousValue = Convert.ToInt32(raw);
                                }
                                catch
                                {
                                    previousValue = 0;
                                }
                            }
                        }
                    }

                    string? folder = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(folder))
                        Directory.CreateDirectory(folder);

                    string tmp = backupPath + ".tmp";
                    var backup = new LockPolicyBackup(keyExisted, valueExisted, previousValue);
                    File.WriteAllText(tmp, JsonSerializer.Serialize(backup, JsonOpts));
                    File.Move(tmp, backupPath, overwrite: true);
                }

                using var key = root.CreateSubKey(subKeyPath, writable: true);
                if (key == null)
                    return false;

                key.SetValue(ValueName, 1, RegistryValueKind.DWord);
                AppLogger.Info("LockPolicy", $"Enabled {ValueName}=1 while Ghost Mode lock mirror is active");
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
            {
                if (!_loggedAccessDenied)
                {
                    _loggedAccessDenied = true;
                    AppLogger.Info("LockPolicy", $"Skipping direct {ValueName} write (requires elevation/service): {ex.Message}");
                }
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LockPolicy", $"EnableSkipLockCurtain failed: {ex.Message}");
                return false;
            }
        }
    }

    public static bool RestoreIfModifiedInRoot(RegistryKey root, string subKeyPath, string backupPath)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath) || string.IsNullOrWhiteSpace(backupPath))
            return false;

        lock (Sync)
        {
            if (!File.Exists(backupPath))
                return false;

            try
            {
                LockPolicyBackup? backup = null;
                try
                {
                    backup = JsonSerializer.Deserialize<LockPolicyBackup>(File.ReadAllText(backupPath));
                }
                catch { }

                if (backup != null)
                {
                    using (var key = root.OpenSubKey(subKeyPath, writable: true))
                    {
                        if (key != null)
                        {
                            if (backup.ValueExisted)
                                key.SetValue(ValueName, backup.PreviousValue, RegistryValueKind.DWord);
                            else
                                key.DeleteValue(ValueName, throwOnMissingValue: false);
                        }
                    }

                    if (!backup.KeyExisted)
                    {
                        using var checkKey = root.OpenSubKey(subKeyPath, writable: false);
                        if (checkKey != null && checkKey.ValueCount == 0 && checkKey.SubKeyCount == 0)
                        {
                            checkKey.Close();
                            try { root.DeleteSubKey(subKeyPath, throwOnMissingSubKey: false); } catch { }
                        }
                    }
                }

                try { File.Delete(backupPath); } catch { }
                AppLogger.Info("LockPolicy", $"Restored original {ValueName} lock screen policy state");
                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
            {
                AppLogger.Warn("LockPolicy", $"RestoreIfModified skipped (permissions): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LockPolicy", $"RestoreIfModified failed: {ex.Message}");
                return false;
            }
        }
    }
}
