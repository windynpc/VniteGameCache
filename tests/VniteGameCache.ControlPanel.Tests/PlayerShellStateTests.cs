using VniteGameCache.ControlPanel;

namespace VniteGameCache.ControlPanel.Tests;

public sealed class PlayerShellStateTests
{
    [Fact]
    public void HandoffFolderRoundTripsWithQueueAndRecoversFromMalformedPreferences()
    {
        using var fixture = new PreferencesFixture();
        Assert.Null(PlayerShellState.ReadHandoffFolder(fixture.Path));
        var folder = Path.GetDirectoryName(fixture.Path)!;
        File.WriteAllText(fixture.Path, "{");
        Assert.Null(PlayerShellState.ReadHandoffFolder(fixture.Path));
        PlayerShellState.SaveHandoffFolder(fixture.Path, folder);
        PlayerShellState.SaveTonightQueue(fixture.Path, [new PlayerQueueItem("1", "Fixture")]);
        Assert.Equal(folder, PlayerShellState.ReadHandoffFolder(fixture.Path));
        PlayerShellState.SaveHandoffFolder(fixture.Path, folder);
        Assert.Single(PlayerShellState.ReadTonightQueue(fixture.Path));
        File.WriteAllText(fixture.Path, """{"zscripter_handoff_folder":false}""");
        Assert.Null(PlayerShellState.ReadHandoffFolder(fixture.Path));
    }

    [Fact]
    public void BakeControlsStartUncheckedAndOfferOnlyValidDictionaries()
    {
        var preview = new VniteGameCache.Caching.ZScripterExportPreview("RPG Maker MZ", [], 0, 0, [])
        {
            Translations = [new("A翻译.json", 1, true), new("bad.json", 0, false)]
        };
        var pair = MainForm.BakeControls(preview);
        using var bake = pair.Bake;
        using var dictionaries = pair.Dictionaries;
        Assert.Equal("注入 MTool 词典（实验性 · 仅写入导出 ZIP，不改 PC 缓存与 NAS 原件）", bake.Text);
        Assert.False(bake.Checked);
        Assert.False(dictionaries.Enabled);
        Assert.Equal("A翻译.json", dictionaries.SelectedItem);
        Assert.Single(dictionaries.Items.Cast<string>());
    }

