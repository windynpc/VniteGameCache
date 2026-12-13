using System.Text.Json;
using Microsoft.Data.Sqlite;
using VniteGameCache.Agent;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class LaunchPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vgc-launch-policy-{Guid.NewGuid():N}");

    [Fact]
    public void ResolveEffectiveLaunchPolicy_inherits_global_default_and_respects_per_game_override()
    {
        var baseGame = new GameRecord
        {
            GameId = "g1",
            DisplayName = "Game",
            SourceRoot = _root,
            CacheRoot = Path.Combine(_root, "cache"),
            ExecutablePath = Path.Combine(_root, "Game.exe"),
            WorkingDirectory = _root,
            LaunchPolicy = LaunchPolicy.FastLaunch
        };

        Assert.Equal(LaunchPolicy.FastLaunch, AgentProgram.ResolveEffectiveLaunchPolicy(baseGame, new VgcSettings()));
        Assert.Equal(LaunchPolicy.OfflineLaunch, AgentProgram.ResolveEffectiveLaunchPolicy(baseGame, new VgcSettings { DefaultLaunchPolicy = "OfflineLaunch" }));
        Assert.Equal(LaunchPolicy.StrictLaunch, AgentProgram.ResolveEffectiveLaunchPolicy(baseGame, new VgcSettings { DefaultLaunchPolicy = "StrictLaunch" }));
        Assert.Equal(LaunchPolicy.StrictLaunch, AgentProgram.ResolveEffectiveLaunchPolicy(
            baseGame with { LaunchPolicy = LaunchPolicy.StrictLaunch },
            new VgcSettings { DefaultLaunchPolicy = "OfflineLaunch" }));
        Assert.Equal(LaunchPolicy.OfflineLaunch, AgentProgram.ResolveEffectiveLaunchPolicy(
            baseGame with { LaunchPolicy = LaunchPolicy.OfflineLaunch },
            new VgcSettings { DefaultLaunchPolicy = "StrictLaunch" }));
    }

    [Fact]
    public void UpdateDefaultLaunchPolicy_preserves_other_settings_fields_and_schema_version_1()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "settings.json");
        File.WriteAllText(settingsPath, """{"schema_version":1,"default_launch_mode":"MTool","custom_plugin_field":"keep-me"}""");
        var previous = Environment.GetEnvironmentVariable("VGC_SETTINGS_PATH");
        Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", settingsPath);
        try
        {
            VgcSettingsStore.UpdateDefaultLaunchPolicy("OfflineLaunch");
            var loaded = VgcSettingsStore.LoadWithDiagnostics();
            Assert.Equal(VgcSettingsHealthStatus.Healthy, loaded.Status);
            Assert.Equal(1, loaded.Settings.SchemaVersion);
            Assert.Equal("OfflineLaunch", loaded.Settings.DefaultLaunchPolicy);
            Assert.Equal("MTool", loaded.Settings.DefaultLaunchMode);

            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            Assert.Equal("keep-me", doc.RootElement.GetProperty("custom_plugin_field").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_SETTINGS_PATH", previous);
        }
    }

    [Fact]
    public async Task Game_set_launch_policy_cli_updates_only_launch_policy()
    {
        Directory.CreateDirectory(_root);
        var dbPath = Path.Combine(_root, "vgc.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var repo = new GameRepository(factory);
        repo.Create(new GameRecord
        {
            GameId = "policy-cli-game",
            DisplayName = "Original Name",
            SourceRoot = Path.Combine(_root, "src"),
            CacheRoot = Path.Combine(_root, "cache"),
            ExecutablePath = Path.Combine(_root, "src", "Game.exe"),
            WorkingDirectory = Path.Combine(_root, "src"),
            IsPinned = true,
            LaunchModeOverride = GameLaunchModeOverride.MTool
        });

        var exitCode = await AgentProgram.MainAsync(
            ["game-set-launch-policy", "--game-id", "policy-cli-game", "--policy", "OfflineLaunch", "--db-path", dbPath]);

        Assert.Equal(0, exitCode);
        var updated = repo.GetById("policy-cli-game")!;
        Assert.Equal(LaunchPolicy.OfflineLaunch, updated.LaunchPolicy);
        Assert.Equal("Original Name", updated.DisplayName);
        Assert.True(updated.IsPinned);
        Assert.Equal(GameLaunchModeOverride.MTool, updated.LaunchModeOverride);
    }

    [Fact]
    public void Directory_offline_launch_skips_source_probe_even_when_source_deleted_or_changed_and_blocks_if_cache_missing()
    {
        var sourceRoot = Path.Combine(_root, "src");
        var cacheRoot = Path.Combine(_root, "cache");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(cacheRoot);
        var sourceExe = Path.Combine(sourceRoot, "Game.exe");
        var cacheExe = Path.Combine(cacheRoot, "Game.exe");
        File.WriteAllText(sourceExe, "exe");
        File.WriteAllText(cacheExe, "exe");

        var dbPath = Path.Combine(_root, "vgc.db");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var game = new GameRecord
        {
            GameId = "dir-offline-1",
            DisplayName = "Offline Dir",
            SourceRoot = sourceRoot,
            CacheRoot = cacheRoot,
            ExecutablePath = sourceExe,
            ExecutableRelativePath = "Game.exe",
            WorkingDirectory = sourceRoot,
            LaunchPolicy = LaunchPolicy.OfflineLaunch,
            CacheStatus = CacheStatus.Ready,
            SourceRevision = 1,
            CacheRevision = 1
        };
        new GameRepository(factory).Create(game);
        new FileEntryRepository(factory).ReplaceForGame(game.GameId,
        [
            new FileEntryRecord
            {
                GameId = game.GameId,
                RelativePath = "Game.exe",
                SizeBytes = 3,
                ModifiedUtc = DateTimeOffset.UtcNow,
                FileRole = FileRole.Executable,
                SourceRevision = 1,
                CacheRevision = 1
            }
        ]);

        // Modify then delete source directory completely — OfflineLaunch must NOT touch SourceRoot.
        File.WriteAllText(sourceExe, "modified-source-content");
        Directory.Delete(sourceRoot, recursive: true);

        var offlineOutcome = AgentProgram.EnsureFreshIndexForPrepareLaunch(
            factory, game, LaunchPolicy.OfflineLaunch, VerificationPolicy.Fast, CancellationToken.None);

        Assert.Null(offlineOutcome.Error);
        Assert.True(offlineOutcome.OfflineLaunch);
        Assert.NotNull(offlineOutcome.PreloadedFiles);
        Assert.Single(offlineOutcome.PreloadedFiles!);

        // StrictLaunch against deleted source MUST reject with source_unavailable and elevate verification to Standard.
        var strictOutcome = AgentProgram.EnsureFreshIndexForPrepareLaunch(
            factory, game, LaunchPolicy.StrictLaunch, VerificationPolicy.Fast, CancellationToken.None);

        Assert.NotNull(strictOutcome.Error);
        Assert.Equal("source_unavailable", strictOutcome.Error!.Value.Code);
        Assert.Equal(VerificationPolicy.Standard, strictOutcome.EffectiveVerification);

        // If local cache executable is missing, OfflineLaunch must NOT silently pass.
        File.Delete(cacheExe);
        var brokenOffline = AgentProgram.EnsureFreshIndexForPrepareLaunch(
            factory, game, LaunchPolicy.OfflineLaunch, VerificationPolicy.Fast, CancellationToken.None);
        Assert.False(brokenOffline.OfflineLaunch);
    }

    [Fact]
    public async Task Archive_offline_launch_skips_archive_probe_and_strict_launch_rejects_missing_archive()
    {
        var sourceDir = Path.Combine(_root, "nas");
        var cacheRoot = Path.Combine(_root, "cache");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(cacheRoot);
        var archivePath = Path.Combine(sourceDir, "game.zip");
        File.WriteAllText(archivePath, "original-zip");
        var info = new FileInfo(archivePath);
        var cacheExe = Path.Combine(cacheRoot, "Game.exe");
        File.WriteAllText(cacheExe, "exe");

        var marker = new
        {
            ArchivePath = archivePath,
            SizeBytes = info.Length,
            LastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            ExecutableRelativePath = "Game.exe"
        };
        await File.WriteAllTextAsync(Path.Combine(cacheRoot, ".vgc-archive-ready.json"), JsonSerializer.Serialize(marker));

        var game = new GameRecord
        {
            GameId = "archive-offline-1",
            DisplayName = "Archive Offline",
            SourceRoot = sourceDir,
            CacheRoot = cacheRoot,
            ExecutablePath = Path.Combine(sourceDir, "Game.exe"),
            WorkingDirectory = sourceDir,
            CacheStatus = CacheStatus.Ready,
            SourceRevision = 1,
            CacheRevision = 1,
            LaunchPolicy = LaunchPolicy.OfflineLaunch
        };
        var archiveSource = new ArchiveSourceRecord
        {
            GameId = game.GameId,
            ArchivePath = archivePath,
            ExecutableRelativePath = "Game.exe",
            ExpandedBytes = 3,
            FileCount = 1,
            ArchiveSizeBytes = info.Length,
            ArchiveLastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)
        };

        // Change archive size/timestamp on NAS — OfflineLaunch must ignore source change and return OfflineLaunch=true.
        File.WriteAllText(archivePath, "changed-archive-payload-longer");
        var offlineChanged = await ArchiveCachePreparer.PrepareWithProgressAsync(
            game, archiveSource, 0, null, (_, _, _) => throw new InvalidOperationException("Should not extract"),
            CancellationToken.None, launchPolicy: LaunchPolicy.OfflineLaunch);
        Assert.Equal(CacheResultStatus.CacheAlreadyReady, offlineChanged.Status);
        Assert.True(offlineChanged.OfflineLaunch);

        // Delete archive completely — OfflineLaunch still succeeds; StrictLaunch rejects with archive_unavailable.
        File.Delete(archivePath);
        var offlineDeleted = await ArchiveCachePreparer.PrepareWithProgressAsync(
            game, archiveSource, 0, null, (_, _, _) => throw new InvalidOperationException("Should not extract"),
            CancellationToken.None, launchPolicy: LaunchPolicy.OfflineLaunch);
        Assert.Equal(CacheResultStatus.CacheAlreadyReady, offlineDeleted.Status);
        Assert.True(offlineDeleted.OfflineLaunch);

        var strictDeleted = await ArchiveCachePreparer.PrepareWithProgressAsync(
            game, archiveSource, 0, null, (_, _, _) => throw new InvalidOperationException("Should not extract"),
            CancellationToken.None, launchPolicy: LaunchPolicy.StrictLaunch);
        Assert.NotEqual(CacheResultStatus.CacheAlreadyReady, strictDeleted.Status);
        Assert.Equal("archive_unavailable", strictDeleted.ErrorCode);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
