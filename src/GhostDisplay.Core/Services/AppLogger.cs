using GhostDisplay.Core.Logic;

namespace GhostDisplay.Core.Services;

public static class AppLogger
{
    private static readonly object Sync = new();
    private static string _logPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostDisplay",
        "ghost_app.log");
    private static string _archivePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostDisplay",
        "ghost_app_prev.log");

    public static string LogPath
    {
        get { lock (Sync) return _logPath; }
    }

    public static string ArchivePath
    {
        get { lock (Sync) return _archivePath; }
    }

    public static void Initialize(string appDataFolder)
    {
        if (string.IsNullOrWhiteSpace(appDataFolder))
            return;

        try
        {
            Directory.CreateDirectory(appDataFolder);
            lock (Sync)
            {
                _logPath = Path.Combine(appDataFolder, "ghost_app.log");
                _archivePath = Path.Combine(appDataFolder, "ghost_app_prev.log");
            }
        }
        catch { }
    }

    public static void Info(string area, string message) => Write("INFO", area, message, null);

    public static void Warn(string area, string message, Exception? ex = null) => Write("WARN", area, message, ex);

    public static void Error(string area, string message, Exception? ex = null) => Write("ERROR", area, message, ex);

    public static void WriteToPath(
        string logPath,
        string archivePath,
        string level,
        string area,
        string message,
        Exception? ex = null,
        long maxBytes = RollingLogWriter.DefaultMaxBytes)
    {
        try
        {
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string line = FormatLine(level, area, message, ex);
            lock (Sync)
            {
                RollingLogWriter.AppendWithCap(logPath, archivePath, line, maxBytes);
            }
        }
        catch { }
    }

    private static void Write(string level, string area, string message, Exception? ex)
    {
        try
        {
            string line = FormatLine(level, area, message, ex);
            lock (Sync)
            {
                string? dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                RollingLogWriter.AppendWithCap(_logPath, _archivePath, line, RollingLogWriter.DefaultMaxBytes);
            }
        }
        catch { }
    }

    private static string FormatLine(string level, string area, string message, Exception? ex)
    {
        string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        if (ex == null)
            return $"[{ts}] [{level}] [{area}] {message}{Environment.NewLine}";

        string firstFrame = "";
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            firstFrame = ex.StackTrace
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim() ?? "";
        }

        string stackPart = string.IsNullOrEmpty(firstFrame) ? "" : $" @ {firstFrame}";
        return $"[{ts}] [{level}] [{area}] {message} :: {ex.GetType().Name}: {ex.Message}{stackPart}{Environment.NewLine}";
    }
}
