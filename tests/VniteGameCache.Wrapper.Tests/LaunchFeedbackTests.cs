using Microsoft.Data.Sqlite;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;
using VniteGameCache.Launching;
using VniteGameCache.Wrapper;

namespace VniteGameCache.Wrapper.Tests;

public sealed class LaunchFeedbackTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"vgc-recipe-{Guid.NewGuid():N}");

    [Fact]
    public void Successful_recipe_survives_fallback_and_is_reused_until_invalidated()
    {
        Directory.CreateDirectory(root);
        var game = new GameRecord
        {
            GameId = "fixture", DisplayName = "Fixture", SourceRoot = root, CacheRoot = root,
            WorkingDirectory = root, ExecutablePath = Path.Combine(root, "Game.exe"),
            LaunchModeOverride = GameLaunchModeOverride.MTool, LastCacheRefreshUtc = DateTimeOffset.UtcNow
        };
        var factory = new SqliteConnectionFactory(new DatabaseOptions(Path.Combine(root, "vgc.db")));
        new MigrationRunner(factory).Initialize();
        new GameRepository(factory).Create(game);
        var candidates = new LaunchCandidateRepository(factory);
        var target = new GameLaunchCandidateRecord
        {
            CandidateId = "target", GameId = game.GameId, RelativePath = "Game.exe",
            CandidateType = LaunchCandidateType.Executable, CandidateRole = LaunchCandidateRole.MToolTarget
        };
        candidates.Upsert(target);
        File.WriteAllText(game.ExecutablePath, "fixture");
        var recipe = LaunchRecipeSelection.Capture(root, game.ExecutablePath, game, [target]);
        Assert.NotNull(recipe);
        var history = new LaunchHistoryRepository(factory);
        var first = Result(true, 0);
        var successful = new LaunchFeedback
        {
            Preparation = "CacheAlreadyReady", PreferredMode = VgcLaunchMode.MTool,
            Plan = Plan(VgcLaunchMode.MTool), Recipe = recipe
        };
        var timestamp = DateTimeOffset.UtcNow;
        var runtime = new WrapperRuntimeRepository(factory);
        var session = new WrapperRuntimeSession(game.GameId, first.RequestId.ToString(), 1234, timestamp);
        Assert.True(runtime.Start(session));
        history.Record(game.GameId, first.RequestId, timestamp, "MTool", null, null, successful.Create(null));
        Assert.Equal(session, Assert.Single(runtime.ListRunning(game.GameId)));
        Assert.True(runtime.Complete(session));
        Assert.Contains("会话已结束", history.Latest(game.GameId)!.Line);
        history.Record(game.GameId, first.RequestId, timestamp, "MTool", 0, null, successful.Create(first));
        var learned = history.LastSuccess(game.GameId, "MTool");
        Assert.Equal(recipe, learned!.Value.Recipe);
        Assert.Equal(game.ExecutablePath, LaunchPreflight.Decide(factory, game, VgcLaunchMode.MTool, false, out _)?.Path);
        Assert.Equal(first.RequestId.ToString(), Assert.Single(candidates.ListByGame(game.GameId)).LastLaunchSessionId);
        Assert.Equal(game.ExecutablePath, LaunchRecipeSelection.Select(root, game, [target], VgcLaunchMode.MTool, learned.Value.Recipe)?.Path);

        var fallback = new LaunchFeedback
        {
            Preparation = "CacheAlreadyReady", PreferredMode = VgcLaunchMode.MTool,
            Plan = Plan(VgcLaunchMode.Direct), Recipe = recipe
        };
        var second = Result(true, 0);
        history.Record(game.GameId, second.RequestId, timestamp.AddSeconds(1), "Direct", 0, null, fallback.Create(second));
        Assert.Equal(learned, history.LastSuccess(game.GameId));
        Assert.Null(history.LastSuccess(game.GameId, "Direct"));
        Assert.Contains("降级为直接启动", history.Latest(game.GameId)!.Line);
        Assert.Equal("测试降级原因", history.Latest(game.GameId)!.Diagnostic);

        var other = Path.Combine(root, "Explicit.exe");
        File.WriteAllText(other, "explicit");
        var explicitlyChosen = target with { RelativePath = "Explicit.exe", UserConfirmed = true, IsPrimary = true };
        Assert.Equal(other, LaunchRecipeSelection.Select(root, game, [target, explicitlyChosen], VgcLaunchMode.MTool, recipe)?.Path);
        Assert.Null(LaunchRecipeSelection.Select(root, game with { LastCacheRefreshUtc = timestamp.AddMinutes(1) },
            [target], VgcLaunchMode.MTool, recipe));
        File.Delete(game.ExecutablePath);
        Assert.Null(LaunchRecipeSelection.Select(root, game, [target], VgcLaunchMode.MTool, recipe));
        File.WriteAllText(other, "fallback executable");
        var resolved = new LaunchPreferenceResolver().Resolve(game.GameId, other, root,
            new VgcSettings { DefaultLaunchMode = "Direct" });
        Assert.Equal(other, resolved.TrackedExecutablePath);
    }

    [Theory]
    [InlineData("CacheAlreadyReady", true, 0, true, "SSD 缓存命中 → MTool 启动 → 游戏已退出")]
    [InlineData("Success", true, 0, true, "冷缓存准备完成 → MTool 启动 → 游戏已退出")]
    [InlineData(null, false, 50, false, "缓存准备已取消")]
    [InlineData("Success", false, 30, false, "冷缓存准备完成 → 启动失败")]
    public void Receipt_reports_the_observed_outcome(string? preparation, bool success, int code, bool resolved, string expected)
    {
        var feedback = new LaunchFeedback
        {
            Preparation = preparation, PreferredMode = VgcLaunchMode.MTool, Plan = resolved ? Plan(VgcLaunchMode.MTool) : null
        };
        Assert.Equal(expected, feedback.Create(Result(success, code)).Line);
    }

    [Fact]
    public void Receipt_marks_offline_launch_only_when_offline_flag_is_true()
    {
        var offline = new LaunchFeedback
        {
            Preparation = "CacheAlreadyReady",
            OfflineLaunch = true,
            PreferredMode = VgcLaunchMode.MTool,
            Plan = Plan(VgcLaunchMode.MTool)
        };
        Assert.Equal("纯本地 SSD 缓存命中（未检查源更新） → MTool 启动 → 游戏已退出", offline.Create(Result(true, 0)).Line);

        var normal = new LaunchFeedback
        {
            Preparation = "CacheAlreadyReady",
            OfflineLaunch = false,
            PreferredMode = VgcLaunchMode.Direct,
            Plan = Plan(VgcLaunchMode.Direct)
        };
        Assert.Equal("SSD 缓存命中 → 直接启动 → 游戏已退出", normal.Create(Result(true, 0)).Line);
    }

    [Theory]
    [InlineData(null, "SSD 缓存命中 → 直接启动 → 游戏已退出")]
    [InlineData("created", "SSD 缓存命中 → 直接启动 → 游戏已退出 → 存档已快照")]
    [InlineData("unchanged", "SSD 缓存命中 → 直接启动 → 游戏已退出 → 存档无变化")]
    [InlineData("skipped:前端覆盖重叠或未知", "SSD 缓存命中 → 直接启动 → 游戏已退出 → 存档快照已跳过（前端覆盖重叠或未知）")]
    public void Receipt_appends_save_snapshot_notice_only_when_configured(string? snapshotStatus, string expected)
    {
        var feedback = new LaunchFeedback
        {
            Preparation = "CacheAlreadyReady",
            PreferredMode = VgcLaunchMode.Direct,
            Plan = Plan(VgcLaunchMode.Direct),
            SaveNotice = LaunchFeedback.FormatSaveSnapshotNotice(snapshotStatus)
        };

        Assert.Equal(expected, feedback.Create(Result(true, 0)).Line);
    }

    private static LaunchResult Result(bool success, int code) =>
        new() { GameId = "fixture", RequestId = Guid.NewGuid(), Success = success, ExitCode = code };

    private static ResolvedLaunchPlan Plan(VgcLaunchMode mode) =>
        new(mode, new LaunchProcessSpec("Game.exe", ".", []), [], "Game.exe", false, false, false, [], "测试降级原因");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
