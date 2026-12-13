namespace VniteGameCache.Contracts;

public static class VgcPaths
{
    public static string DataRoot
    {
        get
        {
            var overrideRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
            if (!string.IsNullOrWhiteSpace(overrideRoot))
            {
                return Path.GetFullPath(overrideRoot.Trim());
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VniteGameCache");
        }
    }

    public static string ConfigRoot => Path.Combine(DataRoot, "config");
    public static string SettingsPath => Path.Combine(ConfigRoot, "settings.json");
    public static string DataDirectory => Path.Combine(DataRoot, "data");
    public static string DatabasePath => Path.Combine(DataDirectory, "vnite-game-cache.db");
    public static string LogsRoot => Path.Combine(DataRoot, "logs");
    public static string PluginLogsRoot => Path.Combine(DataRoot, "plugin");
    public static string ManifestsRoot => Path.Combine(DataRoot, "manifests");
    public static string CommandsRoot => Path.Combine(DataRoot, "commands");
    public static string DiagnosticsRoot => Path.Combine(DataRoot, "diagnostics");
    public static string SavesRoot => Path.Combine(DataRoot, "saves");
    public static string CoversRoot => Path.Combine(DataRoot, "preparation-covers");
    public static string MToolLinksRoot => Path.Combine(DataRoot, "mtool-links");
    public static string TranslationAssetsRoot => Path.Combine(DataRoot, "translation-assets");
    public static string SaveRadarRoot => Path.Combine(DataRoot, "save-radar");
    public static string StateBackupsRoot => Path.Combine(DataRoot, "backups", "state");
    public static string DatabaseBackupsRoot => Path.Combine(DataRoot, "backups", "database");
}
