using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record SaveProfileCreateRequest(
    string GameId,
    string DisplayName,
    SaveProfileSourceType SourceType,
    string PathTemplate,
    string? BackupRoot = null,
    bool IsPrimary = false,
    bool? SingleFile = null);

public sealed record SaveProfileValidation(
    string SaveProfileId,
    string ResolvedPath,
    bool Exists,
    bool IsDirectory,
    bool CanRead,
    bool CanWrite,
    long FileCount,
    long TotalBytes,
    DateTimeOffset? LatestModifiedUtc);

public sealed record SaveBackupResult(string BackupId, string BackupPath, long FileCount, long TotalBytes);

public sealed record SaveImportResult(string Status, SaveBackupResult PreImportBackup, long ImportedFileCount);

public sealed record SaveRestoreResult(string Status, SaveBackupResult PreRestoreBackup, string RestoredFrom);

public sealed class SaveProfileService(SqliteConnectionFactory factory)
{
    public SaveProfileRecord AddOrUpdate(SaveProfileCreateRequest request, bool persist = true)
    {
        var game = new GameRepository(factory).GetById(request.GameId) ?? throw new CacheException(CacheResultStatus.GameNotFound, "game_not_found", $"Game not found: {request.GameId}");
        var resolved = ResolvePath(game, request.SourceType, request.PathTemplate);
        var backupRoot = request.BackupRoot;
        if (string.IsNullOrWhiteSpace(backupRoot))
        {
            backupRoot = VgcSettingsStore.ResolveDefaultSaveBackupRoot(game.GameId);
        }

        var repository = new SaveProfileRepository(factory);
        var existing = repository.ListByGame(game.GameId)
            .FirstOrDefault(profile =>
                profile.SourceType == request.SourceType &&
                string.Equals(Path.GetFullPath(profile.ResolvedPath), resolved, StringComparison.OrdinalIgnoreCase));
        var profile = new SaveProfileRecord
        {
            SaveProfileId = existing?.SaveProfileId ?? $"save-profile-{Guid.NewGuid():N}",
            GameId = game.GameId,
            DisplayName = request.DisplayName,
            SourceType = request.SourceType,
            PathTemplate = request.PathTemplate,
            ResolvedPath = resolved,
            BackupRoot = backupRoot,
            LastBackupUtc = existing?.LastBackupUtc,
            LastRestoreUtc = existing?.LastRestoreUtc,
            IsPrimary = request.IsPrimary,
            IsEnabled = existing?.IsEnabled ?? true,
            CreatedUtc = existing?.CreatedUtc ?? DateTimeOffset.UtcNow
        };
        if (persist)
        {
            repository.Upsert(profile);
            if (request.SingleFile.HasValue || File.Exists(resolved) || Directory.Exists(resolved))
                WriteKind(profile, request.SingleFile ?? File.Exists(resolved));
        }
        return profile;
    }

    public IReadOnlyList<SaveProfileRecord> List(string gameId) => new SaveProfileRepository(factory).ListByGame(gameId);

    public SaveProfileValidation Validate(string saveProfileId)
    {
        var profile = GetProfile(saveProfileId);
        var exists = Directory.Exists(profile.ResolvedPath) || File.Exists(profile.ResolvedPath);
        var isDirectory = Directory.Exists(profile.ResolvedPath);
        var canRead = false;
        var canWrite = false;
        long fileCount = 0;
        long totalBytes = 0;
        DateTimeOffset? latest = null;

        try
        {
            if (isDirectory)
            {
                foreach (var file in Directory.EnumerateFiles(profile.ResolvedPath, "*", SearchOption.AllDirectories))
                {
                    var info = new FileInfo(file);
                    fileCount++;
                    totalBytes += info.Length;
                    if (latest is null || info.LastWriteTimeUtc > latest.Value.UtcDateTime)
                    {
                        latest = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                    }
                }
            }
            else if (File.Exists(profile.ResolvedPath))
            {
                var info = new FileInfo(profile.ResolvedPath);
                fileCount = 1;
                totalBytes = info.Length;
                latest = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            }

            canRead = exists;
        }
        catch (UnauthorizedAccessException)
        {
            canRead = false;
        }

        try
        {
            var writeTestDirectory = isDirectory ? profile.ResolvedPath : Path.GetDirectoryName(profile.ResolvedPath);
            if (!string.IsNullOrWhiteSpace(writeTestDirectory) && Directory.Exists(writeTestDirectory))
            {
                var testPath = Path.Combine(writeTestDirectory, $".vgc-write-test-{Guid.NewGuid():N}");
                File.WriteAllText(testPath, string.Empty);
                File.Delete(testPath);
                canWrite = true;
            }
        }
        catch
        {
            canWrite = false;
        }

        return new SaveProfileValidation(profile.SaveProfileId, profile.ResolvedPath, exists, isDirectory, canRead, canWrite, fileCount, totalBytes, latest);
    }

