using System.Security.Cryptography;
using System.Text.Json;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static class AgentProgram
{
    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("save-radar-worker", StringComparison.OrdinalIgnoreCase))
        {
            await SaveRadarWorker.RunAsync(RequireOption(args, "--game-id"),
                ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath());
            return 0;
        }

        if (args.Length > 0 && args[0].Equals("engine-fingerprint", StringComparison.OrdinalIgnoreCase))
        {
            return await EngineFingerprintCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("index-game", StringComparison.OrdinalIgnoreCase))
        {
            return await IndexGameAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("prepare-cache", StringComparison.OrdinalIgnoreCase))
        {
            return await PrepareCacheCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("runtime-state", StringComparison.OrdinalIgnoreCase))
        {
            return await RuntimeStateCliAsync(args);
        }

        if (args.Length > 0 && args[0] is "runtime-sessions" or "runtime-recover")
        {
            return await RuntimeRecoveryCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("library-dry-run", StringComparison.OrdinalIgnoreCase))
        {
            return await LibraryDryRunCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("library-import", StringComparison.OrdinalIgnoreCase))
        {
            return await LibraryImportCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("archive-preview", StringComparison.OrdinalIgnoreCase))
        {
            return await ArchivePreviewCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("archive-import", StringComparison.OrdinalIgnoreCase))
        {
            return await ArchiveImportCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("archive-migration-dry-run", StringComparison.OrdinalIgnoreCase))
        {
            return await ArchiveMigrationDryRunCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("game-upsert", StringComparison.OrdinalIgnoreCase))
        {
            return await GameUpsertCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("game-list", StringComparison.OrdinalIgnoreCase))
        {
            return await GameListCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("game-delete", StringComparison.OrdinalIgnoreCase))
        {
            return await GameDeleteCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("mtool-validate", StringComparison.OrdinalIgnoreCase))
        {
            return await MToolValidateCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("cache-lru-suggest", StringComparison.OrdinalIgnoreCase))
        {
            return await CacheLruSuggestCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("cache-lru-apply", StringComparison.OrdinalIgnoreCase))
        {
            return await CacheLruApplyCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("cache-quick-refresh", StringComparison.OrdinalIgnoreCase))
        {
            return await CacheQuickRefreshCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("cache-clean-rebuild", StringComparison.OrdinalIgnoreCase))
        {
            return await CacheCleanRebuildCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("cache-clear", StringComparison.OrdinalIgnoreCase))
        {
            return await CacheClearCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("quarantine-restore", StringComparison.OrdinalIgnoreCase))
        {
            return await QuarantineRestoreCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("quarantine-clean-expired", StringComparison.OrdinalIgnoreCase))
        {
            return await QuarantineCleanExpiredCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-profile-add", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveProfileAddCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-profile-list", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveProfileListCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-profile-validate", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveProfileValidateCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-backup", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveBackupCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-export", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveExportCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-import", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveImportCliAsync(args);
        }

        if (args.Length > 0 && args[0].Equals("save-restore", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveRestoreCliAsync(args);
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        var input = Console.In;
        var line = await input.ReadLineAsync(cancellation.Token);
        if (string.IsNullOrWhiteSpace(line))
        {
            return 10;
        }

        PrepareLaunchRequest? request;
        try
        {
            request = ProtocolJson.Deserialize<PrepareLaunchRequest>(line);
        }
        catch (Exception error)
        {
            await WriteErrorAsync(Guid.Empty, string.Empty, "invalid_json", error.Message);
            return 10;
        }

        if (request is null)
        {
            await WriteErrorAsync(Guid.Empty, string.Empty, "invalid_request", "Request body is empty");
            return 10;
        }

        // The same private pipe carries one optional cancellation command after the request.
        _ = Task.Run(async () =>
        {
            try
            {
                if (await input.ReadLineAsync() == Protocol.CancelPreparation) cancellation.Cancel();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        });

        TaskRepository? taskRepository = null;
        SqliteConnectionFactory? factory = null;
        try
        {
            var options = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            factory = new SqliteConnectionFactory(options);
            new MigrationRunner(factory).Initialize();
            RecoverStaleActiveTasks(factory);
            taskRepository = new TaskRepository(factory);
        }
        catch (Exception error)
        {
            await WriteErrorAsync(request.RequestId, request.GameId, "database_init_failed", error.Message);
            return 20;
        }

        var validationError = LaunchRequestValidator.Validate(request);
        if (validationError is not null)
        {
            await WriteErrorAsync(request.RequestId, request.GameId, "invalid_request", validationError);
            return 10;
        }

        var taskId = $"prepare-launch-{request.RequestId}";
        try
        {
            var trackedGame = factory is null ? null : new GameRepository(factory).GetById(request.GameId);
            taskRepository?.Create(new TaskRecord
            {
                TaskId = taskId,
                GameId = trackedGame?.GameId,
                TaskType = "PrepareLaunch",
                State = TaskState.Checking,
                StartedUtc = DateTimeOffset.UtcNow,
                RecoveryPayloadJson = ProtocolJson.Serialize(request)
            });
        }
        catch (Exception error)
        {
            await WriteErrorAsync(request.RequestId, request.GameId, "task_record_failed", error.Message);
            return 20;
        }

        if (Environment.GetEnvironmentVariable("VGC_AGENT_SIMULATE_FAILURE") == "1")
        {
            taskRepository?.UpdateState(taskId, TaskState.Failed, "simulated_failure", "Agent simulated failure");
            await WriteErrorAsync(request.RequestId, request.GameId, "simulated_failure", "Agent simulated failure");
            return 21;
        }

        try
        {
            var game = factory is null ? null : new GameRepository(factory).GetById(request.GameId);
            if (game is not null)
            {
                var archiveSource = new ArchiveSourceRepository(factory!).GetByGameId(game.GameId);
                var indexError = archiveSource is null ? EnsureFreshIndexForPrepareLaunch(factory!, game, cancellation.Token) : null;
                if (indexError is not null)
                {
                    taskRepository?.UpdateState(taskId, TaskState.Failed, indexError.Value.Code, indexError.Value.Message);
                    await WriteErrorAsync(request.RequestId, request.GameId, indexError.Value.Code, indexError.Value.Message);
                    return 21;
                }

                var cacheResult = archiveSource is null
                    ? await CreateCacheService(factory!, ReadMinimumFreeSpace()).PrepareCacheAsync(
                        new CacheRequest(request.RequestId, request.GameId), cancellation.Token)
                    : await ArchiveCachePreparer.PrepareAsync(game, archiveSource, ReadMinimumFreeSpace(), cancellation.Token, request.RequestId);
                if (cacheResult.Status is not (CacheResultStatus.Success or CacheResultStatus.CacheAlreadyReady))
                {
                    var errorCode = cacheResult.ErrorCode ?? cacheResult.Status.ToString();
                    var errorMessage = cacheResult.ErrorMessage ?? "Cache prepare failed";
                    var cancelled = cacheResult.Status == CacheResultStatus.Cancelled;
                    taskRepository?.UpdateState(taskId, cancelled ? TaskState.Cancelled : TaskState.Failed, errorCode, errorMessage);
                    await WriteErrorAsync(request.RequestId, request.GameId, errorCode, errorMessage);
                    return cancelled ? 50 : 21;
                }

                var gameRepository = new GameRepository(factory!);
                var latestGame = gameRepository.GetById(game.GameId) ?? game;
                var now = DateTimeOffset.UtcNow;
                gameRepository.Update(latestGame with {
                    CacheStatus = archiveSource is null ? latestGame.CacheStatus : CacheStatus.Ready,
                    CacheSizeBytes = archiveSource is null ? latestGame.CacheSizeBytes : archiveSource.ExpandedBytes,
                    LastCacheRefreshUtc = archiveSource is not null && cacheResult.Status == CacheResultStatus.Success
                        ? now : latestGame.LastCacheRefreshUtc,
                    LastPlayedUtc = now, UpdatedUtc = now
                });

                var cachedResponse = new PrepareLaunchResponse
                {
                    RequestId = request.RequestId,
                    GameId = request.GameId,
                    Ready = true,
                    Message = cacheResult.Status.ToString(),
                    TranslationNotice = cacheResult.TranslationNotice,
                    LaunchExecutablePath = cacheResult.LaunchExecutablePath,
                    LaunchWorkingDirectory = cacheResult.LaunchWorkingDirectory
                };
                taskRepository?.UpdateState(taskId, TaskState.Completed);
                await Console.Out.WriteLineAsync(ProtocolJson.Serialize(cachedResponse));
                return 0;
            }

            var delayMs = RandomNumberGenerator.GetInt32(500, 1501);
            await Task.Delay(delayMs, cancellation.Token);
            var response = new PrepareLaunchResponse
            {
                RequestId = request.RequestId,
                GameId = request.GameId,
                Ready = true,
                Message = $"Ready after {delayMs} ms"
            };
            taskRepository?.UpdateState(taskId, TaskState.Completed);
            await Console.Out.WriteLineAsync(ProtocolJson.Serialize(response));
            return 0;
        }
        catch (OperationCanceledException)
        {
            taskRepository?.UpdateState(taskId, TaskState.Cancelled, "cancelled", "Agent request was cancelled");
            await WriteErrorAsync(request.RequestId, request.GameId, "cancelled", "Agent request was cancelled");
            return 50;
        }
        catch (Exception error)
        {
            taskRepository?.UpdateState(taskId, TaskState.Failed, "unexpected_error", error.Message);
            await WriteErrorAsync(request.RequestId, request.GameId, "unexpected_error", error.Message);
            return 21;
        }
    }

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
        using var gameLock = interactive ? RuntimeGameLock.TryAcquire(gameId) : null;
        if (interactive && gameLock is null)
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
        if (interactive && game?.CacheStatus is CacheStatus.Running or CacheStatus.Copying or CacheStatus.Checking or CacheStatus.Verifying)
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
            new GameRepository(factory).Update(game with {
                CacheStatus = CacheStatus.Ready,
                CacheSizeBytes = archiveSource.ExpandedBytes,
                LastCacheRefreshUtc = DateTimeOffset.UtcNow
            });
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

    private static async Task<int> RuntimeStateCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var stateText = RequireOption(args, "--state");
        if (!Enum.TryParse<CacheStatus>(stateText, ignoreCase: false, out var status) ||
            status is not (CacheStatus.Running or CacheStatus.Ready))
        {
            await Console.Error.WriteLineAsync($"Invalid --state: {stateText}");
            return 10;
        }

        var factory = OpenFactory(args);
        var repository = new GameRepository(factory);
        var game = repository.GetById(gameId);
        if (game is null)
        {
            await WriteJsonAsync(new { status = "game_not_found", game_id = gameId });
            return 10;
        }

        if (ReadOption(args, "--session-id") is { } sessionId)
        {
            if (!Guid.TryParse(sessionId, out _) ||
                !int.TryParse(ReadOption(args, "--wrapper-pid"), out var wrapperPid) || wrapperPid <= 0 ||
                !long.TryParse(ReadOption(args, "--wrapper-started-ticks"), out var startedTicks) ||
                startedTicks <= 0 || startedTicks > DateTimeOffset.MaxValue.Ticks)
            {
                await Console.Error.WriteLineAsync("Invalid Wrapper session identity.");
                return 10;
            }

            var sessions = new WrapperRuntimeRepository(factory);
            var session = new WrapperRuntimeSession(gameId, sessionId, wrapperPid, new DateTimeOffset(startedTicks, TimeSpan.Zero));
            var updated = status == CacheStatus.Running ? sessions.Start(session) : sessions.Complete(session);
            await WriteJsonAsync(new { status = updated ? "updated" : "noop", game_id = gameId });
            return 0;
        }


        var now = DateTimeOffset.UtcNow;
        repository.Update(game with
        {
            CacheStatus = status,
            LastPlayedUtc = status == CacheStatus.Running ? now : game.LastPlayedUtc,
            UpdatedUtc = now
        });
        await WriteJsonAsync(new
        {
            status = "updated",
            game_id = game.GameId,
            cache_status = status.ToString(),
            process_id = ReadOption(args, "--process-id")
        });
        return 0;
    }

    private static async Task<int> RuntimeRecoveryCliAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        var databasePath = ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath();
        var sessions = new WrapperRuntimeRepository(new SqliteConnectionFactory(new DatabaseOptions(databasePath)));
        if (args[0] == "runtime-sessions")
        {
            await WriteJsonAsync(sessions.ListRunning(gameId).Select(session => new
            {
                game_id = session.GameId, session_id = session.SessionId
            }));
            return 0;
        }

        gameId = RequireOption(args, "--game-id");
        var sessionId = RequireOption(args, "--session-id");
        var current = sessions.ListRunning(gameId).SingleOrDefault(session => session.SessionId == sessionId);
        var recovered = current is not null && WrapperRuntimeRecovery.TryRecover(sessions, current, WrapperRuntimeRecovery.Probe);
        await WriteJsonAsync(new { status = recovered ? "recovered" : "noop", game_id = gameId });
        return 0;
    }

    private static async Task<int> LibraryDryRunCliAsync(string[] args)
    {
        var config = ReadLibraryConfig(args);
        var factory = OpenFactory(args);
        var result = new LibraryDiscoveryService(new GameRepository(factory)).Discover(config);
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> LibraryImportCliAsync(string[] args)
    {
        var config = ReadLibraryConfig(args);
        var factory = OpenFactory(args);
        var games = new GameRepository(factory);
        var dryRun = new LibraryDiscoveryService(games).Discover(config);
        var importNeedsConfirmation = args.Any(arg => arg.Equals("--import-needs-confirmation", StringComparison.OrdinalIgnoreCase));
        var import = new LibraryImportService(games).Import(config, dryRun.Candidates, importNeedsConfirmation);
        await WriteJsonAsync(import);
        return import.ImportedGames.Count > 0 ? 0 : 20;
    }

    private static async Task<int> EngineFingerprintCliAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        var manifestPath = ReadOption(args, "--manifest-path");
        var archivePath = ReadOption(args, "--archive-path");
        if (new[] { gameId, manifestPath, archivePath }.Count(value => !string.IsNullOrWhiteSpace(value)) != 1)
            throw new ArgumentException("Specify one of --game-id, --manifest-path or --archive-path.");

        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
            var fingerprint = await ArchivePreview.FingerprintAsync(Path.GetFullPath(archivePath), sevenZip);
            if (fingerprint is null)
            {
                await WriteJsonAsync(new { error = "archive_listing_unavailable" });
                return 20;
            }
            await WriteJsonAsync(fingerprint);
        }
        else if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            await using var stream = File.OpenRead(manifestPath);
            await WriteJsonAsync(await EngineFingerprint.FromManifestAsync(stream));
        }
        else
        {
            var factory = OpenReadOnlyFactory(ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath());
            await WriteJsonAsync(EngineFingerprint.FromIndex(factory, gameId!));
        }
        return 0;
    }

    private static async Task<int> ArchivePreviewCliAsync(string[] args)
    {
        var archivePath = RequireOption(args, "--archive-path");
        var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
        var preview = await ArchivePreview.ReadAsync(archivePath, sevenZip);
        await WriteJsonAsync(preview);
        return preview.Supported ? 0 : 20;
    }

    private static async Task<int> ArchiveMigrationDryRunCliAsync(string[] args)
    {
        var outputRoot = RequireOption(args, "--output-root");
        var libraryRoots = new List<string>();
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--library-root", StringComparison.OrdinalIgnoreCase))
            {
                libraryRoots.Add(args[i + 1]);
            }
        }

        var registeredOnly = args.Any(arg => arg.Equals("--registered-only", StringComparison.OrdinalIgnoreCase));
        if (libraryRoots.Count == 0 && !registeredOnly)
        {
            throw new ArgumentException("At least one --library-root is required unless --registered-only is set.");
        }

        long minimumFreeSpaceBytes = 0;
        var minFreeMbText = ReadOption(args, "--min-free-mb");
        if (!string.IsNullOrWhiteSpace(minFreeMbText) && long.TryParse(minFreeMbText, out var minFreeMb) && minFreeMb > 0)
        {
            minimumFreeSpaceBytes = minFreeMb * 1024L * 1024L;
        }

        GameRepository? games = null;
        ArchiveSourceRepository? archiveSources = null;
        var dbPath = ReadOption(args, "--db-path");
        if (!string.IsNullOrWhiteSpace(dbPath))
        {
            if (!File.Exists(dbPath))
            {
                await WriteJsonAsync(new { success = false, error = "database_not_found", db_path = dbPath });
                return 10;
            }

            // Strictly read-only: bypass MigrationRunner and stale task recovery so preview never mutates the DB.
            var readOnlyFactory = OpenReadOnlyFactory(dbPath);
            games = new GameRepository(readOnlyFactory);
            archiveSources = new ArchiveSourceRepository(readOnlyFactory);
        }

        var service = new DirectoryToZipMigrationPreviewService(games, archiveSources);
        var result = service.Preview(new DirectoryToZipMigrationOptions(
            SourceRoots: libraryRoots,
            OutputRoot: outputRoot,
            MinimumFreeSpaceBytes: minimumFreeSpaceBytes,
            IncludeRegisteredGamesOnly: registeredOnly));
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> ArchiveImportCliAsync(string[] args)
    {
        var archivePath = Path.GetFullPath(RequireOption(args, "--archive-path"));
        var cacheBase = Path.GetFullPath(RequireOption(args, "--cache-root"));
        var selectedExecutable = RequireOption(args, "--executable-relative-path").Replace('\\', '/');
        var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
        var preview = await ArchivePreview.ReadAsync(archivePath, sevenZip);
        if (!preview.Supported || !preview.ExecutableCandidates.Contains(selectedExecutable, StringComparer.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(new { success = false, error = "archive_preview_invalid", preview });
            return 20;
        }
        var archiveInfo = new FileInfo(archivePath);

        var factory = OpenFactory(args);
        var games = new GameRepository(factory);
        var sources = new ArchiveSourceRepository(factory);
        var gameId = CandidateIds.GameIdFromSourceRoot(archivePath);
        var existing = games.GetById(gameId);
        if (existing is not null)
        {
            var existingSource = sources.GetByGameId(gameId);
            if (existingSource is null ||
                !string.Equals(existingSource.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(new { success = false, error = "archive_identity_conflict", game_id = gameId });
                return 20;
            }
            var changed = existingSource.ArchiveSizeBytes != archiveInfo.Length ||
                existingSource.ArchiveLastWriteUtc.UtcDateTime != archiveInfo.LastWriteTimeUtc ||
                existingSource.FileCount != preview.FileCount ||
                existingSource.ExpandedBytes != preview.ExpandedBytes ||
                !string.Equals(existingSource.ExecutableRelativePath, selectedExecutable, StringComparison.OrdinalIgnoreCase);
            if (changed)
            {
                if (Directory.Exists(existing.CacheRoot) && Directory.EnumerateFileSystemEntries(existing.CacheRoot).Any())
                {
                    await WriteJsonAsync(new { success = false, error = "archive_cache_requires_review",
                        message = "旧缓存非空。请先备份存档并使用单游戏安全清理，再重新导入这个压缩包。", game_id = gameId });
                    return 20;
                }
                var newExecutable = Path.GetFullPath(Path.Combine(existing.CacheRoot,
                    selectedExecutable.Replace('/', Path.DirectorySeparatorChar)));
                if (!newExecutable.StartsWith(existing.CacheRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(new { success = false, error = "invalid_executable_path" });
                    return 20;
                }
                var updatedSource = existingSource with {
                    ExecutableRelativePath = selectedExecutable,
                    ExpandedBytes = preview.ExpandedBytes,
                    FileCount = preview.FileCount,
                    ArchiveSizeBytes = archiveInfo.Length,
                    ArchiveLastWriteUtc = archiveInfo.LastWriteTimeUtc
                };
                sources.Upsert(updatedSource);
                try
                {
                    games.Update(existing with {
                        ExecutablePath = newExecutable,
                        ExecutableRelativePath = selectedExecutable,
                        WorkingDirectory = Path.GetDirectoryName(newExecutable)!,
                        WorkingDirectoryRelativePath = Path.GetRelativePath(existing.CacheRoot, Path.GetDirectoryName(newExecutable)!).Replace('\\', '/'),
                        CacheStatus = CacheStatus.NotCached,
                        CacheSizeBytes = 0
                    });
                }
                catch
                {
                    sources.Upsert(existingSource);
                    throw;
                }
            }
            Directory.CreateDirectory(existing.CacheRoot);
            await WriteJsonAsync(new
            {
                success = true,
                already_imported = !changed,
                refreshed = changed,
                imported_games = new[] { new {
                    game_id = existing.GameId, source_root = existing.SourceRoot, archive_path = archivePath,
                    display_name = existing.DisplayName, cache_root = existing.CacheRoot,
                    executable_path = changed ? Path.Combine(existing.CacheRoot, selectedExecutable.Replace('/', Path.DirectorySeparatorChar)) : existing.ExecutablePath,
                    launch_mode = "Direct"
                } }
            });
            return 0;
        }

        var name = ReadOption(args, "--display-name") ?? Path.GetFileNameWithoutExtension(archivePath);
        var cacheRoot = CacheRootBuilder.Build(cacheBase, name, gameId);
        if (!cacheRoot.StartsWith(cacheBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(new { success = false, error = "invalid_cache_root" });
            return 20;
        }
        var executable = Path.GetFullPath(Path.Combine(cacheRoot, selectedExecutable.Replace('/', Path.DirectorySeparatorChar)));
        if (!executable.StartsWith(cacheRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(new { success = false, error = "invalid_executable_path" });
            return 20;
        }
        Directory.CreateDirectory(cacheRoot);

        var now = DateTimeOffset.UtcNow;
        var game = new GameRecord
        {
            GameId = gameId,
            VniteGameId = gameId,
            DisplayName = name,
            SourceRoot = Path.GetDirectoryName(archivePath)!,
            CacheRoot = cacheRoot,
            ExecutablePath = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            ExecutableRelativePath = selectedExecutable,
            WorkingDirectoryRelativePath = Path.GetRelativePath(cacheRoot, Path.GetDirectoryName(executable)!).Replace('\\', '/'),
            CreatedUtc = now,
            UpdatedUtc = now
        };
        games.Create(game);
        try
        {
            sources.Upsert(new ArchiveSourceRecord
            {
                GameId = gameId,
                ArchivePath = archivePath,
                ExecutableRelativePath = selectedExecutable,
                ExpandedBytes = preview.ExpandedBytes,
                FileCount = preview.FileCount,
                ArchiveSizeBytes = archiveInfo.Length,
                ArchiveLastWriteUtc = archiveInfo.LastWriteTimeUtc
            });
        }
        catch
        {
            games.Delete(gameId);
            throw;
        }
        await WriteJsonAsync(new
        {
            success = true,
            imported_games = new[] { new {
                game_id = gameId, source_root = game.SourceRoot, archive_path = archivePath,
                display_name = name, cache_root = cacheRoot, executable_path = executable, launch_mode = "Direct"
            } }
        });
        return 0;
    }

    private static async Task<int> GameUpsertCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var sourceRoot = RequireOption(args, "--source-root");
        var cacheRoot = RequireOption(args, "--cache-root");
        var executablePath = RequireOption(args, "--executable-path");
        var displayName = ReadOption(args, "--display-name") ?? Path.GetFileName(sourceRoot);
        var originalScriptJson = ReadOption(args, "--original-script-json");
        var launchModeText = ReadOption(args, "--launch-mode-override");
        var now = DateTimeOffset.UtcNow;
        var factory = OpenFactory(args);
        var games = new GameRepository(factory);
        var existing = games.GetById(gameId) ?? games.GetByVniteGameId(gameId);
        var argumentsJson = string.IsNullOrWhiteSpace(originalScriptJson)
            ? existing?.ArgumentsJson ?? "[]"
            : CreateOriginalScriptArgumentsJson(originalScriptJson);
        var workingDirectory = ResolveUpsertWorkingDirectory(existing, sourceRoot);
        var record = new GameRecord
        {
            GameId = existing?.GameId ?? gameId,
            VniteGameId = gameId,
            DisplayName = existing?.DisplayName ?? displayName,
            SourceRoot = sourceRoot,
            CacheRoot = existing?.CacheRoot is { Length: > 0 } ? existing.CacheRoot : cacheRoot,
            ExecutablePath = executablePath,
            ArgumentsJson = argumentsJson,
            WorkingDirectory = workingDirectory,
            LaunchPolicy = existing?.LaunchPolicy ?? LaunchPolicy.FastLaunch,
            CachePolicy = existing?.CachePolicy ?? CachePolicy.CacheBeforeLaunch,
            VerificationPolicy = existing?.VerificationPolicy ?? VerificationPolicy.Fast,
            SourceRevision = existing?.SourceRevision ?? 0,
            CacheRevision = existing?.CacheRevision ?? 0,
            LastFullScanUtc = existing?.LastFullScanUtc,
            LastIncrementalScanUtc = existing?.LastIncrementalScanUtc,
            LastPlayedUtc = existing?.LastPlayedUtc,
            CacheSizeBytes = existing?.CacheSizeBytes ?? 0,
            IsPinned = existing?.IsPinned ?? false,
            CacheStatus = existing?.CacheStatus ?? CacheStatus.NotCached,
            ContainsPossibleSaveData = existing?.ContainsPossibleSaveData ?? false,
            PendingManualSaveBackup = existing?.PendingManualSaveBackup ?? false,
            LastCacheRefreshUtc = existing?.LastCacheRefreshUtc,
            ManagementIntent = existing?.ManagementIntent ?? ManagementIntent.Managed,
            LaunchModeOverride = ParseLaunchModeOverride(launchModeText, existing?.LaunchModeOverride ?? GameLaunchModeOverride.Inherit),
            ExecutableRelativePath = TryMakeRelativePath(sourceRoot, executablePath),
            WorkingDirectoryRelativePath = TryMakeRelativePath(sourceRoot, workingDirectory),
            CreatedUtc = existing?.CreatedUtc ?? now,
            UpdatedUtc = now
        };
        games.Upsert(record);
        await WriteJsonAsync(new
        {
            game_id = record.GameId,
            source_root = record.SourceRoot,
            cache_root = record.CacheRoot,
            executable_path = record.ExecutablePath,
            executable_relative_path = record.ExecutableRelativePath,
            working_directory_relative_path = record.WorkingDirectoryRelativePath,
            management_intent = record.ManagementIntent.ToString(),
            launch_mode_override = record.LaunchModeOverride.ToString(),
            success = true
        });
        return 0;
    }

    private static async Task<int> GameListCliAsync(string[] args)
    {
        var factory = OpenFactory(args);
        var records = new GameRepository(factory)
            .List()
            .Select(game => new
            {
                game_id = game.GameId,
                vnite_game_id = game.VniteGameId,
                display_name = game.DisplayName,
                source_root = game.SourceRoot,
                cache_root = game.CacheRoot,
                executable_path = game.ExecutablePath
            })
            .ToList();
        await WriteJsonAsync(new
        {
            success = true,
            count = records.Count,
            games = records
        });
        return 0;
    }

    private static async Task<int> GameDeleteCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var repository = new GameRepository(factory);
        var record = repository.GetById(gameId) ?? repository.GetByVniteGameId(gameId);
        if (record is null)
        {
            await WriteJsonAsync(new { success = true, deleted = false, game_id = gameId, status = "not_found" });
            return 0;
        }

        var activeQuarantine = new QuarantineRepository(factory).ListByGame(record.GameId)
            .Where(entry => entry.RestoredUtc is null && entry.DeletedUtc is null)
            .ToArray();
        if (activeQuarantine.Length > 0)
        {
            await WriteJsonAsync(new
            {
                success = false,
                deleted = false,
                game_id = record.GameId,
                status = "active_quarantine",
                quarantine_paths = activeQuarantine.Select(entry => entry.QuarantinePath).ToArray()
            });
            return 2;
        }

        if (new SaveProfileRepository(factory).ListByGame(record.GameId).Count > 0)
        {
            await WriteJsonAsync(new { success = false, deleted = false, game_id = record.GameId, status = "save_profiles_present" });
            return 2;
        }

        repository.Delete(record.GameId);
        await WriteJsonAsync(new
        {
            success = true,
            deleted = true,
            game_id = record.GameId,
            vnite_game_id = record.VniteGameId
        });
        return 0;
    }

    private static GameLaunchModeOverride ParseLaunchModeOverride(string? value, GameLaunchModeOverride fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return Enum.TryParse<GameLaunchModeOverride>(value, ignoreCase: false, out var parsed) ? parsed : fallback;
    }

    private static string? TryMakeRelativePath(string root, string value)
    {
        try
        {
            var normalizedRoot = NormalizePath(root);
            var normalizedValue = Path.GetFullPath(value);
            var relative = Path.GetRelativePath(normalizedRoot, normalizedValue);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return null;
            return relative.Replace(Path.DirectorySeparatorChar, '/');
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveUpsertWorkingDirectory(GameRecord? existing, string sourceRoot)
    {
        if (existing is null || string.IsNullOrWhiteSpace(existing.WorkingDirectory))
        {
            return sourceRoot;
        }

        if (PathEquals(existing.SourceRoot, sourceRoot))
        {
            return existing.WorkingDirectory;
        }

        if (IsSameOrChildPath(existing.WorkingDirectory, existing.SourceRoot))
        {
            var relative = Path.GetRelativePath(existing.SourceRoot, existing.WorkingDirectory);
            if (relative == ".")
            {
                return sourceRoot;
            }

            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                return Path.GetFullPath(Path.Combine(sourceRoot, relative));
            }
        }

        return sourceRoot;
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrChildPath(string value, string root)
    {
        var normalizedValue = NormalizePath(value);
        var normalizedRoot = NormalizePath(root);
        return normalizedValue.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedValue.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string CreateOriginalScriptArgumentsJson(string originalScriptJson)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(originalScriptJson));
        return JsonSerializer.Serialize(new[] { $"__VGC_ORIGINAL_SCRIPT_B64={encoded}" });
    }

    private static async Task<int> MToolValidateCliAsync(string[] args)
    {
        var path = ReadOption(args, "--mtool-path");
        var result = await new MToolValidator().ValidateAsync(path);
        await WriteJsonAsync(result);
        return result.Status == MToolCompatibilityStatus.ExecutableMissing ? 20 : 0;
    }

    private static async Task<int> CacheLruSuggestCliAsync(string[] args)
    {
        var factory = OpenReadOnlyFactory(ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath());
        var maxBytes = long.TryParse(ReadOption(args, "--max-total-cache-bytes"), out var parsedMax) ? parsedMax : (long?)null;
        var minFree = long.TryParse(ReadOption(args, "--minimum-free-space-bytes"), out var parsedFree) ? parsedFree : (long?)null;
        var service = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args));
        var result = service.PlanCleanup(new CacheCleanupOptions(maxBytes, minFree));
        await WriteJsonAsync(new { auto_apply = false, candidates = result.Candidates, result });
        return 0;
    }

    private static async Task<int> CacheLruApplyCliAsync(string[] args)
    {
        var factory = OpenFactory(args);
        var maxBytes = long.TryParse(ReadOption(args, "--max-total-cache-bytes"), out var parsedMax) ? parsedMax : (long?)null;
        var minFree = long.TryParse(ReadOption(args, "--minimum-free-space-bytes"), out var parsedFree) ? parsedFree : (long?)null;
        var maxItems = int.TryParse(ReadOption(args, "--max-items"), out var parsedMaxItems) ? parsedMaxItems : int.MaxValue;
        var service = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args));
        var expired = service.CleanupExpiredQuarantine(ReadQuarantineRetentionDays(args));
        var result = service.ApplyLruCleanup(new CacheCleanupOptions(maxBytes, minFree, AutoApply: true), maxItems);
        await WriteJsonAsync(new { expired_quarantine = expired, result });
        return result.Status is "cleaned" or "partial" or "not_needed" ? 0 : 20;
    }

    private static async Task<int> CacheQuickRefreshCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var result = await CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).QuickRefreshAsync(gameId);
        await WriteJsonAsync(result);
        return result.Status is CacheResultStatus.Success or CacheResultStatus.CacheAlreadyReady ? 0 : 20;
    }

    private static async Task<int> CacheCleanRebuildCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var result = await CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).CleanRebuildAsync(gameId);
        await WriteJsonAsync(result);
        return result.Cleared ? 0 : 20;
    }

    private static async Task<int> CacheClearCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        var result = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).ClearCache(new CacheClearRequest(
            gameId,
            args.Any(arg => arg.Equals("--backup-saves", StringComparison.OrdinalIgnoreCase)),
            args.Any(arg => arg.Equals("--keep-user-data", StringComparison.OrdinalIgnoreCase)),
            args.Any(arg => arg.Equals("--force", StringComparison.OrdinalIgnoreCase)),
            ReadOption(args, "--reason") ?? "manual_clear"));
        await WriteJsonAsync(result);
        return result.Cleared || result.Status == "cache_missing" ? 0 : 20;
    }

    private static async Task<int> QuarantineRestoreCliAsync(string[] args)
    {
        var quarantineId = RequireOption(args, "--quarantine-id");
        var factory = OpenFactory(args);
        var result = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).RestoreQuarantine(quarantineId);
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> QuarantineCleanExpiredCliAsync(string[] args)
    {
        var factory = OpenFactory(args);
        var result = CreateCacheManagementService(factory, ReadMinimumFreeSpace(args)).CleanupExpiredQuarantine(ReadQuarantineRetentionDays(args));
        await WriteJsonAsync(result);
        return result.FailedCount == 0 ? 0 : 20;
    }

    private static async Task<int> SaveProfileAddCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var displayName = RequireOption(args, "--display-name");
        var sourceTypeText = RequireOption(args, "--source-type");
        var pathTemplate = RequireOption(args, "--path-template");
        if (!Enum.TryParse<SaveProfileSourceType>(sourceTypeText, ignoreCase: false, out var sourceType))
        {
            await Console.Error.WriteLineAsync($"Invalid --source-type: {sourceTypeText}");
            return 10;
        }

        var factory = OpenFactory(args);
        var result = new SaveProfileService(factory).AddOrUpdate(new SaveProfileCreateRequest(
            gameId,
            displayName,
            sourceType,
            pathTemplate,
            ReadOption(args, "--backup-root"),
            args.Any(arg => arg.Equals("--primary", StringComparison.OrdinalIgnoreCase))));
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> SaveProfileListCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).List(gameId));
        return 0;
    }

    private static async Task<int> SaveProfileValidateCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Validate(saveProfileId));
        return 0;
    }

    private static async Task<int> SaveBackupCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Backup(saveProfileId));
        return 0;
    }

    private static async Task<int> SaveExportCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var outputPath = RequireOption(args, "--output");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Export(saveProfileId, outputPath));
        return 0;
    }

    private static async Task<int> SaveImportCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var inputPath = RequireOption(args, "--input");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Import(saveProfileId, inputPath));
        return 0;
    }

    private static async Task<int> SaveRestoreCliAsync(string[] args)
    {
        var backupId = RequireOption(args, "--backup-id");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Restore(backupId));
        return 0;
    }

    private static SqliteConnectionFactory OpenReadOnlyFactory(string databasePath) =>
        new(new DatabaseOptions(databasePath, ReadOnly: true));

    private static SqliteConnectionFactory OpenFactory(IReadOnlyList<string> args)
    {
        var databasePath = ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath();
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

    private static async Task WriteJsonAsync<T>(T result)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, options));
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
