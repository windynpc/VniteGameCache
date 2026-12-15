using System.Diagnostics;
using Microsoft.Data.Sqlite;
using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent.Tests;

public sealed class SaveRadarWorkerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vgc-save-radar-worker-" + Guid.NewGuid().ToString("N"));

    public SaveRadarWorkerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<string> Command(string root, string db, int expected, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["VGC_DATA_ROOT"] = root;
        start.ArgumentList.Add(typeof(AgentProgram).Assembly.Location);
        foreach (var arg in args.Concat(["--db-path", db])) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == expected, await error);
        return await output;
    }

    [Fact]
    public async Task ZScripterBakeCliPreviewsExportsAndRejectsTraversal()
    {
        var data = Path.Combine(_root, "isolated");
        var db = Path.Combine(_root, "fixture.db");
        var id = Guid.NewGuid().ToString();
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(Path.Combine(cache, "js"));
        Directory.CreateDirectory(Path.Combine(cache, "data"));
        foreach (var script in new[] { "core", "managers", "objects", "scenes", "sprites", "windows" })
            File.WriteAllText(Path.Combine(cache, "js", $"rmmz_{script}.js"), "body");
        File.WriteAllText(Path.Combine(cache, "index.html"), "body");
        File.WriteAllText(Path.Combine(cache, "js/main.js"), "main");
        File.WriteAllText(Path.Combine(cache, "data/MapInfos.json"), "[null]");
        var system = Path.Combine(cache, "data/System.json");
        File.WriteAllText(system, """{"gameTitle":"before"}""");
        File.WriteAllText(Path.Combine(cache, "A翻译.json"), """{"before":"after"}""");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(db));
        new MigrationRunner(factory).Initialize();
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = id, DisplayName = "Fixture", SourceRoot = Path.Combine(_root, "absent"),
            CacheRoot = cache, WorkingDirectory = cache, ExecutablePath = Path.Combine(cache, "Game.exe")
        });
        SqliteConnection.ClearAllPools();
        var output = Path.Combine(_root, "export");
        await Command(data, db, 20, "zscripter-preview", "--game-id", id, "--bake-mtool", "../A翻译.json");
        foreach (var verb in new[] { "zscripter-preview", "zscripter-export-preview", "zscripter-export" })
        {
            var json = await Command(data, db, 0, verb, "--game-id", id, "--bake-mtool", "A翻译.json", "--output-directory", output);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            Assert.Equal(1, doc.RootElement.GetProperty("replacements").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("affected_files").GetInt32());
            if (verb != "zscripter-export") Assert.False(Directory.Exists(output));
        }
        using var zip = System.IO.Compression.ZipFile.OpenRead(Assert.Single(Directory.GetFiles(output)));
        using var input = new StreamReader(zip.GetEntry("data/System.json")!.Open());
        Assert.Contains("after", input.ReadToEnd());
        Assert.Contains("before", File.ReadAllText(system));
    }

    [Fact]
    public async Task PatchCommandsReadOnlyThenBackupAndExplicitRestore()
    {
        var data = Path.Combine(_root, "isolated");
        var db = Path.Combine(_root, "test.db");
        var id = Guid.NewGuid().ToString();
        await Command(data, db, 10, "cache-diff", "--game-id", id);
        Assert.False(Directory.Exists(data));
        Assert.False(File.Exists(db));
        var cache = Path.Combine(_root, "cache");
        var mods = Directory.CreateDirectory(Path.Combine(cache, "mods")).FullName;
        var path = Path.Combine(mods, "extra.txt");
        File.WriteAllText(path, "local");
        var factory = new SqliteConnectionFactory(new DatabaseOptions(db));
        new MigrationRunner(factory).Initialize();
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = id, DisplayName = "Fixture", SourceRoot = Path.Combine(_root, "absent"),
            CacheRoot = cache, WorkingDirectory = cache, ExecutablePath = Path.Combine(cache, "Game.exe"), CacheStatus = CacheStatus.Ready
        });
        new FileEntryRepository(factory).UpsertMany([new FileEntryRecord
        {
            GameId = id, RelativePath = "Game.exe", ModifiedUtc = DateTimeOffset.UtcNow, SizeBytes = 3
        }]);
        SqliteConnection.ClearAllPools();
        var original = File.ReadAllBytes(db);
        var paths = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order().ToArray();
        Assert.Contains("LocalPatchOrMod", await Command(data, db, 0, "cache-diff", "--game-id", id));
        Assert.Equal(paths, Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal(original, File.ReadAllBytes(db));
        Assert.False(Directory.Exists(data));
        Assert.Contains("bundle-", await Command(data, db, 0, "patch-backup", "--game-id", id));
        File.Delete(path);
        await Command(data, db, 10, "patch-restore", "--game-id", id);
        Assert.False(File.Exists(path));
        Assert.Contains("before-", await Command(data, db, 0, "patch-restore", "--game-id", id, "--confirm"));
        Assert.Equal("local", File.ReadAllText(path));
        var note = Path.Combine(cache, "notes.txt");
        File.WriteAllText(note, "extra");
        string[] select = ["patch-backup", "--game-id", id, "--file", "mods/extra.txt", "--file"];
        await Command(data, db, 10, select);
        await Command(data, db, 10, [.. select, "../outside"]);
        await Command(data, db, 0, [.. select, "notes.txt"]);
        File.Delete(path);
        File.Delete(note);
        await Command(data, db, 0, "patch-restore", "--game-id", id, "--confirm");
        Assert.Equal("local", File.ReadAllText(path));
        Assert.Equal("extra", File.ReadAllText(note));
        Assert.Equal(original, File.ReadAllBytes(db));
    }

    [Fact]
    public async Task ReadOnlyCommandsNeverInitializeMissingStore()
    {
        var root = Path.Combine(_root, "absent");
        var db = Path.Combine(root, "db");
        Assert.Equal("[]", (await Command(root, db, 0, "save-scan-existing", "--game-id", "x")).Trim());
        Assert.Equal("[]", (await Command(root, db, 0, "save-timeline", "--profile-id", "x")).Trim());
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Standalone_game_without_frontend_bindings_runs_auto_snapshot_instead_of_unknown_skip()
    {
        var dataRoot = Path.Combine(_root, "data-root");
        var dbPath = Path.Combine(_root, "standalone.db");
        var cacheRoot = Path.Combine(_root, "cache", "game");
        var saveDir = Path.Combine(cacheRoot, "save");
        Directory.CreateDirectory(saveDir);
        File.WriteAllText(Path.Combine(saveDir, "slot1.sav"), "standalone-save-v1");

        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var gameId = Guid.NewGuid().ToString("D");
        new GameRepository(factory).Create(new GameRecord
        {
            GameId = gameId,
            DisplayName = "Standalone Game",
            SourceRoot = Path.Combine(_root, "source"),
            CacheRoot = cacheRoot,
            ExecutablePath = Path.Combine(_root, "source", "Game.exe"),
            WorkingDirectory = Path.Combine(_root, "source"),
            CacheStatus = CacheStatus.Ready
        });

        var profile = new SaveProfileService(factory).AddOrUpdate(new SaveProfileCreateRequest(
            gameId,
            "Save",
            SaveProfileSourceType.Absolute,
            saveDir,
            Path.Combine(_root, "backups"),
            true));

        var prevDataRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", dataRoot);
            SaveRadar.Write(SaveRadar.OptionsPath(gameId), new RadarProfileOptions(profile.SaveProfileId, Keep: 3));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", prevDataRoot);
        }

        await RunWorkerAsync(gameId, dbPath, dataRoot, () =>
        {
            File.WriteAllText(Path.Combine(saveDir, "slot2.sav"), "standalone-save-v2");
        });

        var resultPath = Path.Combine(dataRoot, "save-radar", $"{Guid.Parse(gameId):D}.result.json");
        Assert.True(File.Exists(resultPath), $"Expected radar result at {resultPath}");
        var result = SaveRadar.Read<RadarResult>(resultPath);
        Assert.NotNull(result);
        Assert.DoesNotContain("前端覆盖重叠或未知", result.Diagnostic ?? string.Empty);
        Assert.Equal("created", result.SnapshotStatus);

        // Second run with unchanged save content must report "unchanged".
        await RunWorkerAsync(gameId, dbPath, dataRoot, () => { });
        var unchangedResult = SaveRadar.Read<RadarResult>(resultPath);
        Assert.NotNull(unchangedResult);
        Assert.Equal("unchanged", unchangedResult.SnapshotStatus);

        var archive = Assert.Single(Directory.GetFiles(dataRoot, "auto-*.zip", SearchOption.AllDirectories));
        SqliteConnection.ClearAllPools();
        var original = File.ReadAllBytes(dbPath);
        var files = Directory.GetFiles(_root).Order().ToArray();
        var existing = Directory.GetFiles(dataRoot, "*", SearchOption.AllDirectories).Order().ToArray();
        Assert.Contains("save", await Command(dataRoot, dbPath, 0, "save-scan-existing", "--game-id", gameId));
        var timeline = await Command(dataRoot, dbPath, 0, "save-timeline", "--profile-id", profile.SaveProfileId);
        Assert.Contains("Auto", timeline);
        Assert.Contains(Path.GetFileName(archive), timeline);
        Assert.Equal(original, File.ReadAllBytes(dbPath));
        Assert.Equal(files, Directory.GetFiles(_root).Order().ToArray());
        Assert.Equal(existing, Directory.GetFiles(dataRoot, "*", SearchOption.AllDirectories).Order().ToArray());
        string[] edit = ["save-timeline-meta", "--profile-id", profile.SaveProfileId, "--snapshot", archive];
        await Command(dataRoot, dbPath, 10, [.. edit, "--pin", "--unpin"]);
        await Command(dataRoot, dbPath, 10, [.. edit, "--note", "x", "--clear-note"]);
        await Command(dataRoot, dbPath, 10, edit);
        await Command(dataRoot, dbPath, 0, [.. edit, "--note", "checkpoint", "--pin"]);
        Assert.Contains("checkpoint", await Command(dataRoot, dbPath, 0, "save-timeline", "--profile-id", profile.SaveProfileId));
        await Command(dataRoot, dbPath, 0, [.. edit, "--clear-note", "--unpin"]);
        var slot = Path.Combine(saveDir, "slot1.sav");
        File.WriteAllText(slot, "changed");
        string[] restore = ["save-restore-snapshot", "--profile-id", profile.SaveProfileId, "--snapshot", archive];
        await Command(dataRoot, dbPath, 10, restore);
        Assert.Equal("changed", File.ReadAllText(slot));
        Assert.Contains("restored", await Command(dataRoot, dbPath, 0, [.. restore, "--confirm"]));
        Assert.Equal("standalone-save-v1", File.ReadAllText(slot));
        Assert.Contains("BeforeRestore", await Command(dataRoot, dbPath, 0, "save-timeline", "--profile-id", profile.SaveProfileId));

        // A second process must see the committed WAL, not just the main database.
        using (var live = factory.OpenConnection())
        {
            new SaveProfileService(factory).SnapshotNow(profile.SaveProfileId);
            Assert.Contains("Manual", await Command(dataRoot, dbPath, 0, "save-timeline", "--profile-id", profile.SaveProfileId));
        }
        var forged = archive[..^68] + new string('0', 64) + ".zip";
        File.Copy(archive, forged);
        await Command(dataRoot, dbPath, 10, "save-restore-snapshot", "--profile-id", profile.SaveProfileId,
            "--snapshot", forged, "--confirm");
        Assert.DoesNotContain(Path.GetFileName(forged), await Command(dataRoot, dbPath, 0, "save-timeline", "--profile-id", profile.SaveProfileId));
        File.Delete(forged);

        // Disable auto snapshot (options = null) -> SnapshotStatus must be null so ordinary receipt stays clean.
        var prevDisableRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", dataRoot);
            SaveRadar.Write<RadarProfileOptions?>(SaveRadar.OptionsPath(gameId), null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", prevDisableRoot);
        }
        await RunWorkerAsync(gameId, dbPath, dataRoot, () => { });
        var unconfiguredResult = SaveRadar.Read<RadarResult>(resultPath);
        Assert.NotNull(unconfiguredResult);
        Assert.Null(unconfiguredResult.SnapshotStatus);

        string snapshotDir;
        var prevRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", dataRoot);
            snapshotDir = SaveRadar.SnapshotRoot(profile.SaveProfileId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", prevRoot);
        }
        Assert.True(Directory.Exists(snapshotDir), $"Expected snapshot directory at {snapshotDir}");
        Assert.NotEmpty(Directory.GetFiles(snapshotDir, "*.zip"));
    }

    [Fact]
    public async Task SaveRadarWorker_uses_internal_game_id_when_vnite_id_differs_and_skips_when_vnite_coverage_unknown()
    {
        var dataRoot = Path.Combine(_root, "data-root-vnite");
        var dbPath = Path.Combine(_root, "vnite.db");
        var cacheRoot = Path.Combine(_root, "cache-vnite", "game");
        var saveDir = Path.Combine(cacheRoot, "save");
        Directory.CreateDirectory(saveDir);
        File.WriteAllText(Path.Combine(saveDir, "slot1.sav"), "vnite-save-v1");

        var factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(factory).Initialize();
        var internalId = Guid.NewGuid().ToString("D");
        var externalVniteId = Guid.NewGuid().ToString("D");
        Assert.NotEqual(internalId, externalVniteId);

        new GameRepository(factory).Create(new GameRecord
        {
            GameId = internalId,
            VniteGameId = externalVniteId,
            DisplayName = "Vnite Bound Game",
            SourceRoot = Path.Combine(_root, "source-v"),
            CacheRoot = cacheRoot,
            ExecutablePath = Path.Combine(_root, "source-v", "Game.exe"),
            WorkingDirectory = Path.Combine(_root, "source-v"),
            CacheStatus = CacheStatus.Ready
        });

        using (var conn = factory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT OR REPLACE INTO game_frontend_bindings (frontend, frontend_instance, external_game_id, game_id, binding_state)
                VALUES ('vnite', 'default', $ext, $id, 'Managed');
                """;
            cmd.Parameters.AddWithValue("$ext", externalVniteId);
            cmd.Parameters.AddWithValue("$id", internalId);
            cmd.ExecuteNonQuery();
        }

        var profile = new SaveProfileService(factory).AddOrUpdate(new SaveProfileCreateRequest(
            internalId,
            "Save",
            SaveProfileSourceType.Absolute,
            saveDir,
            Path.Combine(_root, "backups-v"),
            true));

        var prevDataRoot = Environment.GetEnvironmentVariable("VGC_DATA_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", dataRoot);
            SaveRadar.Write(SaveRadar.OptionsPath(externalVniteId), new RadarProfileOptions(profile.SaveProfileId, Keep: 3));
            Assert.NotNull(SaveRadar.ReadCompatible<RadarProfileOptions>(SaveRadar.OptionsPath, internalId, externalVniteId));
            SaveRadar.Write<RadarProfileOptions?>(SaveRadar.OptionsPath(internalId), null);
            Assert.Null(SaveRadar.ReadCompatible<RadarProfileOptions>(SaveRadar.OptionsPath, internalId, externalVniteId));
            File.Delete(SaveRadar.OptionsPath(internalId));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VGC_DATA_ROOT", prevDataRoot);
        }

        // Invoke worker using the external Vnite ID; worker must resolve and write under internalId.
        await RunWorkerAsync(externalVniteId, dbPath, dataRoot, () =>
        {
            File.WriteAllText(Path.Combine(saveDir, "slot2.sav"), "vnite-save-v2");
        });

        var internalResultPath = Path.Combine(dataRoot, "save-radar", $"{Guid.Parse(internalId):D}.result.json");
        var externalResultPath = Path.Combine(dataRoot, "save-radar", $"{Guid.Parse(externalVniteId):D}.result.json");
        Assert.True(File.Exists(internalResultPath), "Result must be written under internal gameId");
        Assert.False(File.Exists(externalResultPath), "Result must not be written under external Vnite ID");
        var result = SaveRadar.Read<RadarResult>(internalResultPath);
        Assert.NotNull(result);
        Assert.Contains("前端覆盖重叠或未知", result.Diagnostic ?? string.Empty);
    }

    private static async Task RunWorkerAsync(string gameIdArg, string dbPath, string dataRoot, Action duringSession)
    {
        var agentDll = typeof(AgentProgram).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["VGC_DATA_ROOT"] = dataRoot;
        psi.ArgumentList.Add(agentDll);
        psi.ArgumentList.Add("save-radar-worker");
        psi.ArgumentList.Add("--game-id");
        psi.ArgumentList.Add(gameIdArg);
        psi.ArgumentList.Add("--db-path");
        psi.ArgumentList.Add(dbPath);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start save-radar-worker");
        var readyLine = await process.StandardOutput.ReadLineAsync();
        Assert.Equal("ready", readyLine);

        var started = DateTimeOffset.UtcNow;
        await Task.Delay(50);
        duringSession();
        await Task.Delay(50);
        var ended = DateTimeOffset.UtcNow;

        await process.StandardInput.WriteLineAsync($"{started.UtcTicks} {ended.UtcTicks}");
        await process.StandardInput.FlushAsync();
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
}
