using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class CacheVerificationPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vgc-verify-policy-" + Guid.NewGuid().ToString("N"));

    public CacheVerificationPolicyTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            CacheStaging.DeleteUnlinkedTree(_root);
        }
    }

    [Fact]
    public void Hot_launch_and_post_write_catch_missing_engine_critical_json_even_when_old_index_marked_config()
    {
        var source = Path.Combine(_root, "src");
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(Path.Combine(source, "data"));
        Directory.CreateDirectory(Path.Combine(cache, "data"));
        File.WriteAllText(Path.Combine(source, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(source, "data", "System.json"), "{\"title\":\"ok\"}");
        File.WriteAllText(Path.Combine(cache, "Game.exe"), "exe");

        var plan = new CopyPlan(
            "g-1", source, cache, 1, 1, false, "test", 2, 17, "Game.exe", VerificationPolicy.Fast);
        // Simulate legacy SQLite index where data/System.json was stored as FileRole.Config.
        var now = DateTimeOffset.UtcNow;
        var files = new[]
        {
            new FileEntryRecord { GameId = "g-1", RelativePath = "Game.exe", SizeBytes = 3, ModifiedUtc = now, FileRole = FileRole.Executable },
            new FileEntryRecord { GameId = "g-1", RelativePath = "data/System.json", SizeBytes = 14, ModifiedUtc = now, FileRole = FileRole.Config }
        };

        var verifier = new CacheVerifier();
        verifier.WriteReadyMarker(plan);

        // Hot launch must still catch missing data/System.json despite valid ready marker.
        var hotError = Assert.Throws<CacheException>(() => verifier.Verify(plan, files, allowReadyMarkerShortcut: true));
        Assert.Equal("cache_critical_file_missing", hotError.Code);

        // Post-write must also fail when data/System.json is missing.
        var postError = Assert.Throws<CacheException>(() => verifier.Verify(plan, files, allowReadyMarkerShortcut: false));
        Assert.Equal("cache_file_count_mismatch", postError.Code);
    }

    [Fact]
    public void Post_write_verification_never_shortcuts_on_existing_ready_marker()
    {
        var source = Path.Combine(_root, "src2");
        var cache = Path.Combine(_root, "cache2");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(source, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(source, "data.pak"), "12345678");
        File.WriteAllText(Path.Combine(cache, "Game.exe"), "exe");
        // Intentionally omit data.pak in cache, while leaving a valid ready marker.

        var plan = new CopyPlan(
            "g-2", source, cache, 1, 1, true, "test", 2, 11, "Game.exe", VerificationPolicy.Fast);
        var now = DateTimeOffset.UtcNow;
        var files = new[]
        {
            new FileEntryRecord { GameId = "g-2", RelativePath = "Game.exe", SizeBytes = 3, ModifiedUtc = now, FileRole = FileRole.Executable },
            new FileEntryRecord { GameId = "g-2", RelativePath = "data.pak", SizeBytes = 8, ModifiedUtc = now, FileRole = FileRole.ImmutableGameData }
        };

        var verifier = new CacheVerifier();
        verifier.WriteReadyMarker(plan);

        // Post-write verification ignores ready marker and catches missing data.pak.
        var error = Assert.Throws<CacheException>(() => verifier.Verify(plan, files, allowReadyMarkerShortcut: false));
        Assert.Equal("cache_file_count_mismatch", error.Code);
    }

    [Fact]
    public void Full_verification_detects_same_size_content_corruption()
    {
        var source = Path.Combine(_root, "src3");
        var cache = Path.Combine(_root, "cache3");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(source, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(source, "data.pak"), "ABCDEFGH");
        File.WriteAllText(Path.Combine(cache, "Game.exe"), "exe");
        File.WriteAllText(Path.Combine(cache, "data.pak"), "ZZZZZZZZ"); // same length, corrupted content

        var plan = new CopyPlan(
            "g-3", source, cache, 1, 1, true, "test", 2, 11, "Game.exe", VerificationPolicy.Full);
        var now = DateTimeOffset.UtcNow;
        var files = new[]
        {
            new FileEntryRecord { GameId = "g-3", RelativePath = "Game.exe", SizeBytes = 3, ModifiedUtc = now, FileRole = FileRole.Executable },
            new FileEntryRecord { GameId = "g-3", RelativePath = "data.pak", SizeBytes = 8, ModifiedUtc = now, FileRole = FileRole.ImmutableGameData }
        };

        var verifier = new CacheVerifier();
        var error = Assert.Throws<CacheException>(() => verifier.Verify(plan, files, allowReadyMarkerShortcut: false));
        Assert.Equal("cache_file_hash_mismatch", error.Code);
        File.Delete(Path.Combine(source,"data.pak"));
        var unavailable = Assert.Throws<CacheException>(() => verifier.Verify(plan, files, false));
        Assert.Equal("cache_hash_baseline_missing", unavailable.Code);
        verifier.Verify(plan, [files[0], files[1] with { RelativePath = "data/save/slot.json", FileRole = FileRole.Save },
            files[1] with { RelativePath = "data/System.json", FileRole = FileRole.Excluded }], false);
    }

    [Fact]
    public void DeleteUnlinkedTree_clears_readonly_attributes_on_previous_archive_cache()
    {
        var previous = Path.Combine(_root, ".vgc-archive-previous");
        Directory.CreateDirectory(Path.Combine(previous, "sub"));
        var readOnlyFile = Path.Combine(previous, "sub", "locked.dat");
        File.WriteAllText(readOnlyFile, "readonly-content");
        File.SetAttributes(readOnlyFile, File.GetAttributes(readOnlyFile) | FileAttributes.ReadOnly);

        var deletedBytes = CacheStaging.DeleteUnlinkedTree(previous);

        Assert.NotNull(deletedBytes);
        Assert.False(Directory.Exists(previous));
    }
}
