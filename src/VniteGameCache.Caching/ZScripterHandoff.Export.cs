using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record ZScripterExportOptions(bool IncludeGame = true, string? SaveDirectory = null,
    bool IncludeTranslation = false, bool Deflate = false, string? BakeMToolTranslationPath = null);
public sealed record ZScripterExportPreview(string Engine, IReadOnlyList<string> Issues, long InputBytes,
    int FileCount, IReadOnlyList<string> SaveDirectories)
{
    public bool Ready => Issues.Count == 0;
    public IReadOnlyList<ZScripterTranslation> Translations { get; init; } = [];
    public int LocalPatchCount { get; init; }
    public bool UnverifiedBaseline { get; init; }
    public int Replacements { get; init; }
    public int AffectedFiles { get; init; }
}
public sealed record ZScripterExportReceipt(string ZipPath, string? ExportId, long ZipBytes, int Replacements = 0, int AffectedFiles = 0);
public sealed record ZScripterBaseline(string ExportId, string GameId, string Version, string SaveDirectory,
    string SaveFingerprint, DateTimeOffset ExportedUtc);

public sealed partial class ZScripterHandoff(SqliteConnectionFactory factory, string stateRoot)
{
    private sealed record Member(string Path, long Size, long Stamp);
    private sealed record ExportPlan(ZScripterExportPreview Preview, Member[] Included, string? Version, RpgMakerMToolBaker? Baker = null);
    private static readonly string[] SaveNames = ["save", "saves", "savedata", "userdata"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string DefaultRoot => Path.Combine(
        VniteGameCache.Contracts.VgcPaths.DataRoot, "zscripter-handoff");

    public ZScripterExportPreview PreviewExport(string gameId, ZScripterExportOptions options)
    {
        var game = GetGame(gameId);
        var plan = Plan(game, options, discover: true);
        if (!plan.Preview.Ready || plan.Baker is not { } baker) return plan.Preview;
        try
        {
            foreach (var file in plan.Included.Where(f => baker.Targets(f.Path)))
            {
                using var input = File.OpenRead(LocalCacheDiff.Under(game.CacheRoot, file.Path));
                baker.Write(file.Path, input, Stream.Null);
            }
            return plan.Preview with { Replacements = baker.Replacements, AffectedFiles = baker.AffectedFiles };
        }
        catch (IOException error) { return plan.Preview with { Issues = [error.Message] }; }
    }

    public ZScripterExportReceipt Export(string gameId, ZScripterExportOptions options, string destination, bool outbox)
    {
        using var gameLock = Acquire(gameId);
        var game = GetGame(gameId);
        var plan = Plan(game, options);
        if (!plan.Preview.Ready) throw new IOException(string.Join(Environment.NewLine, plan.Preview.Issues));

        if (plan.Baker != null)
        {
            SaveRadar.EnsureLocalUnlinked(destination);
            SaveRadar.EnsureLocalUnlinked(stateRoot);
        }
        CheckOutsideGames(destination);
        CheckOutsideGames(stateRoot);
        var outputRoot = outbox ? Child(destination, "Outbox") : destination;
        if (!outbox && new DriveInfo(Path.GetPathRoot(outputRoot)!).DriveType != DriveType.Fixed)
            throw new IOException("本机导出请选择固定磁盘目录。");
        if (outbox)
        {
            foreach (var folder in new[] { "Outbox", "Inbox", "Imported", "Conflicts" })
                Directory.CreateDirectory(Child(destination, folder));
        }
        else Directory.CreateDirectory(outputRoot);
        var id = Guid.NewGuid().ToString("N");
        var zip = Child(outputRoot, $"vgc-{id}.zip");
        var staged = zip + ".partial";
        var baselinePath = Child(stateRoot, $"export-{id}.json");
        var saved = new List<(string Path, long Size, string Hash)>();
        var savePrefix = options.SaveDirectory is { } save ? save + "/" : null;
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var compression = options.Deflate ? CompressionLevel.Optimal : CompressionLevel.NoCompression;
                    foreach (var file in plan.Included)
                    {
                        using var input = File.OpenRead(LocalCacheDiff.Under(game.CacheRoot, file.Path));
                        if (input.Length != file.Size) throw new IOException($"导出期间文件已变化：{file.Path}");
                        var relativeSave = savePrefix is not null && file.Path.StartsWith(savePrefix, StringComparison.OrdinalIgnoreCase)
                            ? file.Path[savePrefix.Length..] : null;
                        var entry = archive.CreateEntry(options.IncludeGame || relativeSave is null ? file.Path : relativeSave, compression);
                        using var entryStream = entry.Open();
                        if (relativeSave == null && plan.Baker is { } baker && baker.Targets(file.Path))
                            baker.Write(file.Path, input, entryStream);
                        else if (relativeSave is null) input.CopyTo(entryStream);
                        else
                        {
                            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            var buffer = new byte[65536];
                            int read;
                            while ((read = input.Read(buffer)) > 0)
                            {
                                hash.AppendData(buffer.AsSpan(0, read));
                                entryStream.Write(buffer, 0, read);
                            }
                            saved.Add((relativeSave, file.Size, Convert.ToHexString(hash.GetHashAndReset())));
                        }
                    }
                }
                output.Flush(flushToDisk: true);
            }
            var current = Plan(game, options);
            if (!current.Preview.Ready || current.Version != plan.Version || current.Baker?.DictionaryHash != plan.Baker?.DictionaryHash ||
                !current.Included.SequenceEqual(plan.Included))
                throw new IOException("导出期间游戏文件已变化，请重试。");

