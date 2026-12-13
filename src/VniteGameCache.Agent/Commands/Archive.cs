using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> ArchiveMigrationDryRunCliAsync(string[] args)
    {
        var outputRoot = RequireOption(args, "--output-root");
        var libraryRoots = new List<string>();
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--library-root", StringComparison.OrdinalIgnoreCase))
            {
                libraryRoots.Add(args[i + 1]);
            }
        }

        var registeredOnly = args.Any(arg => arg.Equals("--registered-only", StringComparison.OrdinalIgnoreCase));
        if (libraryRoots.Count == 0 && !registeredOnly)
        {
            throw new ArgumentException("At least one --library-root is required unless --registered-only is set.");
        }

        long minimumFreeSpaceBytes = 0;
        var minFreeMbText = ReadOption(args, "--min-free-mb");
        if (!string.IsNullOrWhiteSpace(minFreeMbText) && long.TryParse(minFreeMbText, out var minFreeMb) && minFreeMb > 0)
        {
            minimumFreeSpaceBytes = minFreeMb * 1024L * 1024L;
        }

        GameRepository? games = null;
        ArchiveSourceRepository? archiveSources = null;
        var dbPath = ReadOption(args, "--db-path");
        if (!string.IsNullOrWhiteSpace(dbPath))
        {
            if (!File.Exists(dbPath))
            {
                await WriteJsonAsync(new { success = false, error = "database_not_found", db_path = dbPath });
                return 10;
            }

            // Strictly read-only: bypass MigrationRunner and stale task recovery so preview never mutates the DB.
            var readOnlyFactory = OpenReadOnlyFactory(dbPath);
            games = new GameRepository(readOnlyFactory);
            archiveSources = new ArchiveSourceRepository(readOnlyFactory);
        }

        var service = new DirectoryToZipMigrationPreviewService(games, archiveSources);
        var result = service.Preview(new DirectoryToZipMigrationOptions(
            SourceRoots: libraryRoots,
            OutputRoot: outputRoot,
            MinimumFreeSpaceBytes: minimumFreeSpaceBytes,
            IncludeRegisteredGamesOnly: registeredOnly));
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> ArchiveImportCliAsync(string[] args)
    {
        var archivePath = Path.GetFullPath(RequireOption(args, "--archive-path"));
        var cacheBase = Path.GetFullPath(RequireOption(args, "--cache-root"));
        var selectedExecutable = RequireOption(args, "--executable-relative-path").Replace('\\', '/');
        var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
        var preview = await ArchivePreview.ReadAsync(archivePath, sevenZip);
        if (!preview.Supported || !preview.ExecutableCandidates.Contains(selectedExecutable, StringComparer.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(new { success = false, error = "archive_preview_invalid", preview });
            return 20;
        }
        var archiveInfo = new FileInfo(archivePath);

        var factory = OpenFactory(args);
        var games = new GameRepository(factory);
        var sources = new ArchiveSourceRepository(factory);
        var gameId = CandidateIds.GameIdFromSourceRoot(archivePath);
        using var importLease = VniteGameCache.Contracts.RuntimeGameLock.TryAcquire(gameId);
        if (importLease == null) return 20;
        var existing = games.GetById(gameId);
        if (existing is not null)
        {
            var existingSource = sources.GetByGameId(gameId);
            if (existingSource is null ||
                !string.Equals(existingSource.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(new { success = false, error = "archive_identity_conflict", game_id = gameId });
                return 20;
            }
            var changed = existingSource.ArchiveSizeBytes != archiveInfo.Length ||
                existingSource.ArchiveLastWriteUtc.UtcDateTime != archiveInfo.LastWriteTimeUtc ||
                existingSource.FileCount != preview.FileCount ||
                existingSource.ExpandedBytes != preview.ExpandedBytes ||
                !string.Equals(existingSource.ExecutableRelativePath, selectedExecutable, StringComparison.OrdinalIgnoreCase);
            if (changed)
            {
                if (Directory.Exists(existing.CacheRoot) && Directory.EnumerateFileSystemEntries(existing.CacheRoot).Any())
                {
                    await WriteJsonAsync(new { success = false, error = "archive_cache_requires_review",
                        message = "旧缓存非空。请先备份存档并使用单游戏安全清理，再重新导入这个压缩包。", game_id = gameId });
                    return 20;
                }
                var newExecutable = Path.GetFullPath(Path.Combine(existing.CacheRoot,
                    selectedExecutable.Replace('/', Path.DirectorySeparatorChar)));
                if (!newExecutable.StartsWith(existing.CacheRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(new { success = false, error = "invalid_executable_path" });
                    return 20;
                }
                var updatedSource = existingSource with {
                    ExecutableRelativePath = selectedExecutable,
                    ExpandedBytes = preview.ExpandedBytes,
                    FileCount = preview.FileCount,
                    ArchiveSizeBytes = archiveInfo.Length,
                    ArchiveLastWriteUtc = archiveInfo.LastWriteTimeUtc
                };
                sources.Upsert(updatedSource);
                try
                {
                    games.Update(existing with {
                        ExecutablePath = newExecutable,
                        ExecutableRelativePath = selectedExecutable,
                        WorkingDirectory = Path.GetDirectoryName(newExecutable)!,
                        WorkingDirectoryRelativePath = Path.GetRelativePath(existing.CacheRoot, Path.GetDirectoryName(newExecutable)!).Replace('\\', '/'),
                        CacheStatus = CacheStatus.NotCached,
                        SourceRevision = checked(existing.SourceRevision + 1),
                        CacheRevision = 0,
                        CacheSizeBytes = 0
                    });
                }
                catch
                {
                    sources.Upsert(existingSource);
                    throw;
                }
            }
            Directory.CreateDirectory(existing.CacheRoot);
            await WriteJsonAsync(new
            {
                success = true,
                already_imported = !changed,
                refreshed = changed,
                imported_games = new[] { new {
                    game_id = existing.GameId, source_root = existing.SourceRoot, archive_path = archivePath,
                    display_name = existing.DisplayName, cache_root = existing.CacheRoot,
                    executable_path = changed ? Path.Combine(existing.CacheRoot, selectedExecutable.Replace('/', Path.DirectorySeparatorChar)) : existing.ExecutablePath,
                    launch_mode = "Direct"
                } }
            });
            return 0;
        }

        var name = ReadOption(args, "--display-name") ?? Path.GetFileNameWithoutExtension(archivePath);
        var cacheRoot = CacheRootBuilder.Build(cacheBase, name, gameId);
        if (!cacheRoot.StartsWith(cacheBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(new { success = false, error = "invalid_cache_root" });
            return 20;
        }
        var executable = Path.GetFullPath(Path.Combine(cacheRoot, selectedExecutable.Replace('/', Path.DirectorySeparatorChar)));
        if (!executable.StartsWith(cacheRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(new { success = false, error = "invalid_executable_path" });
            return 20;
        }
        Directory.CreateDirectory(cacheRoot);

        var now = DateTimeOffset.UtcNow;
        var game = new GameRecord
        {
            GameId = gameId,
            VniteGameId = args.Contains("--standalone") ? null : gameId,
            DisplayName = name,
            SourceRoot = Path.GetDirectoryName(archivePath)!,
            CacheRoot = cacheRoot,
            ExecutablePath = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            ExecutableRelativePath = selectedExecutable,
            WorkingDirectoryRelativePath = Path.GetRelativePath(cacheRoot, Path.GetDirectoryName(executable)!).Replace('\\', '/'),
            CreatedUtc = now,
            UpdatedUtc = now
        };
        games.Create(game);
        try
        {
            sources.Upsert(new ArchiveSourceRecord
            {
                GameId = gameId,
                ArchivePath = archivePath,
                ExecutableRelativePath = selectedExecutable,
                ExpandedBytes = preview.ExpandedBytes,
                FileCount = preview.FileCount,
                ArchiveSizeBytes = archiveInfo.Length,
                ArchiveLastWriteUtc = archiveInfo.LastWriteTimeUtc
            });
        }
        catch
        {
            games.Delete(gameId);
            throw;
        }
        await WriteJsonAsync(new
        {
            success = true,
            imported_games = new[] { new {
                game_id = gameId, source_root = game.SourceRoot, archive_path = archivePath,
                display_name = name, cache_root = cacheRoot, executable_path = executable, launch_mode = "Direct"
            } }
        });
        return 0;
    }
}
