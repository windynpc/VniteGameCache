using System.Text.Json;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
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
        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(existing?.GameId ?? gameId);
        if (lease == null) return 20;
        existing = games.GetById(gameId) ?? games.GetByVniteGameId(gameId);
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
        var databasePath = ResolveDatabasePath(args);
        var records = File.Exists(databasePath)
            ? new GameRepository(OpenReadOnlyFactory(databasePath))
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
                .ToList()
            : [];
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

        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(record.GameId);
        if (lease == null || record.CacheStatus == CacheStatus.Running) return 20;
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

    private static async Task<int> GameSetLaunchPolicyCliAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        var policyText = ReadOption(args, "--policy");
        if (string.IsNullOrWhiteSpace(gameId))
        {
            await Console.Error.WriteLineAsync("Missing --game-id.");
            return 10;
        }
        if (string.IsNullOrWhiteSpace(policyText) || !Enum.TryParse<LaunchPolicy>(policyText.Trim(), ignoreCase: true, out var policy))
        {
            await Console.Error.WriteLineAsync($"Invalid --policy: {policyText}");
            return 10;
        }

        var factory = OpenFactory(args);
        var repository = new GameRepository(factory);
        var record = repository.GetById(gameId) ?? repository.GetByVniteGameId(gameId);
        if (record is null)
        {
            await Console.Error.WriteLineAsync($"Game not found: {gameId}");
            return 10;
        }

        using var lease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(record.GameId);
        if (lease is null || record.CacheStatus == CacheStatus.Running)
        {
            await Console.Error.WriteLineAsync("Game is currently running or locked.");
            return 20;
        }

        repository.UpdateLaunchPolicy(record.GameId, policy, DateTimeOffset.UtcNow);
        await WriteJsonAsync(new
        {
            success = true,
            game_id = record.GameId,
            launch_policy = policy.ToString()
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
}
