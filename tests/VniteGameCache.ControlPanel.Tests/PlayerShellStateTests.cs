using VniteGameCache.ControlPanel;

namespace VniteGameCache.ControlPanel.Tests;

public sealed class PlayerShellStateTests
{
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

    private sealed class PreferencesFixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("vgc-player-preferences-");
        public string Path => System.IO.Path.Combine(directory.FullName, "ui.json");
        public void Dispose() => directory.Delete(recursive: true);
    }
}
