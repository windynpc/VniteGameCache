using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static (string Code, string Message)? EnsureFreshIndexForPrepareLaunch(
        SqliteConnectionFactory factory,
        GameRecord game,
        CancellationToken cancellationToken)
    {
        var files = new FileEntryRepository(factory).ListByGame(game.GameId);
        var requiresIndex = files.Count == 0;
        if (!requiresIndex && game.CacheStatus == CacheStatus.Ready && game.SourceRevision == game.CacheRevision)
        {
            var directories = new DirectoryFingerprintRepository(factory).ListByGame(game.GameId);
            var probe = new SourceQuickProbe().Probe(game, files, directories);
            requiresIndex = probe.Status is SourceQuickProbeStatus.Changed or SourceQuickProbeStatus.InsufficientBaseline;
            if (probe.Status == SourceQuickProbeStatus.Unavailable)
            {
                return null;
            }
        }

        if (!requiresIndex)
        {
            return null;
        }

        var manifestRoot = Environment.GetEnvironmentVariable("VGC_MANIFEST_ROOT") ??
            IndexingOptions.Default().ManifestRoot;
        var indexingOptions = IndexingOptions.Default() with { ManifestRoot = manifestRoot };
        var service = new IndexingService(
            new IndexingStore(factory),
            new FileSystemScanner(),
            new ManifestBuilder(),
            indexingOptions);
        var result = service.IndexGame(game.GameId, null, cancellationToken);
        return result.Status switch
        {
            ManifestStatus.Complete or ManifestStatus.CompleteWithWarnings => null,
            _ => ("index_failed", result.ErrorMessage ?? $"Indexing failed: {result.Status}")
        };
    }

    private static async Task<int> IndexGameAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        if (string.IsNullOrWhiteSpace(gameId))
        {
            await Console.Error.WriteLineAsync("Missing --game-id.");
            return 10;
        }

        using var lease = RuntimeGameLock.TryAcquire(gameId);
        if (lease == null) return 20;
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        if (int.TryParse(ReadOption(args, "--cancel-after-ms"), out var cancelAfterMs) && cancelAfterMs >= 0)
        {
            cancellation.CancelAfter(cancelAfterMs);
        }

        var databasePath = ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath();
        var options = new DatabaseOptions(databasePath);
        var factory = new SqliteConnectionFactory(options);
        new MigrationRunner(factory).Initialize();
        RecoverStaleActiveTasks(factory);

        var manifestRoot = ReadOption(args, "--manifest-root") ??
            Environment.GetEnvironmentVariable("VGC_MANIFEST_ROOT") ??
            IndexingOptions.Default().ManifestRoot;
        var indexingOptions = IndexingOptions.Default() with { ManifestRoot = manifestRoot };
        var service = new IndexingService(
            new IndexingStore(factory),
            new FileSystemScanner(),
            new ManifestBuilder(),
            indexingOptions);

        var progress = new Progress<IndexingProgress>(value =>
        {
            var json = JsonSerializer.Serialize(new
            {
                event_name = "index_progress",
                phase = value.Phase,
                current_directory = value.CurrentDirectory,
                file_count = value.FileCount,
                directory_count = value.DirectoryCount,
                processed_bytes = value.ProcessedBytes,
                warning_count = value.WarningCount
            });
            Console.Error.WriteLine(json);
        });

        var result = service.IndexGame(gameId, progress, cancellation.Token);
        var resultJsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        resultJsonOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, resultJsonOptions));
        return result.Status switch
        {
            ManifestStatus.Complete or ManifestStatus.CompleteWithWarnings => 0,
            ManifestStatus.Cancelled => 50,
            _ => 20
        };
    }

    private static async Task<int> PrepareCacheCliAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        if (string.IsNullOrWhiteSpace(gameId))
        {
            await Console.Error.WriteLineAsync("Missing --game-id.");
            return 10;
        }

        using var cancellation = new CancellationTokenSource();
        var interactive = args.Any(arg => arg.Equals("--cancel-stdin", StringComparison.OrdinalIgnoreCase));
        using var gameLock = RuntimeGameLock.TryAcquire(gameId);
        if (gameLock is null)
        {
            await Console.Error.WriteLineAsync("Game is already in use.");
            return 20;
        }
        if (interactive)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await Console.In.ReadLineAsync() == Protocol.CancelPreparation) cancellation.Cancel();
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { }
            });
        }
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        if (int.TryParse(ReadOption(args, "--cancel-after-ms"), out var cancelAfterMs) && cancelAfterMs >= 0)
        {
            cancellation.CancelAfter(cancelAfterMs);
        }

        var databasePath = ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath();
        var options = new DatabaseOptions(databasePath);
        var factory = new SqliteConnectionFactory(options);
        new MigrationRunner(factory).Initialize();
        RecoverStaleActiveTasks(factory);

        var forceRefresh = args.Any(arg => arg.Equals("--force-refresh", StringComparison.OrdinalIgnoreCase));
        var verificationText = ReadOption(args, "--verification") ?? "Fast";
        if (!Enum.TryParse<VerificationPolicy>(verificationText, ignoreCase: false, out var verification))
        {
            await Console.Error.WriteLineAsync($"Invalid --verification: {verificationText}");
            return 10;
        }

        var minimumFreeSpace = long.TryParse(ReadOption(args, "--minimum-free-space-bytes"), out var parsedMinimum)
            ? parsedMinimum
            : ReadMinimumFreeSpace();
        var game = new GameRepository(factory).GetById(gameId);
        var archiveSource = game is null ? null : new ArchiveSourceRepository(factory).GetByGameId(game.GameId);
        if (interactive && game is { ManagementIntent: not ManagementIntent.Managed })
        {
            await Console.Error.WriteLineAsync("Game is no longer managed.");
            return 20;
        }
        if (game?.CacheStatus is CacheStatus.Running or CacheStatus.Copying or CacheStatus.Checking or CacheStatus.Verifying)
        {
            await Console.Error.WriteLineAsync("Game cache is already in use.");
            return 20;
        }
        if (game is not null)
        {
            var indexError = archiveSource is null ? EnsureFreshIndexForPrepareLaunch(factory, game, cancellation.Token) : null;
            if (cancellation.IsCancellationRequested) return 50;
            if (indexError is not null)
            {
                await Console.Error.WriteLineAsync(indexError.Value.Message);
                return 20;
            }
        }
        var requestId = Guid.NewGuid();
        var result = game is not null && archiveSource is not null
            ? await ArchiveCachePreparer.PrepareAsync(game, archiveSource, minimumFreeSpace, cancellation.Token, requestId)
            : await CreateCacheService(factory, minimumFreeSpace).PrepareCacheAsync(
                new CacheRequest(requestId, gameId, forceRefresh, verification), cancellation.Token);
        if (game is not null && archiveSource is not null &&
            result.Status is CacheResultStatus.Success or CacheResultStatus.CacheAlreadyReady)
        {
            var now = DateTimeOffset.UtcNow;
            new GameRepository(factory).UpdateCacheState(
                game.GameId,
                CacheStatus.Ready,
                cacheRevision: game.SourceRevision,
                cacheSizeBytes: archiveSource.ExpandedBytes,
                lastCacheRefreshUtc: result.Status == CacheResultStatus.Success ? now : null,
                lastPlayedUtc: null,
                containsPossibleSaveData: null,
                pendingManualSaveBackup: null,
                updatedUtc: now, expectedRevision: game.SourceRevision);
        }
        var resultJsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        resultJsonOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, resultJsonOptions));
        return result.Status switch
        {
            CacheResultStatus.Success or CacheResultStatus.CacheAlreadyReady => 0,
            CacheResultStatus.Cancelled => 50,
            CacheResultStatus.GameNotFound or CacheResultStatus.IndexMissing => 10,
            _ => 20
        };
    }
}
