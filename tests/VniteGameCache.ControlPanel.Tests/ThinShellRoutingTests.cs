using VniteGameCache.Contracts;
using VniteGameCache.Persistence;
using VniteGameCache.ControlPanel;

namespace VniteGameCache.ControlPanel.Tests;

public sealed class ThinShellRoutingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vgc-thin-shell-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(GameLaunchModeOverride.Inherit, true, "跟随默认(MTool)")]
    [InlineData(GameLaunchModeOverride.Direct, false, "直接启动")]
    public void MTool_filter_respects_game_override(GameLaunchModeOverride mode, bool included, string label)
    {
        var item = new ThinShellCandidate("id", "v", "Game", ThinShellRouteKind.LegacyShared, mode, VgcLaunchMode.MTool, "", false);
        Assert.Equal(label, item.LaunchMode);
        Assert.Equal(included, ThinShellRouting.FilterCandidates([item], "未迁 MTool 游戏").Contains(item));
    }

    [Fact]
    public void Withdrawal_only_removes_matching_pending_payload()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, ThinShellRouting.BuildRequestFileName("test"));
        File.WriteAllText(path, "other");
        ThinShellRouting.TryWithdrawRequest(path, "mine");
        Assert.Equal("other", File.ReadAllText(path));
        ThinShellRouting.TryWithdrawRequest(path, "other");
        Assert.False(File.Exists(path));
        ThinShellRouting.TryWithdrawRequest(path, "other");
    }

    [Fact]
    public void ScanRoute_detects_v2_v1_legacy_and_invalid_ids()
    {
        var v2Id = "11111111-2222-3333-4444-555555555555";
        var v1Id = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var legacyId = "12345678-1234-1234-1234-123456789abc";

        var v2Path = ThinShellRouting.ThinLauncherPath(_root, v2Id);
        Directory.CreateDirectory(Path.GetDirectoryName(v2Path)!);
        File.WriteAllText(v2Path, "thin");

        var v1Path = ThinShellRouting.V1WrapperPath(_root, v1Id);
        Directory.CreateDirectory(Path.GetDirectoryName(v1Path)!);
        File.WriteAllText(v1Path, "v1");

        Assert.Equal(ThinShellRouteKind.V2Thin, ThinShellRouting.ScanRoute(_root, v2Id.ToUpperInvariant()));
        Assert.Equal(ThinShellRouteKind.V1Copy, ThinShellRouting.ScanRoute(_root, v1Id));
        Assert.Equal(ThinShellRouteKind.LegacyShared, ThinShellRouting.ScanRoute(_root, legacyId));
        Assert.Equal(ThinShellRouteKind.NotVniteManaged, ThinShellRouting.ScanRoute(_root, ""));
        Assert.Equal(ThinShellRouteKind.NotVniteManaged, ThinShellRouting.ScanRoute(_root, "not-a-guid"));
        Assert.Equal(ThinShellRouteKind.NotVniteManaged, ThinShellRouting.ScanRoute(_root, "00000000-0000-0000-0000-000000000000"));
    }

    [Fact]
    public void FilterCandidates_supports_unmigrated_mtool_filter_and_space_estimation()
    {
        var items = new[]
        {
            new ThinShellCandidate("g1", "11111111-1111-1111-1111-111111111111", "Alpha MTool", ThinShellRouteKind.LegacyShared, GameLaunchModeOverride.MTool, VgcLaunchMode.Direct, "已缓存", false),
            new ThinShellCandidate("g2", "22222222-2222-2222-2222-222222222222", "Beta Direct", ThinShellRouteKind.LegacyShared, GameLaunchModeOverride.Direct, VgcLaunchMode.Direct, "未缓存", false),
            new ThinShellCandidate("g3", "33333333-3333-3333-3333-333333333333", "Gamma MTool V2", ThinShellRouteKind.V2Thin, GameLaunchModeOverride.MTool, VgcLaunchMode.Direct, "已缓存", false)
        };

        var unmigratedMTool = ThinShellRouting.FilterCandidates(items, "未迁 MTool 游戏");
        Assert.Single(unmigratedMTool);
        Assert.Equal("g1", unmigratedMTool[0].GameId);

        var unmigratedAll = ThinShellRouting.FilterCandidates(items, "未迁 v2 游戏");
        Assert.Equal(2, unmigratedAll.Count);

        var migratedV2 = ThinShellRouting.FilterCandidates(items, "已迁 v2 薄壳");
        Assert.Single(migratedV2);
        Assert.Equal("g3", migratedV2[0].GameId);

        Assert.Equal(117 * 3, ThinShellRouting.EstimateSpaceKiB(3));
    }

    [Fact]
    public void Request_and_result_filenames_and_payloads_pair_by_request_id()
    {
        var reqId = "0123456789abcdef0123456789abcdef";
        Assert.Equal($"per-game-wrapper-{reqId}-request.json", ThinShellRouting.BuildRequestFileName(reqId));
        Assert.Equal($"per-game-wrapper-{reqId}-result.json", ThinShellRouting.BuildResultFileName(reqId));

        var payload = ThinShellRouting.BuildRequestPayload(reqId, "migrate", "11111111-2222-3333-4444-555555555555", "v2");
        Assert.Contains("\"route\": \"v2\"", payload);
        Assert.Contains(reqId, payload);

        var parsed = ThinShellRouting.ParseResult("""{"request_id":"0123456789abcdef0123456789abcdef","success":true,"ok":true,"status":"migrated","route":"v2","has_backup":true}""");
        Assert.True(parsed.Success);
        Assert.Equal(reqId, parsed.RequestId);
        Assert.Equal("v2", parsed.Route);
        Assert.True(parsed.HasBackup);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
