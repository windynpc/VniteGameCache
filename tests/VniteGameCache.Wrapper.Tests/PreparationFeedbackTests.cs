using VniteGameCache.Contracts;
using VniteGameCache.Launching;
using VniteGameCache.Wrapper;

namespace VniteGameCache.Wrapper.Tests;

public sealed class PreparationFeedbackTests
{
    [Fact]
    public async Task Fast_completion_does_not_create_a_window()
    {
        var threshold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = PreparationFeedback.RunAsync(_ => ready.Task, _ => throw new Exception("Unexpected window"),
            CancellationToken.None, (span, token) =>
            {
                Assert.InRange(span.TotalMilliseconds, 1500, 2000);
                return threshold.Task.WaitAsync(token);
            });
        ready.SetResult(42);
        Assert.Equal(42, await result);
    }

    [Fact]
    public async Task Slow_preparation_opens_once_cancel_reaches_current_prepare_and_next_can_complete()
    {
        var threshold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visible = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new TestWindow();
        var prepare = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = PreparationFeedback.RunAsync(token => prepare.Task.WaitAsync(token),
            cancel => { visible.SetResult(cancel); return window; }, CancellationToken.None,
            (_, token) => threshold.Task.WaitAsync(token));

        Assert.False(visible.Task.IsCompleted);
        threshold.SetResult();
        var cancel = await visible.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.True(window.Disposed);
        Assert.Equal(42, await PreparationFeedback.RunAsync(
            token => Task.FromResult(token.IsCancellationRequested ? 0 : 42), null, CancellationToken.None));
    }

    [Fact]
    public void Reads_archive_and_robocopy_by_request_and_defaults_to_indeterminate_without_data()
    {
        var directory = Directory.CreateTempSubdirectory("vgc-preparation-progress-");
        try
        {
            var archive = Guid.NewGuid();
            var copy = Guid.NewGuid();
            var root = directory.FullName;
            Assert.Equal(PreparationProgress.Waiting, PreparationProgress.Read(root, "fixture", archive));
            var archiveFile = Path.Combine(root, $"archive-{archive:N}.progress.json");
            File.WriteAllText(archiveFile, $$"""{"request_id":"{{archive}}","phase":"extracting","percent":37,"is_indeterminate":false}""");
            Assert.Equal(37, PreparationProgress.Read(root, "fixture", archive).Percent);
            Assert.Equal(PreparationProgress.Waiting, PreparationProgress.Read(root, "fixture", copy));
            File.WriteAllText(archiveFile, $$"""{"request_id":"{{archive}}","phase":"extracting","percent":null,"is_indeterminate":true}""");
            Assert.Null(PreparationProgress.Read(root, "fixture", archive).Percent);
            File.WriteAllText(archiveFile, $$"""{"request_id":"{{archive}}","phase":"verifying"}""");
            Assert.Equal("正在校验…", PreparationProgress.Read(root, "fixture", archive).Status);

            var copyDirectory = Directory.CreateDirectory(Path.Combine(root, "robocopy")).FullName;
            var copyFile = Path.Combine(copyDirectory, $"fixture-{copy:N}.robocopy.log.progress.json");
            File.WriteAllText(copyFile, """{"phase":"Copying","copied_bytes":50,"total_bytes":100,"bytes_per_second":20,"estimated_remaining":"00:00:03"}""");
            Assert.Equal(new PreparationProgress("正在复制…", 50, 20, TimeSpan.FromSeconds(3)),
                PreparationProgress.Read(root, "fixture", copy));
            Assert.Equal(PreparationProgress.Waiting, PreparationProgress.Read(root, "other-game", copy));
            Assert.Equal(PreparationProgress.Waiting, PreparationProgress.Read(root, "fixture", Guid.NewGuid()));
            File.WriteAllText(copyFile, """{"phase":"Copying","copied_bytes":0,"total_bytes":0}""");
            var missing = PreparationProgress.Read(root, "fixture", copy);
            Assert.Null(missing.Percent);
            Assert.Null(missing.BytesPerSecond);
            Assert.Null(missing.Remaining);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Missing_cover_and_database_keep_game_title_from_working_directory()
    {
        var root = Directory.CreateTempSubdirectory("vgc-preparation-title-");
        try
        {
            var game = Path.Combine(root.FullName, "Sample Title");
            var artwork = PreparationArtwork.Load(new LaunchRequest
            {
                RequestId = Guid.NewGuid(), GameId = Guid.NewGuid().ToString(),
                ExecutablePath = Path.Combine(game, "Game.exe"), WorkingDirectory = game
            }, Path.Combine(root.FullName, "missing.db"), Path.Combine(root.FullName, "covers"));
            Assert.Equal("Sample Title", artwork.Title);
            Assert.Null(artwork.Cover);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class TestWindow : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