    [Fact]
    public void Player_is_default_and_switching_persists_only_view_preference()
    {
        using var fixture = new PreferencesFixture();
        Assert.Equal(ConsoleView.Player, PlayerShellState.ReadView(fixture.Path));
        File.WriteAllText(fixture.Path, """{"unrelated":true}""");
        var state = new PlayerShellState(ConsoleView.Player);
        state.ToggleView();
        state.SaveView(fixture.Path);
        Assert.Equal(ConsoleView.Expert, PlayerShellState.ReadView(fixture.Path));
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fixture.Path));
        Assert.True(document.RootElement.GetProperty("unrelated").GetBoolean());
        state.ToggleView();
        state.SaveView(fixture.Path);
        Assert.Equal(ConsoleView.Player, PlayerShellState.ReadView(fixture.Path));
    }

    [Fact]
    public void Tray_handles_user_close_but_never_intercepts_explicit_exit_or_shutdown()
    {
        var state = new PlayerShellState(ConsoleView.Player);
        Assert.Equal(ConsoleCloseAction.HideToTray, state.CloseAction(userClosing: true, trayReady: true));
        Assert.Equal(ConsoleCloseAction.Exit, state.CloseAction(userClosing: false, trayReady: true));
        Assert.Equal(ConsoleCloseAction.Exit, state.CloseAction(userClosing: true, trayReady: false));
        state.RequestExit();
        Assert.Equal(ConsoleCloseAction.Exit, state.CloseAction(userClosing: true, trayReady: true));
    }

    [Fact]
    public async Task Queue_runs_only_on_request_in_order_and_cancellation_retains_unfinished_games()
    {
        var queue = new PlayerCacheQueue();
        var seen = new List<string>();
        using var cancel = new CancellationTokenSource();
        Assert.True(queue.Add(new PlayerQueueItem("a", "First")));
        Assert.False(queue.Add(new PlayerQueueItem("A", "Duplicate")));
        Assert.True(queue.Add(new PlayerQueueItem("b", "Second")));
        Assert.True(queue.Add(new PlayerQueueItem("c", "Third")));
        Assert.Empty(seen);
        await queue.RunAsync((item, token) =>
        {
            seen.Add(item.Id);
            Assert.False(queue.Add(new PlayerQueueItem("d", "Concurrent edit")));
            if (item.Id == "a") return Task.FromResult(true);
            cancel.Cancel();
            Assert.True(token.IsCancellationRequested);
            return Task.FromResult(false);
        }, cancel.Token);
        Assert.Equal(new[] { "a", "b" }, seen);
        Assert.Equal(new[] { "b", "c" }, queue.Items.Select(item => item.Id));
        Assert.False(queue.Running);
        queue.Remove(queue.Items[1]);
        Assert.Equal("b", Assert.Single(queue.Items).Id);
    }

    [Fact]
    public void Tonight_queue_persists_to_ui_preferences_and_preserves_unrelated_keys()
    {
        using var fixture = new PreferencesFixture();
        File.WriteAllText(fixture.Path, """{"theme":"dark"}""");
        var items = new[]
        {
            new PlayerQueueItem("g1", "Alpha"),
            new PlayerQueueItem("g2", "Beta", "源目录不可达")
        };

        PlayerShellState.SaveTonightQueue(fixture.Path, items);
        var restored = PlayerShellState.ReadTonightQueue(fixture.Path);

        Assert.Equal(2, restored.Count);
        Assert.Equal("g1", restored[0].Id);
        Assert.Null(restored[0].FailureReason);
        Assert.Equal("g2", restored[1].Id);
        Assert.Equal("源目录不可达", restored[1].FailureReason);
        Assert.Contains("失败：源目录不可达", restored[1].ToString());

        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fixture.Path));
        Assert.Equal("dark", document.RootElement.GetProperty("theme").GetString());
    }

    [Fact]
    public async Task Queue_skips_failed_item_retaining_reason_and_continues_remaining_items()
    {
        var queue = new PlayerCacheQueue();
        queue.Add(new PlayerQueueItem("a", "Alpha"));
        queue.Add(new PlayerQueueItem("b", "Beta"));
        queue.Add(new PlayerQueueItem("c", "Gamma"));
        var visited = new List<(string Id, int Index, int Total)>();

        var summary = await queue.RunWithOutcomesAsync((item, index, total, _) =>
        {
            visited.Add((item.Id, index, total));
            if (item.Id == "b")
            {
                return Task.FromResult(new PlayerQueueItemOutcome(Succeeded: false, Cancelled: false, Reason: "NAS 离线"));
            }

            return Task.FromResult(new PlayerQueueItemOutcome(Succeeded: true));
        }, CancellationToken.None);

        Assert.False(summary.Cancelled);
        Assert.Equal(2, summary.SucceededCount);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(new[] { ("a", 1, 3), ("b", 2, 3), ("c", 3, 3) }, visited);
        var remaining = Assert.Single(queue.Items);
        Assert.Equal("b", remaining.Id);
        Assert.Equal("NAS 离线", remaining.FailureReason);
    }

    [Fact]
    public void Player_local_search_filters_by_name_status_pin_and_launch_policy()
    {
        var items = new[]
        {
            new PlayerCachedDisplayItem("1", "Starlight RPG", "已缓存", "永久固定", "纯本地"),
            new PlayerCachedDisplayItem("2", "Winter Visual Novel", "运行中", "保留至 12-21", "智能"),
            new PlayerCachedDisplayItem("3", "Dungeon Crawler", "已缓存", "", "严格")
        };

        Assert.Equal("1", Assert.Single(PlayerShellState.FilterCachedGames(items, "永久固定")).GameId);
        Assert.Equal("2", Assert.Single(PlayerShellState.FilterCachedGames(items, "12-21")).GameId);
        Assert.Equal("1", Assert.Single(PlayerShellState.FilterCachedGames(items, "纯本地")).GameId);
        Assert.Equal("3", Assert.Single(PlayerShellState.FilterCachedGames(items, "crawler")).GameId);
        Assert.Equal(3, PlayerShellState.FilterCachedGames(items, "   ").Count);
    }

    private sealed class PreferencesFixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vgc-player-preferences-");
        public string Path => System.IO.Path.Combine(directory.FullName, "ui.json");
        public void Dispose() => directory.Delete(recursive: true);
    }
}