    public SaveBackupResult Backup(string saveProfileId, SaveBackupType backupType = SaveBackupType.Manual, string? note = null)
    {
        return Register(CreateBackup(GetProfile(saveProfileId), backupType, note));
    }

    private static SaveBackupRecord CreateBackup(SaveProfileRecord profile, SaveBackupType backupType, string? note,
        IReadOnlyList<FileStream>? heldFiles = null)
    {
        CheckBackupRoot(profile);
        Directory.CreateDirectory(profile.BackupRoot);
        var backupId = $"save-backup-{Guid.NewGuid():N}";
        var path = Path.Combine(profile.BackupRoot, $"{SafeName(profile.DisplayName)}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{backupId}.zip");
        var stats = heldFiles == null ? CreateZipFromPath(profile.ResolvedPath, path)
            : WriteHeldFiles(profile.ResolvedPath, path, heldFiles);
        var backup = new SaveBackupRecord
        {
            BackupId = backupId,
            SaveProfileId = profile.SaveProfileId,
            GameId = profile.GameId,
            BackupPath = path,
            BackupType = backupType,
            SourcePath = profile.ResolvedPath,
            FileCount = stats.FileCount,
            TotalBytes = stats.TotalBytes,
            Note = note
        };
        return backup;
    }

    private static (long FileCount, long TotalBytes) WriteHeldFiles(string source, string path, IReadOnlyList<FileStream> files)
    {
        var root = Directory.Exists(source) ? source : Path.GetDirectoryName(source)!;
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file.Name).Replace('\\', '/');
            using var destination = archive.CreateEntry(relative, CompressionLevel.Fastest).Open();
            file.CopyTo(destination);
        }
        return (files.Count, files.Sum(file => file.Length));
    }

    private SaveBackupResult Register(SaveBackupRecord backup)
    {
        new SaveBackupRepository(factory).Create(backup);
        new SaveProfileRepository(factory).UpdateBackupUtc(backup.SaveProfileId, DateTimeOffset.UtcNow);
        return new SaveBackupResult(backup.BackupId, backup.BackupPath, backup.FileCount, backup.TotalBytes);
    }

    public SaveBackupResult Export(string saveProfileId, string outputZipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputZipPath) ?? ".");
        var profile = GetProfile(saveProfileId);
        var stats = CreateZipFromPath(profile.ResolvedPath, outputZipPath);
        return new SaveBackupResult("export", outputZipPath, stats.FileCount, stats.TotalBytes);
    }

    public SaveImportResult Import(string saveProfileId, string inputPath) =>
        Import(GetProfile(saveProfileId), inputPath);

    public SaveImportResult Import(SaveProfileRecord profile, string inputPath)
    {
        using var gameLock = RuntimeGameLock.TryAcquire(profile.GameId)
            ?? throw new CacheException(CacheResultStatus.InvalidCachePath, "game_running", $"Cannot import saves while game is running: {profile.GameId}");
        PrepareTarget(profile, inputPath);
        var backup = CreateBackup(profile, SaveBackupType.BeforeImport, "Automatic backup before manual import.");
        var imported = ImportInto(profile, inputPath, true);
        try
        {
            new SaveProfileRepository(factory).Upsert(profile);
            return new SaveImportResult("imported", Register(backup), imported);
        }
        catch (Exception ex)
        {
            throw new IOException($"存档已导入，登记失败。备份位于 {backup.BackupPath}", ex);
        }
    }

    public SaveBackupResult SnapshotNow(string saveProfileId)
    {
        var profile = GetProfile(saveProfileId);
        using var gameLock = LockProfile(profile);
        CheckLocalProfile(profile);
        return VerifiedBackup(profile, SaveBackupType.Manual);
    }

    public SaveRestoreResult RestoreFromManagedArchive(string saveProfileId, string archivePath)
    {
        var profile = GetProfile(saveProfileId);
        using var gameLock = LockProfile(profile);
        CheckLocalProfile(profile);
        var record = new SaveTimeline(factory).Resolve(profile, archivePath);
        using var held = File.OpenRead(archivePath);
        var archive = SaveTimeline.Inspect(archivePath, record);
        PrepareTarget(profile, archivePath);
        var empty = MissingOrEmptyDirectory(profile.ResolvedPath);
        var single = IsSingleFile(profile, archivePath);
        if (single && (archive.Files.Count != 1 || !archive.Files.ContainsKey(Path.GetFileName(profile.ResolvedPath))))
            throw new IOException("single_file_zip_mismatch");
        var backup = empty ? new SaveBackupResult("skipped_empty", string.Empty, 0, 0)
            : VerifiedBackup(profile, SaveBackupType.BeforeRestore);
        ImportInto(profile, archivePath, merge: false, () =>
            new SaveProfileRepository(factory).UpdateRestoreUtc(profile.SaveProfileId, DateTimeOffset.UtcNow),
            emptyTarget: empty, singleFile: single);
        return new("restored", backup, archivePath);
    }

    private static Mutex LockProfile(SaveProfileRecord profile) =>
        RuntimeGameLock.TryAcquire(profile.GameId) ??
            throw new CacheException(CacheResultStatus.InvalidCachePath, "game_running", "游戏运行中或存档正忙");

    private void CheckLocalProfile(SaveProfileRecord profile)
    {
        var game = new GameRepository(factory).GetById(profile.GameId) ?? throw new IOException("game_not_found");
        foreach (var path in new[] { profile.ResolvedPath, profile.BackupRoot })
        {
            if (!string.IsNullOrWhiteSpace(game.SourceRoot) &&
                (IsSubPathOrSame(path, game.SourceRoot) || IsSubPathOrSame(game.SourceRoot, path)))
                throw new IOException("save_source_overlap");
            SaveRadar.EnsureLocalUnlinked(path);
        }
        CheckBackupRoot(profile);
        if (IsSubPathOrSame(profile.ResolvedPath, profile.BackupRoot))
            throw new IOException("save_backup_overlap");
        SaveRadar.EnsureLocalUnlinked(Previous(profile));
        SaveRadar.EnsureLocalUnlinked(Path.Combine(profile.BackupRoot, SafeName(profile.SaveProfileId) + ".kind"));
    }

    private SaveBackupResult VerifiedBackup(SaveProfileRecord profile, SaveBackupType type)
    {
        // Hold each file against writes until its restorable copy has been checked.
        var handles = new List<FileStream>();
        try
        {
            long bytes = 0;
            void Hold(string path, int depth = 0)
            {
                if (depth > 128) throw new IOException("save_depth_limit");
                SaveRadar.EnsureLocalUnlinked(path);
                if (Directory.Exists(path))
                {
                    foreach (var child in Directory.EnumerateFileSystemEntries(path)) Hold(child, depth + 1);
                    return;
                }
                var stream = File.OpenRead(path);
                handles.Add(stream);
                bytes += stream.Length;
                if (handles.Count > 10000 || bytes > 256L * 1024 * 1024) throw new IOException("save_zip_limit");
            }
            Hold(profile.ResolvedPath);
            if (handles.Count == 0) throw new IOException("当前存档为空，无法建立可恢复的备份");
            var backup = CreateBackup(profile, type, null, handles);
            var manifest = SaveTimeline.Read(backup.BackupPath);
            if (manifest.Files.Count != handles.Count || manifest.Bytes != bytes)
                throw new IOException("save_backup_changed");
            return Register(backup with { Note = "sha256=" + manifest.Hash });
        }
        finally { foreach (var stream in handles) stream.Dispose(); }
    }

    public SaveRestoreResult Restore(string backupId)
    {
        var backupRepository = new SaveBackupRepository(factory);
        var backup = backupRepository.GetById(backupId) ?? throw new CacheException(CacheResultStatus.InvalidCachePath, "backup_not_found", $"Backup not found: {backupId}");
        var profile = GetProfile(backup.SaveProfileId);
        using var gameLock = RuntimeGameLock.TryAcquire(profile.GameId)
            ?? throw new CacheException(CacheResultStatus.InvalidCachePath, "game_running", $"Cannot restore saves while game is running: {profile.GameId}");
        PrepareTarget(profile, backup.BackupPath);
        var preRestore = Backup(profile.SaveProfileId, SaveBackupType.BeforeRestore, $"Automatic backup before restoring {backupId}.");
        ImportInto(profile, backup.BackupPath, false);
        try { new SaveProfileRepository(factory).UpdateRestoreUtc(profile.SaveProfileId, DateTimeOffset.UtcNow); }
        catch (Exception ex) { throw new IOException($"存档已恢复，登记失败。恢复前备份位于 {preRestore.BackupPath}", ex); }
        return new SaveRestoreResult("restored", preRestore, backup.BackupPath);
    }

    private SaveProfileRecord GetProfile(string saveProfileId) =>
        new SaveProfileRepository(factory).GetById(saveProfileId) ?? throw new CacheException(CacheResultStatus.InvalidCachePath, "save_profile_not_found", $"Save Profile not found: {saveProfileId}");

    private static string ResolvePath(GameRecord game, SaveProfileSourceType sourceType, string template)
    {
        var root = sourceType switch
        {
            SaveProfileSourceType.GameRelative => game.CacheRoot,
            SaveProfileSourceType.AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            SaveProfileSourceType.LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            SaveProfileSourceType.Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            SaveProfileSourceType.SavedGames => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games"),
            SaveProfileSourceType.Absolute => string.Empty,
            _ => string.Empty
        };

        var resolved = sourceType == SaveProfileSourceType.Absolute ? Path.GetFullPath(template) : Path.GetFullPath(Path.Combine(root, template));
        if (sourceType != SaveProfileSourceType.Absolute && !IsSubPathOrSame(resolved, root))
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, "save_profile_path_escape", "Save Profile path_template escapes its configured root.");
        }

        return resolved;
    }

    private static bool IsSubPathOrSame(string path, string root)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static (long FileCount, long TotalBytes) CreateZipFromPath(string sourcePath, string zipPath)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        long fileCount = 0;
        long totalBytes = 0;
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        if (Directory.Exists(sourcePath))
        {
            foreach (var file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourcePath, file);
                archive.CreateEntryFromFile(file, relative, CompressionLevel.Fastest);
                var info = new FileInfo(file);
                fileCount++;
                totalBytes += info.Length;
            }
        }
        else if (File.Exists(sourcePath))
        {
            archive.CreateEntryFromFile(sourcePath, Path.GetFileName(sourcePath), CompressionLevel.Fastest);
            var info = new FileInfo(sourcePath);
            fileCount = 1;
            totalBytes = info.Length;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath) ?? ".");
        }

        return (fileCount, totalBytes);
    }

    private static void WriteKind(SaveProfileRecord profile, bool single)
    {
        CheckBackupRoot(profile);
        AtomicFile.WriteAllText(Path.Combine(profile.BackupRoot, SafeName(profile.SaveProfileId) + ".kind"),
            single ? "file" : "directory");
    }

    private static void CheckBackupRoot(SaveProfileRecord profile)
    {
        if (IsSubPathOrSame(profile.BackupRoot, profile.ResolvedPath))
            throw new IOException("Backup directory inside save target");
        for (var p = Path.GetFullPath(profile.BackupRoot); p != null; p = Path.GetDirectoryName(p))
            if (Directory.Exists(p) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Unsafe backup path");
    }

    private static string Previous(SaveProfileRecord profile) =>
        Path.TrimEndingDirectorySeparator(profile.ResolvedPath) + ".vgc-previous-" + SafeName(profile.SaveProfileId);

    private void PrepareTarget(SaveProfileRecord profile, string input)
    {
        var target = Path.GetFullPath(profile.ResolvedPath);
        var game = new GameRepository(factory).GetById(profile.GameId)!;
        static void Check(string path)
        {
            for (var p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
                if ((Directory.Exists(p) || File.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Unsafe save path");
            if (Directory.Exists(path))
                foreach (var item in Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions
                    { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
                    if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unsafe save link");
        }
        if (new[] { input, profile.BackupRoot, game.SourceRoot }.Where(x => !string.IsNullOrWhiteSpace(x))
            .Any(x => IsSubPathOrSame(target, x) || IsSubPathOrSame(x, target)) ||
            (!string.IsNullOrWhiteSpace(game.CacheRoot) && IsSubPathOrSame(game.CacheRoot, target)) ||
            new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.MyDocuments }
                .Select(Environment.GetFolderPath).Where(x => x.Length > 0).Any(x => IsSubPathOrSame(x, target)) ||
            Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(input))) == null)
            throw new IOException("Unsafe or overlapping save paths");
        Check(target);
        Check(input);
        CheckBackupRoot(profile);
        var previous = Previous(profile);
        if (Directory.Exists(previous))
        {
            Check(previous);
            if (!Directory.Exists(target)) Directory.Move(previous, target);
            else throw new IOException("Previous save tree requires review: " + previous);
        }
    }

    private static bool MissingOrEmptyDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { return true; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unsafe save link");
        if (!attributes.HasFlag(FileAttributes.Directory)) return false;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var child in Directory.EnumerateFileSystemEntries(path, "*", options))
        {
            var flags = File.GetAttributes(child);
            if (flags.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Unsafe save link");
            if (!flags.HasFlag(FileAttributes.Directory)) return false;
        }
        return true;
    }

    private static bool IsSingleFile(SaveProfileRecord profile, string inputPath)
    {
        var target = profile.ResolvedPath;
        if (File.Exists(target)) return true;
        if (Directory.Exists(target)) return false;
        var kind = Path.Combine(profile.BackupRoot, SafeName(profile.SaveProfileId) + ".kind");
        if (File.Exists(kind)) return File.ReadAllText(kind) == "file";
        if (!File.Exists(inputPath) || !inputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
        using var zip = ZipFile.OpenRead(inputPath);
        return zip.Entries.Count == 1 && zip.Entries[0].FullName.Equals(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase);
    }

    private static long ImportInto(SaveProfileRecord profile, string inputPath, bool merge, Action? afterSwap = null,
        bool emptyTarget = false, bool? singleFile = null)
    {
        var targetPath = profile.ResolvedPath;
        var fullTarget = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(fullTarget)
            ?? throw new CacheException(CacheResultStatus.InvalidCachePath, "invalid_target_path", $"Cannot resolve parent directory: {targetPath}");
        Directory.CreateDirectory(parent);

        if (singleFile ?? IsSingleFile(profile, inputPath))
        {
            WriteKind(profile, true);
            return ImportSingleFileAtomic(fullTarget, inputPath, afterSwap, emptyTarget);
        }

        if (Directory.Exists(fullTarget) && (File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0)
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, "target_is_reparse_point", $"Target save directory is a reparse point: {fullTarget}");
        }

        var token = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(parent, $".vgc-save-stage-{token}");
        var previous = Previous(profile);
        Directory.CreateDirectory(stage);
        try
        {
            if (merge && Directory.Exists(fullTarget)) CopyDirectoryToStage(fullTarget, stage);
            long count;
            if (File.Exists(inputPath) && Path.GetExtension(inputPath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                count = ExtractZipToStage(inputPath, stage);
            }
            else if (Directory.Exists(inputPath))
            {
                count = CopyDirectoryToStage(inputPath, stage);
            }
            else
            {
                throw new CacheException(CacheResultStatus.InvalidCachePath, "import_path_missing", $"Import path missing: {inputPath}");
            }

            if (count == 0) throw new IOException("Empty save import");
            WriteKind(profile, false);
            if (emptyTarget && !MissingOrEmptyDirectory(fullTarget)) throw new IOException("save_target_changed");
            var hadExisting = Directory.Exists(fullTarget);
            if (hadExisting)
            {
                Directory.Move(fullTarget, previous);
            }

            try
            {
                Directory.Move(stage, fullTarget);
                try { afterSwap?.Invoke(); }
                catch
                {
                    Directory.Move(fullTarget, stage);
                    throw;
                }
            }
            catch
            {
                if (hadExisting && !Directory.Exists(fullTarget) && Directory.Exists(previous))
                {
                    Directory.Move(previous, fullTarget);
                }
                throw;
            }

            if (hadExisting && Directory.Exists(previous))
            {
                try { DeleteDirectoryClearingReadOnly(previous); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Retain for explicit review on next operation. */ }
            }

            return count;
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                DeleteDirectoryClearingReadOnly(stage);
            }
        }
    }

    private static long ImportSingleFileAtomic(string fullTarget, string inputPath, Action? afterSwap, bool missing)
    {
        if (File.Exists(fullTarget) && (File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0)
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, "target_is_reparse_point", $"Target save file is a reparse point: {fullTarget}");
        }

        var parent = Path.GetDirectoryName(fullTarget)!;
        var token = Guid.NewGuid().ToString("N");
        var stageFile = Path.Combine(parent, $".vgc-save-file-stage-{token}.tmp");

        try
        {
            if (File.Exists(inputPath) && Path.GetExtension(inputPath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = ZipFile.OpenRead(inputPath);
                var fileEntries = archive.Entries.Where(e => !string.IsNullOrWhiteSpace(e.Name)).ToList();
                if (fileEntries.Count != 1)
                {
                    throw new CacheException(CacheResultStatus.InvalidCachePath, "single_file_zip_mismatch", $"Expected 1 file in ZIP for single-file save profile, found {fileEntries.Count}.");
                }
                if (missing && afterSwap != null)
                {
                    RestoreMissingFile(fileEntries[0], stageFile, fullTarget, afterSwap);
                    return 1;
                }
                fileEntries[0].ExtractToFile(stageFile, overwrite: false);
            }
            else if (File.Exists(inputPath))
            {
                File.Copy(inputPath, stageFile, overwrite: true);
            }
            else
            {
                throw new CacheException(CacheResultStatus.InvalidCachePath, "import_path_missing", $"Import path missing: {inputPath}");
            }

            if (afterSwap == null) File.Move(stageFile, fullTarget, overwrite: true);
            else
            {
                var previous = stageFile + ".previous";
                File.Replace(stageFile, fullTarget, previous);
                try { afterSwap(); }
                catch
                {
                    File.Replace(previous, fullTarget, null);
                    throw;
                }
                try { File.Delete(previous); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return 1;
        }
        finally
        {
            if (File.Exists(stageFile))
            {
                File.Delete(stageFile);
            }
        }
    }

    // Keep the exact file object open across the rename. If registration fails, never
    // delete by target name: another process could already have replaced that name.
    private static void RestoreMissingFile(ZipArchiveEntry entry, string stageFile, string fullTarget, Action afterSwap)
    {
        const uint writeAndDelete = 0x40000000 | 0x00010000;
        const uint createNew = 1;
        using var handle = CreateFileW(stageFile, writeAndDelete, FileShare.Read | FileShare.Delete,
            IntPtr.Zero, createNew, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("save_stage_create_failed", Marshal.GetLastWin32Error());
        using var output = new FileStream(handle, FileAccess.Write);
        using (var input = entry.Open()) input.CopyTo(output);
        output.Flush(true);
        File.Move(stageFile, fullTarget, overwrite: false);
        try { afterSwap(); }
        catch (Exception error)
        {
            const int fileDispositionInfo = 4;
            int delete = 1;
            if (!SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, sizeof(int)))
                throw new IOException("save_registration_rollback_failed", error);
            throw;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint attributes, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int type, ref int value, int size);

    private static long ExtractZipToStage(string zipPath, string stageRoot)
    {
        var count = 0L;
        var normalizedRoot = Path.GetFullPath(stageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Name)) continue;
            var destination = SafePath.TryResolveUnderRoot(stageRoot, entry.FullName);
            if (Path.IsPathRooted(entry.FullName) || destination == null)
                throw new CacheException(CacheResultStatus.InvalidCachePath, "zip_path_escape", "Invalid archive entry");
            if (!destination.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new CacheException(CacheResultStatus.InvalidCachePath, "zip_path_escape", $"ZIP entry escapes target path: {entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? stageRoot);
            entry.ExtractToFile(destination, overwrite: true);
            count++;
        }
        return count;
    }

    private static long CopyDirectoryToStage(string inputPath, string stageRoot)
    {
        if ((File.GetAttributes(inputPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new CacheException(CacheResultStatus.InvalidCachePath, "input_is_reparse_point", $"Import source directory is a reparse point: {inputPath}");
        }

        var count = 0L;
        var pending = new Stack<string>();
        pending.Push(inputPath);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var dir in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new CacheException(CacheResultStatus.InvalidCachePath, "input_contains_reparse_point", $"Import source contains reparse point: {dir}");
                }
                pending.Push(dir);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new CacheException(CacheResultStatus.InvalidCachePath, "input_contains_reparse_point", $"Import source contains reparse point: {file}");
                }
                var relative = Path.GetRelativePath(inputPath, file);
                var destination = Path.Combine(stageRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? stageRoot);
                File.Copy(file, destination, overwrite: true);
                count++;
            }
        }
        return count;
    }

    private static void DeleteDirectoryClearingReadOnly(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }
        }
        Directory.Delete(path, recursive: true);
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars).Trim();
    }
}
