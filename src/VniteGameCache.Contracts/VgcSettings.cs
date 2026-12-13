using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace VniteGameCache.Contracts;

public sealed record VgcSettings
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("database_path")]
    public string? DatabasePath { get; init; }

    [JsonPropertyName("default_cache_root")]
    public string? DefaultCacheRoot { get; init; }

    [JsonPropertyName("default_save_backup_root")]
    public string? DefaultSaveBackupRoot { get; init; }

    [JsonPropertyName("minimum_free_space_bytes")]
    public long? MinimumFreeSpaceBytes { get; init; }

    [JsonPropertyName("cache_max_total_bytes")]
    public long? CacheMaxTotalBytes { get; init; }

    [JsonPropertyName("quarantine_retention_days")]
    public int? QuarantineRetentionDays { get; init; }

    [JsonPropertyName("protect_config_files")]
    public bool ProtectConfigFiles { get; init; }

    [JsonPropertyName("log_root")]
    public string? LogRoot { get; init; }

    [JsonPropertyName("commands_root")]
    public string? CommandsRoot { get; init; }

    [JsonPropertyName("default_launch_mode")]
    public string? DefaultLaunchMode { get; init; }

    [JsonPropertyName("default_launch_policy")]
    public string? DefaultLaunchPolicy { get; init; }

    [JsonPropertyName("mtool_executable_path")]
    public string? MToolExecutablePath { get; init; }

    [JsonPropertyName("updated_utc")]
    public DateTimeOffset? UpdatedUtc { get; init; }
}

public enum VgcSettingsHealthStatus
{
    Healthy,
    Missing,
    InvalidJson,
    Unreadable,
    UnsupportedSchema
}

public enum VgcLaunchMode
{
    Direct,
    TranslationPreferred,
    MTool
}

public sealed record VgcSettingsLoadResult(
    VgcSettings Settings,
    string SettingsPath,
    VgcSettingsHealthStatus Status,
    string? ErrorMessage)
{
    public bool IsHealthy => Status == VgcSettingsHealthStatus.Healthy;
}

public sealed class VgcSettingsException(string code, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public static class VgcSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string DefaultSettingsPath =>
        VgcPaths.SettingsPath;

    public static string LocalAppDataRoot =>
        VgcPaths.DataRoot;

    public static VgcSettings Load() => LoadWithDiagnostics().Settings;

    public static VgcSettings LoadRequired()
    {
        var result = LoadWithDiagnostics();
        return result.Status switch
        {
            VgcSettingsHealthStatus.Healthy or VgcSettingsHealthStatus.Missing => result.Settings,
            _ => throw new VgcSettingsException(
                "settings_unhealthy",
                $"Shared settings are not usable ({result.Status}): {result.SettingsPath}. {result.ErrorMessage}".Trim())
        };
    }

    public static VgcSettingsLoadResult LoadWithDiagnostics()
    {
        var path = ResolveSettingsPath();

        if (!File.Exists(path))
        {
            return new VgcSettingsLoadResult(new VgcSettings(), path, VgcSettingsHealthStatus.Missing, "Settings file does not exist.");
        }

        try
        {
            var settings = JsonSerializer.Deserialize<VgcSettings>(File.ReadAllText(path), JsonOptions);
            if (settings is null)
            {
                return new VgcSettingsLoadResult(new VgcSettings(), path, VgcSettingsHealthStatus.InvalidJson, "Settings document is empty.");
            }

            if (settings.SchemaVersion != 1)
            {
                return new VgcSettingsLoadResult(settings, path, VgcSettingsHealthStatus.UnsupportedSchema, $"Unsupported settings schema: {settings.SchemaVersion}.");
            }

            return new VgcSettingsLoadResult(settings, path, VgcSettingsHealthStatus.Healthy, null);
        }
        catch (JsonException error)
        {
            return new VgcSettingsLoadResult(new VgcSettings(), path, VgcSettingsHealthStatus.InvalidJson, error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new VgcSettingsLoadResult(new VgcSettings(), path, VgcSettingsHealthStatus.Unreadable, error.Message);
        }
    }

    public static string ResolveDatabasePath()
    {
        var envPath = Environment.GetEnvironmentVariable("VGC_DB_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return envPath;
        }

        var configuredPath = LoadRequired().DatabasePath;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath;
        }

        return Path.Combine(LocalAppDataRoot, "data", "vnite-game-cache.db");
    }

    public static string ResolveLogRoot()
    {
        var configured = Load().LogRoot;
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(LocalAppDataRoot, "logs")
            : configured;
    }

    public static string ResolveCommandsRoot()
    {
        var configured = Load().CommandsRoot;
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(LocalAppDataRoot, "commands")
            : configured;
    }

    public static string ResolveDefaultSaveBackupRoot(string gameId)
    {
        var configured = LoadRequired().DefaultSaveBackupRoot;
        var root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(LocalAppDataRoot, "saves")
            : configured;
        return Path.Combine(root, gameId);
    }

    public static long? ResolveMinimumFreeSpaceBytes() => LoadRequired().MinimumFreeSpaceBytes;

    public static VgcLaunchMode ParseLaunchMode(string? value)
    {
        return value?.Trim() switch
        {
            nameof(VgcLaunchMode.TranslationPreferred) => VgcLaunchMode.TranslationPreferred,
            nameof(VgcLaunchMode.MTool) => VgcLaunchMode.MTool,
            _ => VgcLaunchMode.Direct
        };
    }

    public static bool TryNormalizeLaunchPolicy(string? value, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = null;
            return true;
        }

        var trimmed = value.Trim();
        if (trimmed.Equals("FastLaunch", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "FastLaunch";
            return true;
        }
        if (trimmed.Equals("OfflineLaunch", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "OfflineLaunch";
            return true;
        }
        if (trimmed.Equals("StrictLaunch", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "StrictLaunch";
            return true;
        }

        normalized = null;
        return false;
    }

    public static string? NormalizeLaunchPolicy(string? value)
    {
        if (!TryNormalizeLaunchPolicy(value, out var normalized))
        {
            throw new ArgumentException($"Unsupported launch policy: {value}", nameof(value));
        }

        return normalized;
    }

    public static void UpdateDefaultLaunchPolicy(string? policy)
    {
        var normalized = NormalizeLaunchPolicy(policy);
        var path = ResolveSettingsPath();
        JsonObject root;
        if (File.Exists(path))
        {
            var node = JsonNode.Parse(File.ReadAllText(path));
            root = node as JsonObject ?? throw new VgcSettingsException("settings_unhealthy", $"Settings root is not a JSON object: {path}");
        }
        else
        {
            root = new JsonObject
            {
                ["schema_version"] = 1
            };
        }

        if (root["schema_version"] is null)
        {
            root["schema_version"] = 1;
        }

        if (normalized is null)
        {
            root.Remove("default_launch_policy");
        }
        else
        {
            root["default_launch_policy"] = normalized;
        }

        root["updated_utc"] = DateTimeOffset.UtcNow.ToString("O");
        AtomicFile.WriteAllText(path, root.ToJsonString(JsonOptions));
    }

    private static string ResolveSettingsPath()
    {
        var path = Environment.GetEnvironmentVariable("VGC_SETTINGS_PATH");
        return string.IsNullOrWhiteSpace(path) ? DefaultSettingsPath : Path.GetFullPath(path);
    }
}
