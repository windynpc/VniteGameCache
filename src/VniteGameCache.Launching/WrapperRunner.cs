using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Launching;

public sealed record WrapperOptions(
    string? RequestJson,
    string? RequestFile,
    string? GameId,
    string? DatabasePath,
    string? AgentPath,
    string? LogDirectory,
    string? DotnetPath,
    string? VniteId = null,
    string? SourceRoot = null,
    string? ShortcutPath = null, string? Frontend = null, string FrontendInstance = "default");

public sealed record WrapperRunResult(int ExitCode, LaunchResult Result);

public static partial class WrapperRunner
{
    public static async Task<WrapperRunResult> RunAsync(
        LaunchRequest request,
        WrapperOptions options,
        CancellationToken cancellationToken,
        Func<LaunchRequest, string?, Action, IAsyncDisposable>? createPreparationWindow = null)
    {
        var started = DateTimeOffset.UtcNow;
        var feedback = new LaunchFeedback();
        var result = await RunCoreAsync(request, options, feedback, started, cancellationToken, createPreparationWindow);
        var receipt = feedback.Create(result.Result);
        try
        {
            var factory = OpenLaunchHistoryDatabase(options.DatabasePath);
            var games = new GameRepository(factory);
            var game = games.GetById(request.GameId) ?? games.GetByVniteGameId(request.GameId);
            if (game is not null)
            {
                new LaunchHistoryRepository(factory).Record(game.GameId, request.RequestId, started,
                    feedback.Plan?.Mode.ToString(), result.ExitCode, result.Result.Error?.Code, receipt);
            }
        }
        catch (Exception error)
        {
            await new StructuredLogger(options.LogDirectory).WriteAsync(request, "wrapper", "launch_receipt_not_saved",
                null, null, "unavailable", error.Message);
        }
        return result with
        {
            Result = result.Result with
            {
                ShortReceipt = receipt.Line,
                LaunchDiagnostic = receipt.Diagnostic,
                EffectiveLaunchMode = feedback.Plan?.Mode.ToString(),
                LaunchDowngraded = feedback.Downgraded
            }
        };
    }

    private static SqliteConnectionFactory OpenLaunchHistoryDatabase(string? path) =>
        new(new DatabaseOptions(string.IsNullOrWhiteSpace(path) ? VgcSettingsStore.ResolveDatabasePath() : path,
            BusyTimeoutMilliseconds: 1500));

