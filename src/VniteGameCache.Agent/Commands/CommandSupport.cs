using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static string ResolveDatabasePath(IReadOnlyList<string> args) =>
        ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath();

    private static SqliteConnectionFactory OpenReadOnlyFactory(string databasePath) =>
        new(new DatabaseOptions(databasePath, ReadOnly: true));

    private static SqliteConnectionFactory OpenReadOnlyFactory(IReadOnlyList<string> args) =>
        OpenReadOnlyFactory(ResolveDatabasePath(args));

    private static T ReadLocal<T>(string database, Func<SqliteConnectionFactory, T> read)
    {
        // SQLite may create -wal/-shm even in mode=ro. Only use immutable
        // while a Windows file handle excludes writers and there is no journal.
        using var guard = !File.Exists(database + "-wal") ? File.OpenRead(database) : null;
        if (File.Exists(database + "-journal") ||
            (guard == null ? !File.Exists(database + "-shm") : File.Exists(database + "-wal")))
            throw new IOException("数据库日志状态正在变化，请稍后重试");
        using var wal = guard == null
            ? File.Open(database + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
        using var shm = wal != null
            ? File.Open(database + "-shm", FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
        var factory = OpenReadOnlyFactory(guard == null ? database :
            new Uri(Path.GetFullPath(database)).AbsoluteUri + "?immutable=1");
        return read(factory);
    }

    private static SqliteConnectionFactory OpenFactory(IReadOnlyList<string> args)
    {
        var databasePath = ResolveDatabasePath(args);
        var options = new DatabaseOptions(databasePath);
        var factory = new SqliteConnectionFactory(options);
        new MigrationRunner(factory).Initialize();
        RecoverStaleActiveTasks(factory);
        return factory;
    }

    private static void RecoverStaleActiveTasks(SqliteConnectionFactory factory)
    {
        var staleBeforeUtc = DateTimeOffset.UtcNow - ReadStaleActiveTaskAge();
        var recovered = new TaskRepository(factory).MarkStaleActiveTasksInterrupted(staleBeforeUtc);
        if (recovered > 0)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                event_name = "stale_active_tasks_recovered",
                recovered_count = recovered,
                stale_before_utc = staleBeforeUtc
            }));
        }
    }

    private static TimeSpan ReadStaleActiveTaskAge()
    {
        return int.TryParse(Environment.GetEnvironmentVariable("VGC_STALE_ACTIVE_TASK_MINUTES"), out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromHours(6);
    }

    private static LibraryImportConfig ReadLibraryConfig(IReadOnlyList<string> args)
    {
        var libraryRoot = ReadOption(args, "--library-root");
        var cacheRoot = ReadOption(args, "--cache-root");
        if (string.IsNullOrWhiteSpace(libraryRoot)) throw new ArgumentException("Missing --library-root.");
        if (string.IsNullOrWhiteSpace(cacheRoot)) throw new ArgumentException("Missing --cache-root.");
        var launchModeText = ReadOption(args, "--launch-mode") ?? "Direct";
        if (!Enum.TryParse<LaunchMode>(launchModeText, ignoreCase: false, out var launchMode))
        {
            throw new ArgumentException($"Invalid --launch-mode: {launchModeText}");
        }

        return new LibraryImportConfig(
            [libraryRoot],
            cacheRoot,
            launchMode,
            ReadOption(args, "--mtool-path"),
            int.TryParse(ReadOption(args, "--scan-depth"), out var scanDepth) ? scanDepth : 3);
    }

    private static readonly JsonSerializerOptions SnakeCaseEnumJsonOptions = CreateSnakeCaseEnumJsonOptions();

    private static JsonSerializerOptions CreateSnakeCaseEnumJsonOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return options;
    }

    private static async Task WriteJsonAsync<T>(T result)
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, SnakeCaseEnumJsonOptions));
    }

    private static CacheService CreateCacheService(SqliteConnectionFactory factory, long minimumFreeSpaceBytes)
    {
        var root = Path.Combine(
            VgcSettingsStore.ResolveLogRoot(),
            "robocopy");
        return new CacheService(
            new CacheStore(factory),
            new CopyPlanner(),
            new RobocopyCommandBuilder(root),
            new RobocopyRunner(),
            new CacheVerifier(),
            minimumFreeSpaceBytes);
    }

    private static CacheManagementService CreateCacheManagementService(SqliteConnectionFactory factory, long minimumFreeSpaceBytes) =>
        new(factory, CreateCacheService(factory, minimumFreeSpaceBytes), VgcSettingsStore.LoadRequired().ProtectConfigFiles);

    private static long ReadMinimumFreeSpace()
    {
        var raw = Environment.GetEnvironmentVariable("VGC_MIN_FREE_BYTES");
        if (long.TryParse(raw, out var parsed)) return parsed;
        return VgcSettingsStore.ResolveMinimumFreeSpaceBytes() ?? CachePathSafety.DefaultMinimumFreeSpaceBytes;
    }

    private static long ReadMinimumFreeSpace(IReadOnlyList<string> args) =>
        long.TryParse(ReadOption(args, "--minimum-free-space-bytes"), out var parsed) ? parsed : ReadMinimumFreeSpace();

    private static int ReadQuarantineRetentionDays(IReadOnlyList<string> args)
    {
        if (int.TryParse(ReadOption(args, "--quarantine-retention-days"), out var parsed))
        {
            return Math.Max(0, parsed);
        }

        return Math.Max(0, VgcSettingsStore.LoadRequired().QuarantineRetentionDays ?? 30);
    }

    private static string? ReadOption(IReadOnlyList<string> args, string name)
    {
        for (var index = 0; index < args.Count - 1; index++)
        {
            if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[index + 1];
        }
        return null;
    }

    private static string RequireOption(IReadOnlyList<string> args, string name) =>
        ReadOption(args, name) ?? throw new ArgumentException($"Missing {name}.");

    public static async Task WriteErrorAsync(Guid requestId, string gameId, string code, string message)
    {
        var response = new PrepareLaunchResponse
        {
            RequestId = requestId,
            GameId = gameId,
            Ready = false,
            Error = new ErrorResult
            {
                RequestId = requestId,
                GameId = gameId,
                Code = code,
                Message = message
            }
        };
        await Console.Out.WriteLineAsync(ProtocolJson.Serialize(response));
    }
}
