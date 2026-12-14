using System.IO.Compression;
using Microsoft.Data.Sqlite;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching.Tests;

public sealed class SaveRestoreAtomicTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vgc-save-atomic-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnectionFactory _factory;
    private readonly SaveProfileService _service;
    private readonly string _gameId = Guid.NewGuid().ToString("D");
    private readonly string _saveDir;

    public SaveRestoreAtomicTests()
    {
        Directory.CreateDirectory(_root);
        _saveDir = Path.Combine(_root, "game", "save");
        Directory.CreateDirectory(_saveDir);
        var dbPath = Path.Combine(_root, "saves.db");
        _factory = new SqliteConnectionFactory(new DatabaseOptions(dbPath));
        new MigrationRunner(_factory).Initialize();
        new GameRepository(_factory).Create(new GameRecord
        {
            GameId = _gameId,
            DisplayName = "Atomic Save Test",
            SourceRoot = Path.Combine(_root, "source"),
            CacheRoot = Path.Combine(_root, "game"),
            ExecutablePath = Path.Combine(_root, "source", "Game.exe"),
            WorkingDirectory = Path.Combine(_root, "source"),
            CacheStatus = CacheStatus.Ready
        });
        _service = new SaveProfileService(_factory);
    }

    private string Profile(string path) => _service.AddOrUpdate(new(_gameId, "Save", SaveProfileSourceType.Absolute,
        path, Path.Combine(_root, "managed"))).SaveProfileId;

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void DeletedTargetRestoresWithoutCreatingEmptyBackup(bool single, bool fail)
    {
        var slot = Path.Combine(_saveDir, "slot.sav");
        File.WriteAllText(slot, "original");
        var id = Profile(single ? slot : _saveDir);
        var saved = _service.SnapshotNow(id);
        File.Delete(slot);
        if (!single) Directory.Delete(_saveDir);
        Assert.ThrowsAny<IOException>(() => _service.SnapshotNow(id));
        if (fail)
        {
            using var db = _factory.OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER fail_restore BEFORE UPDATE OF last_restore_utc ON save_profiles BEGIN SELECT RAISE(ABORT,'forced'); END;";
            command.ExecuteNonQuery();
            Assert.Throws<SqliteException>(() => _service.RestoreFromManagedArchive(id, saved.BackupPath));
            Assert.False(File.Exists(slot));
            Assert.Equal(single, Directory.Exists(_saveDir));
        }
        else
        {
            var result = _service.RestoreFromManagedArchive(id, saved.BackupPath);
            Assert.Equal("skipped_empty", result.PreRestoreBackup.BackupId);
            Assert.Equal("original", File.ReadAllText(slot));
        }
        Assert.Single(new SaveBackupRepository(_factory).ListByProfile(id));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(saved.BackupPath)!, "*.zip"));
        Assert.Empty(Directory.GetFileSystemEntries(_root, ".vgc-save-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ExistingScanIncludesOnlySafeNestedWorkingDirectory()
    {
        var game = new GameRepository(_factory).GetById(_gameId)!;
        var folder = Directory.CreateDirectory(Path.Combine(game.CacheRoot, "nested", "web", "www", "save")).FullName;
        File.WriteAllText(Path.Combine(folder, "slot"), "progress");
        var working = game with { WorkingDirectoryRelativePath = @"nested\web" };
        var result = Assert.Single(SaveRadar.ScanExisting(working, ["RPG Maker MV"], []));
        Assert.Equal(folder, result.Path);
        Assert.True(result.EngineMatch);
        Assert.Equal(8, result.TotalBytes);
        foreach (var unsafePath in new[] { ".", @"nested\other\..\web", @"..\game\nested\web",
                     Path.Combine(game.CacheRoot, "nested", "web"), @"\\invalid\share" })
            Assert.Empty(SaveRadar.ScanExisting(game with { WorkingDirectoryRelativePath = unsafePath }, [], []));
        var duplicate = Directory.CreateDirectory(Path.Combine(game.CacheRoot, "www", "save")).FullName;
        File.WriteAllText(Path.Combine(duplicate, "slot"), "one");
        Assert.Single(SaveRadar.ScanExisting(game with { WorkingDirectoryRelativePath = "www" }, [], []));
    }

    [Fact]
    public void IncludesLegacyManualAndBeforeImportAndRestoresEmptyCurrentTree()
    {
        var target = Path.Combine(_saveDir, "slot");
        File.WriteAllText(target, "original");
        var id = Profile(_saveDir);
        var legacy = _service.Backup(id);
        var input = Directory.CreateDirectory(Path.Combine(_root, "new")).FullName;
        File.WriteAllText(Path.Combine(input, "slot"), "new");
        _service.Import(id, input);
        var points = new SaveTimeline(_factory).List(id);
        Assert.Equal(["BeforeImport", "Manual"], points.Select(p => p.Source));
        File.Delete(target);
        Assert.Throws<IOException>(() => _service.SnapshotNow(id));
        var restored = _service.RestoreFromManagedArchive(id, legacy.BackupPath);
        Assert.Equal("skipped_empty", restored.PreRestoreBackup.BackupId);
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Equal(2, new SaveBackupRepository(_factory).ListByProfile(id).Count);
    }

    [Fact]
    public void ExistingSkipsNoiseEmptyRemoteAndSource()
    {
        var game = new GameRepository(_factory).GetById(_gameId)!;
        File.WriteAllText(Path.Combine(_saveDir, "debug.log"), "ignored");
        Directory.CreateDirectory(Path.Combine(game.CacheRoot, "saves"));
        Assert.Empty(SaveRadar.ScanExisting(game, [], []));
        File.WriteAllText(Path.Combine(_saveDir, "slot"), "abc");
        var hit = Assert.Single(SaveRadar.ScanExisting(game, ["RPG Maker MZ"], [@"\\invalid\share", _root]));
        Assert.True(hit.EngineMatch);
        Assert.Equal(3, hit.TotalBytes);
        Assert.Equal(1, hit.FileCount);
        Assert.Empty(SaveRadar.ScanExisting(game with { SourceRoot = game.CacheRoot }, [], []));
        Assert.Empty(SaveRadar.ScanExisting(game with { CacheRoot = @"\\invalid\share" }, [], []));
        Assert.Empty(SaveRadar.ScanExisting(game with { CacheRoot = "//invalid/share" }, [], []));
    }

    [Fact]
    public void ManagedHistoryDetectsSameSizeAndRestoresWithBackup()
    {
        var id = Profile(_saveDir);
        var slot = Path.Combine(_saveDir, "slot");
        File.WriteAllText(slot, "one");
        File.WriteAllText(Path.Combine(_saveDir, "old"), "a");
        var backup = _service.SnapshotNow(id);
        File.Delete(Path.Combine(_saveDir, "old"));
        File.WriteAllText(slot, "two");
        File.WriteAllText(Path.Combine(_saveDir, "new"), "b");
        _service.SnapshotNow(id);
        var timeline = new SaveTimeline(_factory);
        var points = timeline.List(id);
        Assert.Equal(2, points.Count);
        Assert.NotEqual(points[0].Fingerprint, points[1].Fingerprint);
        Assert.Equal(["Added", "Deleted", "Modified"], points[0].Changes.Select(c => c.Kind));
        Assert.Equal(4, points[0].TotalBytes);
        Assert.Equal(12, points[0].Fingerprint.Length);
        var result = _service.RestoreFromManagedArchive(id, backup.BackupPath);
        Assert.Equal("one", File.ReadAllText(slot));
        Assert.False(File.Exists(Path.Combine(_saveDir, "new")));
        Assert.Equal("BeforeRestore", timeline.List(id)[0].Source);
        _service.RestoreFromManagedArchive(id, result.PreRestoreBackup.BackupPath);
        Assert.Equal("two", File.ReadAllText(slot));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedRegistrationAfterSwapRollsBack(bool single)
    {
        var slot = Path.Combine(_saveDir, "slot");
        File.WriteAllText(slot, "one");
        var id = Profile(single ? slot : _saveDir);
        var backup = _service.SnapshotNow(id);
        File.WriteAllText(slot, "two");
        using var db = _factory.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_restore BEFORE UPDATE OF last_restore_utc ON save_profiles BEGIN SELECT RAISE(ABORT,'forced'); END;";
        command.ExecuteNonQuery();
        var error = Assert.Throws<SqliteException>(() => _service.RestoreFromManagedArchive(id, backup.BackupPath));
        Assert.Contains("forced", error.Message);
        Assert.Equal("two", File.ReadAllText(slot));
        Assert.Equal("BeforeRestore", new SaveTimeline(_factory).List(id)[0].Source);
    }

    [Fact]
    public void OwnershipLockTraversalAndUnreadableBackupFailClosed()
    {
        var slot = Path.Combine(_saveDir, "slot");
        File.WriteAllText(slot, "one");
        var id = Profile(_saveDir);
        var path = _service.SnapshotNow(id).BackupPath;
        File.WriteAllText(slot, "two");
        var other = Profile(slot);
        Assert.Throws<IOException>(() => _service.RestoreFromManagedArchive(other, path));
        Assert.Throws<IOException>(() => _service.RestoreFromManagedArchive(id, Path.Combine(_root, "managed", "..", "managed", Path.GetFileName(path))));
        using (RuntimeGameLock.TryAcquire(_gameId))
            Assert.Throws<CacheException>(() => _service.RestoreFromManagedArchive(id, path));
        using (File.Open(slot, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => _service.RestoreFromManagedArchive(id, path));
        Assert.Single(new SaveTimeline(_factory).List(id));
        File.WriteAllText(path, "bad");
        Assert.Empty(new SaveTimeline(_factory).List(id));
        Assert.ThrowsAny<Exception>(() => _service.RestoreFromManagedArchive(id, path));
        Assert.Equal("two", File.ReadAllText(slot));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a:stream")]
    [InlineData("CON")]
    [InlineData("slot")]
    public void RejectsTamperedManagedZip(string name)
    {
        var slot = Path.Combine(_saveDir, "slot");
        File.WriteAllText(slot, "one");
        var id = Profile(_saveDir);
        var path = _service.SnapshotNow(id).BackupPath;
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            zip.Entries[0].Delete();
            using var entry = zip.CreateEntry(name).Open();
            entry.Write("bad"u8);
        }
        Assert.Empty(new SaveTimeline(_factory).List(id));
        Assert.Throws<IOException>(() => _service.RestoreFromManagedArchive(id, path));
        Assert.Equal("one", File.ReadAllText(slot));
    }

    [Fact]
    public void ImportPreservesOtherSlotsAndRefusesEmptyInput()
    {
        var id = _service.AddOrUpdate(new(_gameId, "Save", SaveProfileSourceType.Absolute, _saveDir, Path.Combine(_root,"backup"), true)).SaveProfileId;
        var input = Directory.CreateDirectory(Path.Combine(_root, "input")).FullName;
        File.WriteAllText(Path.Combine(_saveDir,"old"),"keep");
        Assert.Throws<IOException>(() => _service.Import(id,input));
        File.WriteAllText(Path.Combine(input,"new"),"new");
        _service.Import(id,input);
        Assert.True(File.Exists(Path.Combine(_saveDir,"old")));
    }

    [Fact]
    public void RestoreMissingFileAndRejectEmptyZip()
    {
        var file = Path.Combine(_saveDir, "slot.sav");
        File.WriteAllText(file, "original");
        var id = _service.AddOrUpdate(new(_gameId, "Slot", SaveProfileSourceType.Absolute, file,
            Path.Combine(_root,"backup"), SingleFile: true)).SaveProfileId;
        var backup = _service.Backup(id);
        File.Delete(file);
        _service.Restore(backup.BackupId);
        Assert.Equal("original", File.ReadAllText(file));
        var empty = Path.Combine(_root,"empty.zip");
        using (ZipFile.Open(empty, ZipArchiveMode.Create)) { }
        Assert.Throws<CacheException>(() => _service.Import(id, empty));
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Fact]
    public void ResumeAfterInterruptedRenameAndRejectOverlappingInput()
    {
        var id = _service.AddOrUpdate(new(_gameId, "Save", SaveProfileSourceType.Absolute, _saveDir,
            Path.Combine(_root,"backup"))).SaveProfileId;
        File.WriteAllText(Path.Combine(_saveDir, "slot"), "keep");
        Directory.Move(_saveDir, _saveDir + ".vgc-previous-" + id);
        var empty = Directory.CreateDirectory(Path.Combine(_root,"empty")).FullName;
        Assert.Throws<IOException>(() => _service.Import(id, empty));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(_saveDir,"slot")));
        Assert.Throws<IOException>(() => _service.Import(id, _root));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Import_rejects_zip_path_escape_without_corrupting_existing_target_saves()
    {
        var originalFile = Path.Combine(_saveDir, "slot1.sav");
        File.WriteAllText(originalFile, "original-good-save");

        var profile = _service.AddOrUpdate(new SaveProfileCreateRequest(
            _gameId,
            "Save",
            SaveProfileSourceType.Absolute,
            _saveDir,
            Path.Combine(_root, "backups"),
            true));

        var badZip = Path.Combine(_root, "bad.zip");
        using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            var good = archive.CreateEntry("slot1.sav");
            using (var writer = new StreamWriter(good.Open())) writer.Write("corrupted-partial-write");
            var escape = archive.CreateEntry("../escape.txt");
            using (var writer = new StreamWriter(escape.Open())) writer.Write("evil");
        }

        var error = Assert.Throws<CacheException>(() => _service.Import(profile.SaveProfileId, badZip));
        Assert.Equal("zip_path_escape", error.Code);
        Assert.Equal("original-good-save", File.ReadAllText(originalFile));
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetDirectoryName(_saveDir)!),
            d => Path.GetFileName(d).StartsWith(".vgc-save-stage-", StringComparison.Ordinal));
    }

    [Fact]
    public void Restore_replaces_stale_files_atomically_and_leaves_no_staging_directories()
    {
        File.WriteAllText(Path.Combine(_saveDir, "slot1.sav"), "v1");
        var profile = _service.AddOrUpdate(new SaveProfileCreateRequest(
            _gameId,
            "Save",
            SaveProfileSourceType.Absolute,
            _saveDir,
            Path.Combine(_root, "backups"),
            true));

        var backup = _service.Backup(profile.SaveProfileId);
        var backupRecord = Assert.Single(new SaveBackupRepository(_factory).ListByProfile(profile.SaveProfileId));

        File.WriteAllText(Path.Combine(_saveDir, "slot1.sav"), "v2");
        File.WriteAllText(Path.Combine(_saveDir, "stale-extra.sav"), "stale");

        _service.Restore(backupRecord.BackupId);

        Assert.Equal("v1", File.ReadAllText(Path.Combine(_saveDir, "slot1.sav")));
        Assert.False(File.Exists(Path.Combine(_saveDir, "stale-extra.sav")));
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetDirectoryName(_saveDir)!),
            d => Path.GetFileName(d).StartsWith(".vgc-save-", StringComparison.Ordinal));
    }

    [Fact]
    public void Restore_blocks_when_runtime_game_lock_is_held()
    {
        File.WriteAllText(Path.Combine(_saveDir, "slot1.sav"), "v1");
        var profile = _service.AddOrUpdate(new SaveProfileCreateRequest(
            _gameId,
            "Save",
            SaveProfileSourceType.Absolute,
            _saveDir,
            Path.Combine(_root, "backups"),
            true));
        _service.Backup(profile.SaveProfileId);
        var backupRecord = Assert.Single(new SaveBackupRepository(_factory).ListByProfile(profile.SaveProfileId));

        using var gameLock = RuntimeGameLock.TryAcquire(_gameId);
        Assert.NotNull(gameLock);
        var error = Assert.Throws<CacheException>(() => _service.Restore(backupRecord.BackupId));
        Assert.Equal("game_running", error.Code);
    }
}