    private static async Task<WrapperRunResult> RunCoreAsync(
        LaunchRequest request,
        WrapperOptions options,
        LaunchFeedback feedback,
        DateTimeOffset started,
        CancellationToken cancellationToken,
        Func<LaunchRequest, string?, Action, IAsyncDisposable>? createPreparationWindow = null)
    {
        var log = new StructuredLogger(options.LogDirectory);
        var validationError = LaunchRequestValidator.Validate(request);
        if (validationError is not null)
        {
            return Failure(request, WrapperExitCode.InvalidRequest, "invalid_request", validationError);
        }

        await log.WriteAsync(request, "wrapper", "received_request", Environment.ProcessId, request.ExecutablePath, "accepted", null);

        using var gameLock = RuntimeGameLock.TryAcquire(request.GameId);
        if (gameLock is null)
        {
            await log.WriteAsync(request, "wrapper", "duplicate_launch_ignored", null, request.ExecutablePath, "already_running", null);
            feedback.AlreadyRunning = true;
            return Success(request, "Game is already running; duplicate launch was ignored.", Array.Empty<int>());
        }

        var executablePath = Path.GetFullPath(request.ExecutablePath);
        if (request.RequireSourceExecutable && !File.Exists(executablePath))
        {
            await log.WriteAsync(request, "wrapper", "executable_missing", null, executablePath, "failed", null);
            return Failure(request, WrapperExitCode.ExecutableNotFound, "executable_not_found", executablePath);
        }

        var workingDirectory = Path.GetFullPath(request.WorkingDirectory);
        if (request.RequireSourceExecutable && !Directory.Exists(workingDirectory))
        {
            await log.WriteAsync(request, "wrapper", "working_directory_missing", null, workingDirectory, "failed", null);
            return Failure(request, WrapperExitCode.InvalidRequest, "working_directory_missing", workingDirectory);
        }

        var agentClient = new AgentJsonLineClient(options.AgentPath, options.DotnetPath, options.DatabasePath, log);
        PrepareLaunchResponse prepareResponse;
        try
        {
            var showPreparation = createPreparationWindow is not null && OperatingSystem.IsWindows() && Environment.UserInteractive &&
                Environment.GetEnvironmentVariable("VGC_DISABLE_PREPARATION_WINDOW") != "1";
            prepareResponse = await PreparationFeedback.RunAsync(
                token => agentClient.PrepareAsync(request, token),
                showPreparation ? cancel => createPreparationWindow!(request, options.DatabasePath, cancel) : null,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Failure(request, WrapperExitCode.Cancelled, "cancelled", "Wrapper request was cancelled");
        }
        catch (Exception error)
        {
            await log.WriteAsync(request, "wrapper", "agent_unavailable", null, null, "failed", error.Message);
            return Failure(request, WrapperExitCode.AgentUnavailable, "agent_unavailable", error.Message);
        }

        if (!prepareResponse.Ready)
        {
            await log.WriteAsync(request, "wrapper", "agent_rejected", null, null, "failed", prepareResponse.Error?.Message);
            return Failure(request, prepareResponse.Error?.Code == "cancelled" ? WrapperExitCode.Cancelled : WrapperExitCode.AgentRejected, prepareResponse.Error?.Code ?? "agent_rejected", prepareResponse.Error?.Message ?? "Agent rejected request");
        }

        feedback.Preparation = prepareResponse.Message;
        feedback.OfflineLaunch = prepareResponse.OfflineLaunch == true;
        feedback.TranslationNotice = prepareResponse.TranslationNotice;
        if (!string.IsNullOrWhiteSpace(prepareResponse.LaunchExecutablePath))
        {
            executablePath = Path.GetFullPath(prepareResponse.LaunchExecutablePath);
        }

        if (!string.IsNullOrWhiteSpace(prepareResponse.LaunchWorkingDirectory))
        {
            workingDirectory = Path.GetFullPath(prepareResponse.LaunchWorkingDirectory);
        }

        if (!File.Exists(executablePath))
        {
            await log.WriteAsync(request, "wrapper", "cache_executable_missing", null, executablePath, "failed", null);
            return Failure(request, WrapperExitCode.ExecutableNotFound, "cache_executable_not_found", executablePath);
        }

        if (!Directory.Exists(workingDirectory))
        {
            await log.WriteAsync(request, "wrapper", "cache_working_directory_missing", null, workingDirectory, "failed", null);
            return Failure(request, WrapperExitCode.InvalidRequest, "cache_working_directory_missing", workingDirectory);
        }

        await log.WriteAsync(request, "wrapper", "agent_ready", null, executablePath, "ready", prepareResponse.Message);
        if (prepareResponse.TranslationNotice is { } translationNotice)
            await log.WriteAsync(request, "wrapper", "translation_assets", null, null, "checked", translationNotice);

        try
        {
            var settings = ApplyPerGameLaunchModeOverride(request.GameId, VgcSettingsStore.LoadRequired(), options.DatabasePath);
            var mode = VgcSettingsStore.ParseLaunchMode(settings.DefaultLaunchMode);
            feedback.PreferredMode = mode;
            GameRecord? game = null;
            IReadOnlyList<GameLaunchCandidateRecord> candidates = [];
            SelectedLaunchEntry? selectedEntry = null;
            try
            {
                var factory = OpenLaunchHistoryDatabase(options.DatabasePath);
                var games = new GameRepository(factory);
                game = games.GetById(request.GameId) ?? games.GetByVniteGameId(request.GameId);
                if (!string.IsNullOrWhiteSpace(game?.CacheRoot) && !request.Arguments.Any(IsOriginalScriptMarker))
                {
                    selectedEntry = LaunchPreflight.Decide(factory, game, mode, feedback.Preparation == "Success", out candidates);
                }
            }
            catch (Exception error)
            {
                await log.WriteAsync(request, "wrapper", "launch_recipe_unavailable", null, null, "skipped", error.Message);
            }
            var launchPlan = new LaunchPreferenceResolver().Resolve(request.GameId, executablePath, workingDirectory, settings,
                selectedEntry?.Path, selectedEntry?.Explicit == true);
            feedback.Plan = launchPlan;
            ValidateLaunchPlan(launchPlan);
            await log.WriteAsync(
                request,
                "wrapper",
                "launch_mode_resolved",
                null,
                launchPlan.TrackedExecutablePath,
                launchPlan.Mode.ToString(),
                launchPlan.Message);

            using var radar = game is null ? null : await agentClient.StartSaveRadarAsync(request, cancellationToken);
            // EOF tells the optional worker to skip when launch does not reach normal exit.
            using var radarInput = radar?.StandardInput;
            cancellationToken.ThrowIfCancellationRequested();
            using var processJob = GameProcessJob.Create();
            var processStarted = DateTimeOffset.UtcNow;
            using var process = StartGameProcess(request, launchPlan, executablePath, workingDirectory, request.ExecutablePath, request.WorkingDirectory, processJob);
            var processId = process.Id;
            var gameObserved = !launchPlan.UseOriginalScript || !request.Arguments.Any(IsOriginalScriptMarker);
            gameObserved &= launchPlan.Mode != VgcLaunchMode.MTool;
            await log.WriteAsync(request, "wrapper", "game_process_job_attached", processId, launchPlan.TrackedExecutablePath,
                processJob is { AssignedProcessCount: > 0 } ? "attached" : "unavailable",
                processJob is null ? "Non-Windows platform" : $"Assigned processes: {processJob.AssignedProcessCount}");
            await log.WriteAsync(request, "wrapper", "game_started", processId, launchPlan.TrackedExecutablePath, "started", launchPlan.Message);
            using var signal = OperatingSystem.IsWindows() && processJob is { AssignedProcessCount: > 0 }
                ? new EventWaitHandle(false, EventResetMode.AutoReset, SessionSignal.Name(request.RequestId)) : null;
            var stopped = false;
            await agentClient.UpdateRuntimeStateAsync(request, "Running", processId, cancellationToken);
            IReadOnlyList<int> observedProcessIds;
            DateTimeOffset processEnded;
            try
            {
                if (game is not null)
                {
                    try
                    {
                        new LaunchHistoryRepository(OpenLaunchHistoryDatabase(options.DatabasePath)).Record(
                            game.GameId, request.RequestId, started, launchPlan.Mode.ToString(), null, null, feedback.Create(null));
                    }
                    catch (Exception error)
                    {
                        await log.WriteAsync(request, "wrapper", "launch_receipt_not_saved", null, null, "unavailable", error.Message);
                    }
                }
                observedProcessIds = await MonitorGameAsync(process, request, launchPlan, options, workingDirectory,
                    processStarted, processJob, cancellationToken, () => gameObserved = true, () =>
                    {
                        if (!stopped && signal?.WaitOne(0) == true)
                        {
                            stopped = processJob!.Stop();
                            if (stopped) feedback.UserStopped = true;
                        }
                    });
                processEnded = DateTimeOffset.UtcNow;
            }
            finally
            {
                await agentClient.UpdateRuntimeStateAsync(request, "Ready", processId, CancellationToken.None);
            }

            if (!stopped && launchPlan.Mode == VgcLaunchMode.MTool && launchPlan.SecondaryProcesses.Count > 0 && observedProcessIds.All(id => id == processId))
            {
                await log.WriteAsync(request, "wrapper", "mtool_game_process_not_observed", processId, launchPlan.TrackedExecutablePath, "failed", null);
                return Failure(
                    request,
                    WrapperExitCode.LaunchFailed,
                    "mtool_game_process_not_observed",
                    $"MTool 启动器已退出，但未观察到缓存目录内的游戏进程：{launchPlan.TrackedExecutablePath}");
            }

            if (gameObserved && launchPlan.Mode != VgcLaunchMode.MTool && process.ExitCode != 0
                && observedProcessIds.All(id => id == processId))
            {
                return Failure(request, WrapperExitCode.LaunchFailed, "game_process_exit_failed", $"游戏进程退出码 {process.ExitCode}");
            }

            gameLock.Dispose();
            var radarResultPath = TryGetSaveRadarResultPath(game?.GameId);
            var previousRadarWriteUtc = radarResultPath is not null && File.Exists(radarResultPath)
                ? File.GetLastWriteTimeUtc(radarResultPath)
                : DateTime.MinValue;
            AgentJsonLineClient.CompleteSaveRadar(radar, processStarted, processEnded);
            if (radar != null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    await radar.WaitForExitAsync(timeout.Token);
                    if (radarResultPath is not null)
                    {
                        feedback.SaveNotice = LaunchFeedback.FormatSaveSnapshotNotice(
                            TryReadFreshRadarSnapshotStatus(radarResultPath, previousRadarWriteUtc, processStarted));
                    }
                }
                catch (OperationCanceledException) { await log.WriteAsync(request, "wrapper", "radar_timeout", processId, null, "skipped", null); }
            }

            if (!stopped && gameObserved && !feedback.Downgraded && !string.IsNullOrWhiteSpace(game?.CacheRoot))
            {
                try
                {
                    feedback.Recipe = LaunchRecipeSelection.Capture(game.CacheRoot, launchPlan.TrackedExecutablePath,
                        game, candidates);
                }
                catch (Exception error)
                {
                    await log.WriteAsync(request, "wrapper", "launch_recipe_not_saved", null, null, "skipped", error.Message);
                }
            }
            await log.WriteAsync(request, "wrapper", "game_process_tree_exited", processId, launchPlan.TrackedExecutablePath, "success", launchPlan.Mode.ToString());

            var result = new LaunchResult
            {
                RequestId = request.RequestId,
                GameId = request.GameId,
                Success = true,
                InitialProcessId = processId,
                ObservedProcessIds = observedProcessIds,
                ExitCode = (int)WrapperExitCode.Success,
                Message = $"Launch chain completed with {launchPlan.Mode}; wrapper supervised the game process tree until exit"
            };
            return new WrapperRunResult((int)WrapperExitCode.Success, result);
        }
        catch (OperationCanceledException)
        {
            return Failure(request, WrapperExitCode.Cancelled, "cancelled", "Wrapper request was cancelled");
        }
        catch (LaunchPreferenceException error)
        {
            await log.WriteAsync(request, "wrapper", "launch_preference_failed", null, executablePath, "failed", error.Message);
            return Failure(request, WrapperExitCode.LaunchFailed, error.Code, error.Message);
        }
        catch (Exception error)
        {
            await log.WriteAsync(request, "wrapper", "launch_failed", null, executablePath, "failed", error.Message);
            return Failure(request, WrapperExitCode.LaunchFailed, "launch_failed", error.Message);
        }
    }

