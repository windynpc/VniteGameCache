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
