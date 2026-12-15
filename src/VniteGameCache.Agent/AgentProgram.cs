using System.Security.Cryptography;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Length > 0 && args[0] is "cache-diff" or "patch-backup" or "patch-restore")
            return await PatchCliAsync(args);
        if (args.Length > 0 && args[0] is "save-scan-existing" or "save-timeline" or "save-timeline-meta" or "save-restore-snapshot")
            return await SaveTimelineCliAsync(args);
        if (args is ["upgrade-backup", var destination])
        {
            var database = VgcSettingsStore.ResolveDatabasePath();
            if (File.Exists(database))
            {
                SqliteMaintenance.BackupOnline(database, destination);
                SqliteMaintenance.VerifySnapshot(destination);
            }
            else if (File.Exists(VgcSettingsStore.LoadWithDiagnostics().SettingsPath) ||
                     !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VGC_DB_PATH")))
                throw new FileNotFoundException("Configured database is missing");
            return 0;
        }
        if (args.Length >= 2 && args[0] == "playnite") return PlayniteCommand(args);
        if (args.Length > 0 && args[0] is "zscripter-export" or "zscripter-preview" or "zscripter-export-preview")
            return await ZScripterExportCliAsync(args);
        if (args.Length > 0 && args[0] is "zscripter-return-preview" or "zscripter-return-apply" or "zscripter-return-undo")
            return await ZScripterReturnCliAsync(args);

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

        if (args.Length > 0 && args[0].Equals("game-set-launch-policy", StringComparison.OrdinalIgnoreCase))
        {
            return await GameSetLaunchPolicyCliAsync(args);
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
                var settings = VgcSettingsStore.LoadRequired();
                var effectivePolicy = ResolveEffectiveLaunchPolicy(game, settings);
                var archiveSource = new ArchiveSourceRepository(factory!).GetByGameId(game.GameId);
                PrepareIndexOutcome? indexOutcome = null;
                if (archiveSource is null)
                {
                    indexOutcome = EnsureFreshIndexForPrepareLaunch(factory!, game, effectivePolicy, game.VerificationPolicy, cancellation.Token);
                    if (indexOutcome.Error is not null)
                    {
                        taskRepository?.UpdateState(taskId, TaskState.Failed, indexOutcome.Error.Value.Code, indexOutcome.Error.Value.Message);
                        await WriteErrorAsync(request.RequestId, request.GameId, indexOutcome.Error.Value.Code, indexOutcome.Error.Value.Message);
                        return 21;
                    }
                }

                var cacheResult = archiveSource is null
                    ? await CreateCacheService(factory!, ReadMinimumFreeSpace()).PrepareCacheAsync(
                        new CacheRequest(
                            request.RequestId,
                            request.GameId,
                            VerificationPolicy: indexOutcome!.EffectiveVerification,
                            PreloadedFiles: indexOutcome.PreloadedFiles),
                        cancellation.Token)
                    : await ArchiveCachePreparer.PrepareAsync(
                        game,
                        archiveSource,
                        ReadMinimumFreeSpace(),
                        cancellation.Token,
                        request.RequestId,
                        launchPolicy: effectivePolicy);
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
                gameRepository.UpdateCacheState(
                    latestGame.GameId,
                    archiveSource is null ? latestGame.CacheStatus : CacheStatus.Ready,
                    cacheRevision: archiveSource is null ? null : game.SourceRevision,
                    cacheSizeBytes: archiveSource is null ? null : archiveSource.ExpandedBytes,
                    lastCacheRefreshUtc: archiveSource is not null && cacheResult.Status == CacheResultStatus.Success ? now : null,
                    lastPlayedUtc: now,
                    containsPossibleSaveData: null,
                    pendingManualSaveBackup: null,
                    updatedUtc: now);

                var isOfflineLaunch = (indexOutcome?.OfflineLaunch == true || cacheResult.OfflineLaunch) &&
                    cacheResult.Status == CacheResultStatus.CacheAlreadyReady;
                var cachedResponse = new PrepareLaunchResponse
                {
                    RequestId = request.RequestId,
                    GameId = request.GameId,
                    Ready = true,
                    OfflineLaunch = isOfflineLaunch ? true : null,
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
}
