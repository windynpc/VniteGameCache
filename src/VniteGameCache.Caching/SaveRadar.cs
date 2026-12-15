using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record RadarRoot(string Path, string Reason, bool EngineMatch);
public sealed record ExistingSave(string Path, int FileCount, long TotalBytes, DateTime ModifiedUtc, string Reason, bool EngineMatch);
public sealed record RadarFile(string Path, long Length, DateTime ModifiedUtc);
public sealed record RadarCandidate(string Path, DateTime ModifiedUtc, string Reason, bool EngineMatch);
public sealed record RadarResult(
    DateTimeOffset CompletedUtc,
    IReadOnlyList<RadarCandidate> Candidates,
    string? Diagnostic = null,
    string? SnapshotStatus = null);
public sealed record NativeSaveCoverage(DateTimeOffset CapturedUtc, string[]? Paths, bool Final = false);
public sealed record RadarProfileOptions(string ProfileId, int Keep = 3);

public enum SaveCoverage { Covered, NotCovered, Unknown }

public static class SaveRadar
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    internal static readonly string[] Common = ["UserData", "save", "saves", "savedata", "www/save", "game/saves"];
    private static string LocalRoot => VniteGameCache.Contracts.VgcPaths.DataRoot;

    public static string ResultPath(string gameId) => StatePath(gameId, "result");
    public static string CoveragePath(string gameId) => StatePath(gameId, "coverage");
    public static string OptionsPath(string gameId) => StatePath(gameId, "options");
    private static string StatePath(string gameId, string kind) =>
        Path.Combine(LocalRoot, "save-radar", $"{Guid.Parse(gameId):D}.{kind}.json");

    public static string TimelineMetaPath(string profileId) => SaveTimelineMeta.PathIn(SnapshotRoot(profileId));

    public static string SnapshotRoot(string profileId) => Path.Combine(LocalRoot, "save-radar", "snapshots",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileId))));

    public static T? ReadCompatible<T>(Func<string,string> path, string id, string? legacy)
    {
        var current = path(id);
        EnsureLocalUnlinked(current);
        // A JSON null is a deliberate opt-out and must shadow the old file.
        return Read<T>(File.Exists(current) || !Guid.TryParse(legacy, out _) ? current : path(legacy!));
    }

    public static T? Read<T>(string path)
    {
        EnsureLocalUnlinked(path);
        if (!File.Exists(path)) return default;
        using var stream = File.OpenRead(path);
        return stream.Length <= 128 * 1024 ? JsonSerializer.Deserialize<T>(stream, Json) : default;
    }

    public static void Write<T>(string path, T value)
    {
        EnsureLocalUnlinked(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static IReadOnlyList<RadarRoot> Roots(string cacheRoot, IEnumerable<string> engines,
        IEnumerable<string> attributedPaths, IEnumerable<string> userRoots)
    {
        var enginePaths = new Dictionary<string, string>(Paths);
        foreach (var engine in engines)
        {
            switch (engine)
            {
                case "RPG Maker MV": enginePaths["www/save"] = engine; enginePaths["save"] = engine; break;
                case "RPG Maker MZ": enginePaths["save"] = engine; enginePaths["www/save"] = engine; break;
                case "Ren'Py": enginePaths["game/saves"] = engine; break;
                case "Wolf RPG": enginePaths["save"] = engine; break;
                case "KiriKiri" or "KiriKiri 2" or "KiriKiri Z": enginePaths["savedata"] = engine; break;
            }
        }

        return Common.Select(relative =>
            new RadarRoot(Path.GetFullPath(relative, cacheRoot),
                enginePaths.TryGetValue(relative, out var engine) ? $"引擎指纹 {engine} 的常见存档目录" : "缓存内常见存档目录",
                enginePaths.ContainsKey(relative)))
            .Concat(attributedPaths.Where(path => Path.IsPathFullyQualified(path) &&
                userRoots.Any(root => !string.IsNullOrWhiteSpace(root) && IsBelow(root, path)))
                .Select(path => new RadarRoot(Path.GetFullPath(path), "Vnite 已关联此游戏的存档路径", false)))
            .DistinctBy(root => root.Path, Paths).ToArray();
    }

    public static IReadOnlyList<ExistingSave> ScanExisting(SqliteConnectionFactory factory, string gameId)
    {
        var games = new GameRepository(factory);
        var game = games.GetById(gameId) ?? throw new IOException("game_not_found");
        var engines = Indexing.EngineFingerprint.FromIndex(factory, gameId).Candidates.Select(c => c.Engine).ToArray();
        var binding = games.Bindings(gameId).FirstOrDefault(b => b.IsDefaultVnite && b.State == "Managed");
        NativeSaveCoverage? coverage = null;
        if (Guid.TryParse(binding?.ExternalId, out var external))
        {
            try { coverage = Read<NativeSaveCoverage>(CoveragePath(external.ToString())); }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                // Missing attribution must never widen the user-directory scan.
            }
        }
        return ScanExisting(game, engines, coverage is { Final: true, Paths: { Length: <= 32 } paths } ? paths : []);
    }

    public static IReadOnlyList<ExistingSave> ScanExisting(GameRecord game, IReadOnlyList<string> engines,
        IReadOnlyList<string> vniteSavePaths)
    {
        static string Folder(Environment.SpecialFolder folder) =>
            Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        var home = Folder(Environment.SpecialFolder.UserProfile);
        string[] users = [Folder(Environment.SpecialFolder.ApplicationData), Folder(Environment.SpecialFolder.LocalApplicationData),
            Folder(Environment.SpecialFolder.MyDocuments), Path.Combine(home, "AppData", "LocalLow"), Path.Combine(home, "Saved Games")];
        var results = new List<ExistingSave>();
        var cache = !string.IsNullOrWhiteSpace(game.CacheRoot) && Path.IsPathFullyQualified(game.CacheRoot) &&
            !game.CacheRoot.Split('/', '\\').Contains("..");
        var roots = new List<RadarRoot>();
        if (cache)
        {
            roots.AddRange(Roots(game.CacheRoot, engines, [], users));
            var working = game.WorkingDirectoryRelativePath;
            if (!string.IsNullOrWhiteSpace(working) && working != "." && !Path.IsPathRooted(working))
            {
                try
                {
                    var relative = LocalCacheDiff.Relative(working.TrimEnd('/', '\\'));
                    var nested = Path.GetFullPath(relative, game.CacheRoot);
                    if (IsBelow(game.CacheRoot, nested) && !relative.Split('/').Any(Noise))
                        roots.AddRange(Roots(nested, engines, [], users));
                }
                catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
                {
                    // Ignore invalid metadata. TryScan validates each candidate's entire ancestor chain.
                }
            }
        }
        var attributed = new List<RadarRoot>();
        foreach (var path in vniteSavePaths.Take(32))
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Split('/', '\\').Any(Noise) ||
                    path.Split('/', '\\').Contains("..")) continue;
                if (users.Any(user => Path.IsPathFullyQualified(user) && IsBelow(user, path)))
                    attributed.Add(new(Path.GetFullPath(path), "Vnite 已关联此游戏的存档路径", false));
            }
            catch (ArgumentException) { }
        }
        foreach (var root in roots.Concat(attributed).DistinctBy(r => r.Path, Paths))
        {
            if (!string.IsNullOrWhiteSpace(game.SourceRoot) && Overlap(game.SourceRoot, root.Path)) continue;
            var files = TryScan(root.Path, TimeSpan.FromMilliseconds(350), out _);
            if (files is { Count: > 0 })
                results.Add(new(root.Path, files.Count, files.Sum(f => f.Length), files.Max(f => f.ModifiedUtc),
                    root.Reason, root.EngineMatch));
        }
        return results.OrderByDescending(r => r.ModifiedUtc).ToArray();
    }

    public static IReadOnlyList<RadarFile> Scan(string root, TimeSpan timeout, bool snapshot = false)
    {
        var budget = Stopwatch.StartNew();
        var result = new List<RadarFile>();
        var count = 0;
        EnsureLocalUnlinked(root);
        if (File.Exists(root))
        {
            if (snapshot || !Noise(Path.GetFileName(root))) Add(new FileInfo(root));
            return result;
        }
        if (Directory.Exists(root)) Visit(new DirectoryInfo(root), 0);
        return result;

        void Visit(DirectoryInfo directory, int depth)
        {
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if (++count > 1024 || budget.Elapsed >= timeout)
                    throw new IOException("save_radar_scan_limit");
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (snapshot) throw new IOException("save_snapshot_link");
                    continue;
                }
                if (item is DirectoryInfo child)
                {
                    if (depth < 3 && !Noise(child.Name)) Visit(child, depth + 1);
                    else if (snapshot) throw new IOException("save_snapshot_depth_limit");
                }
                else if (item is FileInfo file && (snapshot || !Noise(file.Name))) Add(file);
            }
        }

        void Add(FileInfo file) => result.Add(new RadarFile(file.FullName, file.Length, file.LastWriteTimeUtc));
    }

    public static IReadOnlyList<RadarFile>? TryScan(string root, TimeSpan timeout, out string? diagnostic)
    {
        try
        {
            diagnostic = null;
            return Scan(root, timeout);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            diagnostic = error.GetType().Name;
            return null;
        }
    }

    public static IReadOnlyList<RadarCandidate> Changes(RadarRoot root, IEnumerable<RadarFile> before,
        IEnumerable<RadarFile> after, DateTime startedUtc, DateTime endedUtc)
    {
        var old = before.ToDictionary(file => file.Path, Paths);
        return after.Where(file => file.ModifiedUtc >= startedUtc && file.ModifiedUtc <= endedUtc &&
                (!old.TryGetValue(file.Path, out var baseline) || file != baseline))
            .GroupBy(file => Paths.Equals(file.Path, root.Path) ? file.Path : Path.GetDirectoryName(file.Path)!, Paths)
            .Select(group => new RadarCandidate(group.Key, group.Max(file => file.ModifiedUtc), root.Reason, root.EngineMatch))
            .OrderByDescending(candidate => candidate.ModifiedUtc).Take(15).ToArray();
    }

    public static bool CanSnapshot(string path, NativeSaveCoverage? native, DateTimeOffset started, DateTimeOffset now) =>
        AggregateCoverage(path, [native], started, now) == SaveCoverage.NotCovered;

    public static SaveCoverage AggregateCoverage(string path, IEnumerable<NativeSaveCoverage?> sources,
        DateTimeOffset started, DateTimeOffset now)
    {
        var covered = false;
        var seen = false;
        foreach (var native in sources)
        {
            if (native is not { Final: true, Paths: not null } || native.CapturedUtc < started ||
                native.CapturedUtc > now || now - native.CapturedUtc > TimeSpan.FromSeconds(30))
                return SaveCoverage.Unknown;
            seen = true;
            foreach (var other in native.Paths)
            {
                if (string.IsNullOrWhiteSpace(other) || other.Contains('~')) return SaveCoverage.Unknown;
                try
                {
                    EnsureLocalUnlinked(other);
                    covered |= Overlap(path, other);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return SaveCoverage.Unknown;
                }
            }
        }
        return !seen ? SaveCoverage.Unknown : covered ? SaveCoverage.Covered : SaveCoverage.NotCovered;
    }

    public static SaveProfileRecord Confirm(SqliteConnectionFactory factory, string gameId, string path)
    {
        using var mutex = new Mutex(true, RuntimeGameLock.NameFor(gameId) + ".SaveRadarConfirm", out var acquired);
        if (!acquired) throw new IOException("save_confirmation_busy");
        EnsureLocalUnlinked(path);
        if (Scan(path, TimeSpan.FromMilliseconds(350)).Count == 0)
            throw new IOException("save_candidate_unreadable");
        var service = new SaveProfileService(factory);
        return service.List(gameId).FirstOrDefault(profile => OverlapEqual(profile.ResolvedPath, path)) ??
            service.AddOrUpdate(new SaveProfileCreateRequest(gameId, Path.GetFileName(path), SaveProfileSourceType.Absolute, path));
    }

    public static bool Snapshot(string source, string root, int keep, TimeSpan timeout, Func<bool>? stillIdle = null)
    {
        var watch = Stopwatch.StartNew();
        EnsureLocalUnlinked(root);
        if (Overlap(source, root)) throw new IOException("save_snapshot_overlapping_destination");
        var files = Scan(source, timeout, snapshot: true).OrderBy(file => file.Path, Paths).ToArray();
        if (files.Length == 0 || files.Any(file => file.Length > 32 * 1024 * 1024L) ||
            files.Sum(file => file.Length) > 32 * 1024 * 1024L)
            throw new IOException("save_snapshot_size_limit");
        var relativeRoot = Directory.Exists(source) ? source : Path.GetDirectoryName(source)!;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var contents = new List<(string Relative, byte[] Data)>();
        foreach (var file in files)
        {
            EnsureLocalUnlinked(file.Path);
            using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != file.Length) throw new IOException("save_snapshot_source_changed");
            var data = new byte[(int)file.Length];
            for (var i = 0; i < data.Length; i += 65536)
            {
                CheckTime();
                input.ReadExactly(data.AsSpan(i, Math.Min(65536, data.Length - i)));
            }
            var relative = Path.GetRelativePath(relativeRoot, file.Path).Replace('\\', '/');
            var name = Encoding.UTF8.GetBytes(relative);
            hash.AppendData(BitConverter.GetBytes(name.Length));
            hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes(data.Length));
            hash.AppendData(data);
            contents.Add((relative, data));
        }
        CheckTime();
        Directory.CreateDirectory(root);
        using var lease = SaveTimelineMeta.Acquire(root);
        var previous = new DirectoryInfo(root).EnumerateFiles("auto-*.zip").Take(201).ToArray();
        if (previous.Length > 200 || previous.Any(file => (file.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("save_snapshot_retention_limit");
        var ordered = previous.Where(file => IsOwnedSnapshot(file.Name)).OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray();
        var fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        if (ordered.FirstOrDefault()?.Name.EndsWith($"-{fingerprint}.zip", StringComparison.Ordinal) == true)
        {
            Prune(Math.Clamp(keep, 1, 10));
            return false;
        }
        var target = Path.Combine(root, $"auto-{DateTime.UtcNow.Ticks:D19}-{fingerprint}.zip");
        var stage = target + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(stage, ZipArchiveMode.Create))
            {
                foreach (var (relative, data) in contents)
                {
                    CheckTime();
                    using var entry = zip.CreateEntry(relative, CompressionLevel.NoCompression).Open();
                    for (var i = 0; i < data.Length; i += 65536)
                    {
                        CheckTime();
                        entry.Write(data.AsSpan(i, Math.Min(65536, data.Length - i)));
                    }
                }
            }
            CheckTime();
            if (stillIdle?.Invoke() == false) throw new IOException("save_snapshot_new_session");
            File.Move(stage, target);
            Prune(Math.Clamp(keep, 1, 10) - 1);
            return true;
        }
        finally { File.Delete(stage); }

        void Prune(int retainedPrevious)
        {
            Dictionary<string, SaveTimelineMeta.Entry> entries;
            try { entries = SaveTimelineMeta.Read(root); }
            catch (IOException) { return; }
            foreach (var file in ordered.Where(f => entries.GetValueOrDefault(f.Name)?.Pinned != true).Skip(retainedPrevious))
            {
                CheckTime();
                file.Delete();
            }
        }

        void CheckTime()
        {
            if (watch.Elapsed >= timeout) throw new IOException("save_snapshot_timeout");
        }
    }

    public static bool IsOwnedSnapshot(string name) =>
        name.Length == 93 && name.StartsWith("auto-", StringComparison.Ordinal) && name[24] == '-' &&
        name.AsSpan(5, 19).ToString().All(char.IsAsciiDigit) &&
        name.AsSpan(25, 64).ToString().All(char.IsAsciiHexDigit) && name.EndsWith(".zip", StringComparison.Ordinal);

    private static bool Noise(string name) =>
        name.Equals("logs", StringComparison.OrdinalIgnoreCase) || name.Equals("log", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("temp", StringComparison.OrdinalIgnoreCase) || name.Equals("tmp", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".vgc-", StringComparison.OrdinalIgnoreCase) ||
        new[] { ".log", ".tmp", ".temp", ".dmp" }.Contains(Path.GetExtension(name), Paths);

    private static bool Overlap(string a, string b) => OverlapEqual(a, b) || IsBelow(a, b) || IsBelow(b, a);
    private static bool OverlapEqual(string a, string b) =>
        Paths.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)));
    private static bool IsBelow(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    internal static void EnsureLocalUnlinked(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(path[0]) ||
                path[1] != ':' || path[2..].Contains(':'))) ||
            path.Split('/', '\\').Any(s => s != "." && (s.EndsWith('.') || s.EndsWith(' '))))
            throw new IOException("save_radar_nonlocal_path");
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new IOException("save_radar_nonfixed_drive");
        var chain = new Stack<string>();
        for (var part = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); part != null; part = Path.GetDirectoryName(part))
            chain.Push(part);
        foreach (var parent in chain)
        {
            try
            {
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("save_radar_link");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }
}