    private static string? TryGetSaveRadarResultPath(string? gameId) =>
        Guid.TryParse(gameId, out var guid)
            ? Path.Combine(VgcPaths.SaveRadarRoot, $"{guid:D}.result.json")
            : null;

    internal static string? TryReadFreshRadarSnapshotStatus(string resultPath, DateTime previousWriteUtc, DateTimeOffset sessionStartedUtc)
    {
        try
        {
            if (!File.Exists(resultPath)) return null;
            var info = new FileInfo(resultPath);
            if (info.Length > 128 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(resultPath));
            var root = document.RootElement;
            var isFresh = info.LastWriteTimeUtc > previousWriteUtc;
            if (!isFresh && root.TryGetProperty("completed_utc", out var completedElement) &&
                completedElement.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(completedElement.GetString(), out var completedUtc))
            {
                isFresh = completedUtc >= sessionStartedUtc;
            }
            if (!isFresh) return null;
            return root.TryGetProperty("snapshot_status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
                ? statusElement.GetString()
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static VgcSettings ApplyPerGameLaunchModeOverride(string gameId, VgcSettings settings, string? databasePath)
    {
        try
        {
            var resolvedPath = string.IsNullOrWhiteSpace(databasePath)
                ? VgcSettingsStore.ResolveDatabasePath()
                : databasePath;
            if (!File.Exists(resolvedPath)) return settings;
            var options = new DatabaseOptions(resolvedPath, BusyTimeoutMilliseconds: 1500, ReadOnly: true);
            var repository = new GameRepository(new SqliteConnectionFactory(options));
            var game = repository.GetById(gameId) ?? repository.GetByVniteGameId(gameId);
            return game?.LaunchModeOverride switch
            {
                GameLaunchModeOverride.Direct => settings with { DefaultLaunchMode = nameof(VgcLaunchMode.Direct) },
                GameLaunchModeOverride.TranslationPreferred => settings with { DefaultLaunchMode = nameof(VgcLaunchMode.TranslationPreferred) },
                GameLaunchModeOverride.MTool => settings with { DefaultLaunchMode = nameof(VgcLaunchMode.MTool) },
                _ => settings
            };
        }
        catch
        {
            return settings;
        }
    }

    private static WrapperRunResult Success(LaunchRequest request, string message, IReadOnlyList<int> observedProcessIds)
    {
        var result = new LaunchResult
        {
            RequestId = request.RequestId,
            GameId = request.GameId,
            Success = true,
            ObservedProcessIds = observedProcessIds,
            ExitCode = (int)WrapperExitCode.Success,
            Message = message
        };
        return new WrapperRunResult((int)WrapperExitCode.Success, result);
    }

    private static WrapperRunResult Failure(LaunchRequest request, WrapperExitCode exitCode, string code, string message)
    {
        var result = new LaunchResult
        {
            RequestId = request.RequestId,
            GameId = request.GameId,
            Success = false,
            ExitCode = (int)exitCode,
            Error = new ErrorResult
            {
                RequestId = request.RequestId,
                GameId = request.GameId,
                Code = code,
                Message = message
            }
        };
        return new WrapperRunResult((int)exitCode, result);
    }
}
