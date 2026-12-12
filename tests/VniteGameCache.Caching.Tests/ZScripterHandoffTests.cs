using System.IO.Compression;
using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed partial class ZScripterHandoffTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("www/", true)]
    public void S05_complete_MZ_exports_selected_payload(string layout, bool deflate)
    {
        using var sample = new Sample(layout);
        sample.Write(layout + "save/file1.rmmzsave", "baseline");
        sample.Write("ManualTransFile.json", "translation");
        sample.Write("patches/patch.json", "patch");
        sample.Write("logs/trace.txt", "log");
        sample.Write("scratch.tmp", "tmp");
        var preview = sample.Service.PreviewExport(sample.Game.GameId, new());
        Assert.True(preview.Ready, string.Join(", ", preview.Issues));
        Assert.Equal("RPG Maker MZ", preview.Engine);
        var gameOnly = sample.Service.Export(sample.Game.GameId, new(), sample.Handoff, outbox: true);
        using (var zip = ZipFile.OpenRead(gameOnly.ZipPath))
        {
            Assert.NotNull(zip.GetEntry(layout + "index.html"));
            Assert.Null(zip.GetEntry(layout + "save/file1.rmmzsave"));
            Assert.Null(zip.GetEntry("ManualTransFile.json"));
            Assert.Null(zip.GetEntry("patches/patch.json"));
            Assert.Null(zip.GetEntry("logs/trace.txt"));
            Assert.Null(zip.GetEntry("scratch.tmp"));
        }

        var all = sample.Service.Export(sample.Game.GameId, new(true, layout + "save", true, deflate), sample.Handoff, outbox: true);
        using (var zip = ZipFile.OpenRead(all.ZipPath))
        {
            Assert.NotNull(zip.GetEntry(layout + "save/file1.rmmzsave"));
            Assert.NotNull(zip.GetEntry("ManualTransFile.json"));
            Assert.NotNull(zip.GetEntry("patches/patch.json"));
        }
        using (var raw = new BinaryReader(File.OpenRead(all.ZipPath)))
        {
            Assert.Equal(0x04034b50u, raw.ReadUInt32());
            raw.BaseStream.Position = 8;
            Assert.Equal(deflate ? 8 : 0, raw.ReadUInt16());
        }
        Assert.NotNull(all.ExportId);
        Assert.True(File.Exists(Path.Combine(sample.State, $"export-{all.ExportId}.json")));
        var savesOnly = sample.Service.Export(sample.Game.GameId, new(false, layout + "save"), sample.Handoff, outbox: true);
        using var saveZip = ZipFile.OpenRead(savesOnly.ZipPath);
        Assert.Equal("file1.rmmzsave", Assert.Single(saveZip.Entries).FullName);
    }

    [Theory]
    [InlineData("System.json")]
    [InlineData("Map002.json")]
    public void S07_missing_core_data_is_rejected_before_output(string missing)
    {
        using var sample = new Sample("www/");
        File.Delete(Path.Combine(sample.Game.CacheRoot, "www", "data", missing));
        var preview = sample.Service.PreviewExport(sample.Game.GameId, new());
        Assert.False(preview.Ready);
        Assert.Contains(preview.Issues, issue => issue.Contains(missing, StringComparison.Ordinal));
        Assert.Throws<IOException>(() => sample.Service.Export(sample.Game.GameId, new(), sample.Handoff, outbox: true));
        Assert.False(Directory.Exists(sample.Handoff));
    }

    [Fact]
    public void RenPy_requires_engine_and_game_scripts()
    {
        using var sample = new Sample(seedMZ: false);
        sample.Write("renpy/__init__.py", "init");
        sample.Write("renpy/bootstrap.py", "bootstrap");
        var preview = sample.Service.PreviewExport(sample.Game.GameId, new());
        Assert.Equal("Ren'Py", preview.Engine);
        Assert.Contains(preview.Issues, issue => issue.Contains("game/"));
        sample.Write("game/script.rpy", "label start:");
        Assert.True(sample.Service.PreviewExport(sample.Game.GameId, new()).Ready);
    }

    private sealed class Sample : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "vgc-zs-" + Guid.NewGuid().ToString("N"));
        private readonly string connectionString;
        public string Handoff => Path.Combine(root, "exchange");
        public string State => Path.Combine(root, "state");
        public GameRecord Game { get; }
        public ZScripterHandoff Service { get; }

        public Sample(string layout = "", bool seedMZ = true)
        {
            var source = Path.Combine(root, "source");
            var cache = Path.Combine(root, "cache");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(cache);
            Game = new GameRecord { GameId = Guid.NewGuid().ToString(), DisplayName = "isolated MZ", CacheRoot = cache,
                SourceRoot = source, ExecutablePath = Path.Combine(source, "Game.exe"), WorkingDirectory = source };
            var options = new DatabaseOptions(Path.Combine(root, "test.db"));
            var factory = new SqliteConnectionFactory(options);
            new MigrationRunner(factory).Initialize();
            new GameRepository(factory).Create(Game);
            using (var database = factory.OpenConnection()) connectionString = database.ConnectionString;
            Service = new ZScripterHandoff(new SqliteConnectionFactory(options with { ReadOnly = true }), State);
            if (!seedMZ) return;
            foreach (var script in new[] { "core", "managers", "objects", "scenes", "sprites", "windows" })
                Write(layout + "js/rmmz_" + script + ".js", new string('x', 512));
            Write(layout + "js/main.js", "main");
            Write(layout + "index.html", "<html></html>");
            Write(layout + "data/System.json", "{}");
            Write(layout + "data/MapInfos.json", "[null,{\"id\":2}]");
            Write(layout + "data/Map002.json", "{}");
        }

        public void Write(string relative, string data)
        {
            var path = Path.Combine(Game.CacheRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, data);
        }

        public void Dispose()
        {
            using var database = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(database);
            Directory.Delete(root, recursive: true);
        }
    }
}