            if (options.SaveDirectory is { } directory)
            {
                var baseline = new ZScripterBaseline(id, gameId, plan.Version!, directory,
                    SaveFingerprint(saved), DateTimeOffset.UtcNow);
                Directory.CreateDirectory(stateRoot);
                WriteNewJson(baselinePath, baseline);
            }
            File.Move(staged, zip);
            return new(zip, options.SaveDirectory is null ? null : id, new FileInfo(zip).Length,
                plan.Baker?.Replacements ?? 0, plan.Baker?.AffectedFiles ?? 0);
        }
        catch
        {
            if (!File.Exists(zip) && File.Exists(baselinePath)) File.Delete(baselinePath);
            throw;
        }
        finally { File.Delete(staged); }
    }

    private ExportPlan Plan(GameRecord game, ZScripterExportOptions options, bool allowMissingSave = false, bool discover = false)
    {
        LocalCacheDiff.Separate(game.CacheRoot, game.SourceRoot);
        SaveRadar.EnsureLocalUnlinked(game.CacheRoot);
        if (!Directory.Exists(game.CacheRoot) || !CacheStaging.IsUnlinkedDirectory(game.CacheRoot))
            return new(new("Unknown", ["请先准备完整的本地游戏缓存。"], 0, 0, []), [], null);
        var archive = new ArchiveSourceRepository(factory).GetByGameId(game.GameId);
        var files = Enumerate(game.CacheRoot, skipExcluded: true).ToDictionary(member => member.Path, StringComparer.OrdinalIgnoreCase);
        var profiles = new SaveProfileRepository(factory).ListByGame(game.GameId).Where(profile => profile.IsEnabled)
            .Select(profile => profile.ResolvedPath).Where(Path.IsPathFullyQualified)
            .Select(path => Path.GetRelativePath(game.CacheRoot, path).Replace('\\', '/')).ToArray();
        bool IsSave(string path) => path.Split('/').SkipLast(1).Any(part => SaveNames.Contains(part, StringComparer.OrdinalIgnoreCase)) ||
            Path.GetExtension(path).ToLowerInvariant() is ".rpgsave" or ".rmmzsave" or ".save" ||
            profiles.Any(profile => path.Equals(profile, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(profile + "/", StringComparison.OrdinalIgnoreCase));
        bool IsPatch(string path) => TranslationAssets.IsTranslationMember(path) || TranslationAssets.IsPatchMember(path) ||
            path.Split('/').SkipLast(1).Any(part => part.Equals("mods", StringComparison.OrdinalIgnoreCase));

        var issues = new List<string>();
        var engine = EngineFingerprint.Detect(files.Keys).PrimaryEngine;
        var webRoot = "";
        if (engine is "RPG Maker MV" or "RPG Maker MZ")
        {
            var prefix = engine == "RPG Maker MV" ? "rpg" : "rmmz";
            var suffix = $"js/{prefix}_core.js";
            var roots = files.Keys.Where(path => path.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/" + suffix, StringComparison.OrdinalIgnoreCase)).Select(path => path[..^suffix.Length]).ToArray();
            if (roots.Length != 1) issues.Add("无法确定唯一游戏入口或缺少核心 JS。");
            if (roots.Length == 1)
            {
                webRoot = roots[0];
                Require("index.html");
                Require("js/main.js");
                foreach (var part in new[] { "core", "managers", "objects", "scenes", "sprites", "windows" })
                    Require($"js/{prefix}_{part}.js");
                Require("data/System.json");
                Require("data/MapInfos.json");
                try
                {
                    if (files.TryGetValue(webRoot + "data/System.json", out var system) && system.Size > 0)
                    {
                        using var json = ReadJson(game.CacheRoot, system.Path);
                        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("System.json");
                    }
                    if (files.TryGetValue(webRoot + "data/MapInfos.json", out var mapInfos) && mapInfos.Size > 0)
                    {
                        using var json = ReadJson(game.CacheRoot, mapInfos.Path);
                        foreach (var entry in json.RootElement.EnumerateArray())
                        {
                            if (entry.ValueKind == JsonValueKind.Null) continue;
                            if (!entry.TryGetProperty("id", out var value) || !value.TryGetInt32(out var id) || id <= 0)
                                throw new JsonException("MapInfos.json");
                            var relative = $"data/Map{id:D3}.json";
                            Require(relative);
                            if (files.TryGetValue(webRoot + relative, out var map) && map.Size > 0)
                            {
                                using var mapData = ReadJson(game.CacheRoot, map.Path);
                                if (mapData.RootElement.ValueKind != JsonValueKind.Object)
                                    issues.Add($"地图文件格式无效：{map.Path}");
                            }
                        }
                    }
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException)
                {
                    issues.Add("System.json、MapInfos.json 或地图文件格式无效。");
                }
            }
        }
        else if (engine == "Ren'Py")
        {
            Require("renpy/__init__.py");
            Require("renpy/bootstrap.py");
            if (!files.Values.Any(file => file.Size > 0 && file.Path.StartsWith("game/", StringComparison.OrdinalIgnoreCase) &&
                    (file.Path.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) || file.Path.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase))))
                issues.Add("缺少 game/ 下可识别的 Ren'Py 核心脚本。");
        }
        else issues.Add("仅支持具有完整松散资源的 RPG Maker MV/MZ 和 Ren'Py。");

        var saveOptions = engine == "Ren'Py" ? new[] { "game/saves" } :
            new[] { webRoot + "save", "save" }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var saveDirectories = saveOptions.Where(path => Directory.Exists(Child(game.CacheRoot, path))).ToArray();
        var selectedSave = options.SaveDirectory;
        if (selectedSave is not null && !(allowMissingSave ? saveOptions : saveDirectories)
            .Contains(selectedSave, StringComparer.Ordinal))
            issues.Add("请选择已确认的游戏内存档目录。");
        if (!options.IncludeGame && selectedSave is null) issues.Add("仅导出存档时必须选择存档目录。");
        var body = files.Values.Where(file => !IsSave(file.Path) && !IsPatch(file.Path))
            .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var version = issues.Count == 0 && selectedSave is not null ? Digest(new
        {
            game.SourceRevision,
            Archive = archive is null ? null : TranslationAssets.ReadArchiveFingerprint(game, archive) ?? TranslationAssets.ArchiveVersion(game, archive),
            Engine = engine,
            Members = body.Select(file => new { file.Path, file.Size, file.Stamp }),
            Core = body.Where(file => file.Path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                file.Path.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) ||
                file.Path.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase) ||
                file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .Select(file => new { file.Path, Hash = TranslationAssets.Hash(Child(game.CacheRoot, file.Path)) }).ToArray()
        }) : null;

        // Keep the pre-existing PC version calculation independent of all ZIP-only choices.
        var translations = new List<ZScripterTranslation>();
        RpgMakerMToolBaker? baker = null;
        var canBake = engine is "RPG Maker MV" or "RPG Maker MZ" &&
            (webRoot.Length == 0 || webRoot.Equals("www/", StringComparison.OrdinalIgnoreCase));
        var selected = options.BakeMToolTranslationPath?.Replace('\\', '/');
        foreach (var file in files.Values.Where(f => !IsSave(f.Path) && RpgMakerMToolBaker.IsDictionary(f.Path) &&
                     (discover || string.Equals(f.Path, selected, StringComparison.OrdinalIgnoreCase))))
        {
            try
            {
                var dictionary = new RpgMakerMToolBaker(game.CacheRoot, file.Path, webRoot);
                translations.Add(new(file.Path, dictionary.Entries, canBake));
                if (canBake && options.IncludeGame && string.Equals(file.Path, selected, StringComparison.OrdinalIgnoreCase))
                    baker = dictionary;
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                translations.Add(new(file.Path, 0, false, "词典无效、不可读或超过 8 MiB"));
            }
        }
        if (selected != null && baker == null)
            issues.Add("注入需要 MV/MZ 本体及缓存中有效的 MTool 相对路径词典。");
        if (discover)
        {
            foreach (var path in files.Keys.Where(p => !IsSave(p) && TranslationAssets.IsTranslationMember(p) &&
                         !RpgMakerMToolBaker.IsDictionary(p)))
                translations.Add(new(path, 0, false, "原始译文，不可注入"));
            var tl = files.Keys.Count(path => path.StartsWith("game/tl/", StringComparison.OrdinalIgnoreCase) && !IsSave(path));
            if (tl > 0) translations.Add(new("game/tl/", tl, false));
        }
        var audit = discover ? new LocalCacheDiff(factory).Scan(game) : null;
        var included = files.Values.Where(file =>
                selectedSave is not null && file.Path.StartsWith(selectedSave + "/", StringComparison.OrdinalIgnoreCase) &&
                    IsSupportedSave(selectedSave, file.Path[(selectedSave.Length + 1)..]) ||
                options.IncludeGame && !IsSave(file.Path) && (options.IncludeTranslation || !IsPatch(file.Path) && !RpgMakerMToolBaker.IsDictionary(file.Path)))
            .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!allowMissingSave && selectedSave is not null && !included.Any(file => file.Path.StartsWith(selectedSave + "/", StringComparison.OrdinalIgnoreCase)))
            issues.Add("所选存档目录没有可导出的存档。");
        return new(new(engine, issues, included.Sum(file => file.Size), included.Length, saveDirectories)
        {
            Translations = translations,
            LocalPatchCount = audit?.Items.Count(i => i.Kind == "LocalPatchOrMod") ?? 0,
            UnverifiedBaseline = audit?.HasUnverified ?? false
        }, included, version, baker);

        void Require(string relative)
        {
            if (!files.TryGetValue(webRoot + relative, out var member) || member.Size == 0 || IsSave(member.Path) || IsPatch(member.Path))
                issues.Add($"缺少核心文件：{webRoot}{relative}");
        }
    }

    private GameRecord GetGame(string gameId) => new GameRepository(factory).GetById(gameId)
        ?? throw new IOException("找不到游戏记录。");

    private Mutex Acquire(string gameId)
    {
        var game = GetGame(gameId);
        if (game.CacheStatus is CacheStatus.Running or CacheStatus.Checking or CacheStatus.Copying or CacheStatus.Verifying ||
            new TaskRepository(factory).ListByGame(gameId).Any(task => task.State is TaskState.Checking or TaskState.Copying or
                TaskState.Verifying or TaskState.Cleaning or TaskState.Launching or TaskState.Running or TaskState.SyncingSaves))
            throw new IOException("请先退出游戏并等待缓存任务完成。");
        return RuntimeGameLock.TryAcquire(gameId) ?? throw new IOException("游戏或缓存正在使用中。");
    }

    private void CheckOutsideGames(string directory)
    {
        var games = new GameRepository(factory).List();
        TranslationAssets.EnsureOutside(directory, games.SelectMany(game => new[] { game.SourceRoot, game.CacheRoot }));
    }

    private static string Child(string root, string relative) =>
        TranslationAssets.SafePath(root, relative) ?? throw new IOException($"不安全的路径：{relative}");

    private static IEnumerable<Member> Enumerate(string root, bool skipExcluded)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if ((attributes & FileAttributes.ReparsePoint) != 0 || Excluded(Path.GetFileName(path), isDirectory))
                {
                    if (skipExcluded) continue;
                    throw new IOException($"不支持跨端交换的存档成员：{relative}");
                }
                _ = Child(root, relative);
                if (isDirectory) pending.Push(path);
                else
                {
                    var info = new FileInfo(path);
                    yield return new(relative, info.Length, info.LastWriteTimeUtc.Ticks);
                }
            }
        }
    }

    private static bool Excluded(string name, bool directory) =>
        name.StartsWith(".vgc-", StringComparison.OrdinalIgnoreCase) ||
        (directory ? name.ToLowerInvariant() is "log" or "logs" or "tmp" or "temp" or "cache"
            : Path.GetExtension(name).ToLowerInvariant() is ".log" or ".tmp" or ".temp" or ".dmp" or ".partial" ||
                name.ToLowerInvariant() is "thumbs.db" or "desktop.ini");

    private static JsonDocument ReadJson(string root, string relative)
    {
        using var stream = File.OpenRead(Child(root, relative));
        return JsonDocument.Parse(stream);
    }

    private static string SaveFingerprint(IEnumerable<(string Path, long Size, string Hash)> files) =>
        Digest(files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .Select(file => new { Path = file.Path.ToUpperInvariant(), file.Size, file.Hash }));

    private static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    private static void WriteNewJson<T>(string path, T value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew);
        JsonSerializer.Serialize(stream, value, Json);
        stream.Flush(flushToDisk: true);
    }
}
