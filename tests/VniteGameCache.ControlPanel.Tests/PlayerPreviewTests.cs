using System.Collections.Concurrent;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using VniteGameCache.Caching;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel.Tests;

[Collection("Radar UI")]
public sealed class PlayerPreviewTests
{
    private static void Isolated(Action<string> test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            var root = Directory.CreateTempSubdirectory("vgc-preview-");
            string[] keys = ["VGC_DATA_ROOT", "VGC_SETTINGS_PATH", "VGC_DB_PATH"];
            var previous = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(keys[0], root.FullName);
                Environment.SetEnvironmentVariable(keys[1], null);
                Environment.SetEnvironmentVariable(keys[2], null);
                test(root.FullName);
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally
            {
                foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
                SqliteConnection.ClearAllPools();
                root.Delete(true);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        failure?.Throw();
    }

    [Theory]
    [InlineData(@"\\offline.invalid\share", "game.exe")]
    [InlineData(@"\\?\C:\games", "game.exe")]
    [InlineData(@"\\.\C:\games", "game.exe")]
    [InlineData(@"C:\games", @"..\game.exe")]
    [InlineData(@"C:\games", @"C:\other.exe")]
    [InlineData(@"C:\games", @"\\offline.invalid\share\game.exe")]
    [InlineData(@"C:\games", @"NUL.exe")]
    [InlineData(@"C:\games", @"file:stream.exe")]
    [InlineData(@"C:\games", @"a. \game.exe")]
    [InlineData("", "game.exe")]
    public void Invalid_paths_never_reach_drive_or_attributes(string cache, string exe)
    {
        var calls = new List<string>();
        var files = new PlayerPreviewFiles(d => { calls.Add(d); return null; }, p => { calls.Add(p); return 0; });
        Assert.Null(files.Executable(cache, exe));
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(@"\Device\Mup\offline.invalid\share")]
    [InlineData(@"\Device\LanmanRedirector\;Z:000\offline.invalid\share")]
    [InlineData(@"\??\UNC\offline.invalid\share")]
    [InlineData(@"\??\Z:\games")]
    public void Reject_redirectors_before_attributes(string target)
    {
        var probes = new List<string>();
        var files = new PlayerPreviewFiles(_ => target, p => { probes.Add(p); return 0; });
        Assert.Null(files.Executable(@"Z:\games", "game.exe"));
        Assert.Empty(probes);
    }

    [Theory]
    [InlineData("games")]
    [InlineData("bin")]
    [InlineData("game.exe")]
    public void Stop_at_first_link(string link)
    {
        var probes = new List<string>();
        var files = new PlayerPreviewFiles(attributes: p =>
        {
            probes.Add(p);
            return Path.GetFileName(p) == link ? FileAttributes.ReparsePoint : FileAttributes.Directory;
        });
        Assert.Null(files.Executable(@"C:\games", @"bin\game.exe"));
        Assert.Equal(link, Path.GetFileName(probes.Last()));
    }

    [Fact]
    public void Cover_priority_corruption_no_locks_and_local_icon() => Isolated(root =>
    {
        var files = new PlayerPreviewFiles();
        var first = Path.Combine(root, "front.png");
        var second = Path.Combine(root, "game.png");
        using (var bitmap = new Bitmap(7, 8)) bitmap.Save(first, ImageFormat.Png);
        using (var bitmap = new Bitmap(9, 8)) bitmap.Save(second, ImageFormat.Png);
        using var a = files.Artwork(root, "front", "game", "", "");
        Assert.Equal(7, a!.Width);
        File.WriteAllText(first, "broken");
        using var b = files.Artwork(root, "front", "game", "", "");
        Assert.Equal(9, b!.Width);
        File.Delete(second);
        Assert.Equal(8, b.Height);
        var exe = Path.Combine(root, "fixture.exe");
        File.Copy(Environment.ProcessPath!, exe);
        using var icon = files.Artwork(root, "../invalid", "", root, "fixture.exe");
        Assert.NotNull(icon);
        File.Delete(exe);
        using var card = PlayerPreviewReader.Placeholder("示例", "Unity", true);
        Assert.Equal(new Size(116, 156), card.Size);
    });

    private static T Field<T>(MainForm form, string name) =>
        (T)typeof(MainForm).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;

    private static void Until(Func<bool> predicate)
    {
        Assert.True(SpinWait.SpinUntil(() => { Application.DoEvents(); return predicate(); }, 5000));
    }

    [Fact]
    public void Player_selection_with_unreachable_source_uses_only_fixture_and_releases_on_dispose() => Isolated(root =>
    {
        Directory.CreateDirectory(VgcPaths.DataDirectory);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcPaths.DatabasePath));
        new MigrationRunner(factory).Initialize();
        using var form = new MainForm([], useTray: false);
        var preview = Field<PlayerPreview>(form, "_preview");
        var calls = new ConcurrentQueue<string>();
        var reader = new PlayerPreviewReader(new PlayerPreviewFiles(attributes: path =>
        {
            calls.Enqueue(path);
            if (!root.StartsWith(path, StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException();
            return File.GetAttributes(path);
        }));
        preview.LoadPreview = reader.Load;
        const string source = @"\\offline.invalid\share\sample";
        var rows = Field<List<MainForm.GameRow>>(form, "_allRows");
        rows.Add(new("", "A", "one", "", ManagementIntent.Managed, "独立", "", "已缓存", "", "",
            "直接", 1, "", source, "", source + @"\game.exe", "", "", PreviewExecutable: "game.exe"));
        rows.Add(rows[0] with { Name = "B", GameId = "two", CacheRoot = source, LaunchPolicy = "纯本地" });
        typeof(MainForm).GetMethod("RefreshPlayerCachedList", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
        Field<ListBox>(form, "_cachedGames").SelectedIndex = 1;
        Until(() => preview.Cover.Image != null);
        Assert.StartsWith("B", preview.Summary.Text);
        Assert.Contains("离线", preview.Summary.Text);
        Assert.Contains("存档配置 0", preview.Summary.Text);
        Assert.Contains(VgcPaths.DatabasePath, calls);
        Assert.DoesNotContain(calls, p => p.StartsWith(@"\\"));
        var image = preview.Cover.Image!;
        form.Dispose();
        Assert.Throws<ArgumentException>(() => image.Width);
    });

    [Fact]
    public void Summary_uses_index_and_metadata_without_inspecting_archive_contents() => Isolated(root =>
    {
        Directory.CreateDirectory(VgcPaths.DataDirectory);
        var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcPaths.DatabasePath));
        new MigrationRunner(factory).Initialize();
        var id = Guid.NewGuid().ToString();
        var cache = Path.Combine(root, "cache");
        var save = Directory.CreateDirectory(Path.Combine(root, "save")).FullName;
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = id, DisplayName = "Fixture", SourceRoot = Path.Combine(root, "source"),
            CacheRoot = cache, WorkingDirectory = cache, ExecutablePath = Path.Combine(cache, "test.exe")
        });
        new FileEntryRepository(factory).UpsertMany([new FileEntryRecord
            { GameId = id, RelativePath = "UnityPlayer.dll", SizeBytes = 3, ModifiedUtc = DateTimeOffset.UtcNow }]);
        var profile = new SaveProfileService(factory).AddOrUpdate(new(id, "Fixture",
            SaveProfileSourceType.Absolute, save, Path.Combine(root, "backup")));
        var key = profile.SaveProfileId;
        Directory.CreateDirectory(SaveRadar.SnapshotRoot(key));
        var name = $"auto-{DateTime.UtcNow.Ticks:D19}-{new string('A', 64)}.zip";
        File.WriteAllText(Path.Combine(SaveRadar.SnapshotRoot(key), name), "unreadable archive");
        File.WriteAllText(SaveRadar.TimelineMetaPath(key), System.Text.Json.JsonSerializer.Serialize(new
        {
            schema_version = 1, entries = new Dictionary<string, object> { [name] = new { pinned = true } }
        }));
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
        var bundle = Directory.CreateDirectory(Path.Combine(root, "local-patches", digest, "bundle-test"));
        File.WriteAllText(Path.Combine(bundle.FullName, "manifest.json"),
            System.Text.Json.JsonSerializer.Serialize(new { GameId = id, Purpose = "bundle-" }));
        var reader = new PlayerPreviewReader(new PlayerPreviewFiles());
        var game = new PreviewGame(id, "", "Fixture", "", "", "", 0, "", "", "", "", "", false);
        var result = reader.Load(game, CancellationToken.None);
        using var image = result.Image;
        Assert.Contains("Unity", result.Summary);
        Assert.Contains("存档配置 1 · 时间线快照 1 · 固定 1", result.Summary);
        Assert.Contains("版本与完整性未核验", result.Summary);
        Assert.DoesNotContain("可还原", result.Summary);
    });

    [Fact]
    public void Late_and_closed_results_are_disposed_without_replacing_latest() => Isolated(root =>
    {
        using var preview = new PlayerPreview();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var stale = new Bitmap(1, 1);
        var current = new Bitmap(2, 2);
        var closed = new Bitmap(3, 3);
        preview.LoadPreview = (game, _) =>
        {
            if (game.Id == "current") return new("current", current);
            started.Set();
            release.Wait(5000);
            return new("late", game.Id == "late" ? stale : closed);
        };
        var item = new PreviewGame("late", "", "A", "", "", "", 0, "", "", "", "", "", false);
        preview.Request(item);
        Assert.True(started.Wait(3000));
        preview.Request(item with { Id = "current" });
        Until(() => preview.Cover.Image == current);
        release.Set();
        Until(() => Released(stale));
        Assert.Same(current, preview.Cover.Image);
        started.Reset();
        release.Reset();
        preview.Request(item with { Id = "closed" });
        Assert.True(Released(current));
        Assert.True(started.Wait(3000));
        preview.Dispose();
        release.Set();
        Until(() => Released(closed));

        static bool Released(Bitmap image)
        {
            try { _ = image.Width; return false; }
            catch (ArgumentException) { return true; }
        }
    });
}
