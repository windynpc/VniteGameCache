using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;
using static VniteGameCache.Caching.LocalCacheDiff;

namespace VniteGameCache.Caching;

public sealed record PatchBundle(string Path, int Files, long SizeBytes, string SourceFingerprint);
public sealed record PatchRestore(string Bundle, string BeforeRestore, int Files);

public sealed class LocalPatchVault(SqliteConnectionFactory factory)
{
    private sealed record Entry(string RelativePath, long Size, string? Sha256);
    private sealed record Manifest(string GameId, string SourceFingerprint, string Purpose, Entry[] Entries);
    private readonly LocalCacheDiff audit = new(factory);
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string Root(GameRecord game)
    {
        var root = Path.Combine(VgcPaths.DataRoot, "local-patches", Digest(Encoding.UTF8.GetBytes(game.GameId)));
        Separate(root, game.CacheRoot);
        Separate(root, game.SourceRoot);
        SaveRadar.EnsureLocalUnlinked(root);
        return root;
    }

    private static Mutex Lock(string id) => RuntimeGameLock.TryAcquire(id) ?? throw new IOException("game_running");

    public PatchBundle Backup(string gameId) => Backup(gameId, null);

    public PatchBundle Backup(string gameId, IEnumerable<string>? selectedRelativePaths)
    {
        using var lease = Lock(gameId);
        var game = audit.Game(gameId);
        if (game.CacheStatus is CacheStatus.Running or CacheStatus.Copying or CacheStatus.Verifying or CacheStatus.Checking)
            throw new IOException("patch_cache_busy");
        return BackupLocked(game, selectedRelativePaths);
    }

    private static bool AllowedKind(string kind) => kind is "LocalPatchOrMod" or "OtherAdded" or "Translation";

    private static bool AllowedPath(string relative) => !relative.Split('/').Any(p =>
        Noise(p) || p.StartsWith(".vgc-", StringComparison.OrdinalIgnoreCase) || p.Contains('~'));

    public static bool CanSelect(LocalDifference item) =>
        item.Change is "Added" or "Modified" && AllowedKind(item.Kind) && AllowedPath(item.RelativePath);

    internal PatchBundle BackupLocked(GameRecord game, IEnumerable<string>? selectedRelativePaths = null)
    {
        var report = audit.Scan(game);
        if (report.SourceFingerprint == null || report.SkippedLinks) throw new IOException("patch_baseline_unknown_or_link");
        string[] paths;
        if (selectedRelativePaths == null)
            paths = report.Items.Where(i => i.Kind == "LocalPatchOrMod").Select(i => i.RelativePath).ToArray();
        else
        {
            var available = report.Items.Where(CanSelect).ToDictionary(i => i.RelativePath, Names);
            var selected = new HashSet<string>(Names);
            foreach (var value in selectedRelativePaths)
            {
                if (string.IsNullOrWhiteSpace(value) || !available.TryGetValue(Relative(value), out var item))
                    throw new IOException("invalid_patch_selection");
                selected.Add(item.RelativePath);
            }
            paths = selected.Order(Names).ToArray();
        }
        if (paths.Length == 0) throw new IOException("no_local_patches");
        return Publish(game, report.SourceFingerprint, paths, false);
    }

    internal void PreserveUnverified(GameRecord game, string fingerprint, string[] paths) =>
        Publish(game, fingerprint, paths, true);

    private PatchBundle Publish(GameRecord game, string fingerprint, string[] paths, bool before)
    {
        var root = Root(game);
        var stage = Under(root, ".stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var entries = new List<Entry>();
            foreach (var relative in paths)
            {
                var source = Under(game.CacheRoot, relative);
                if (before && !Exists(source)) { entries.Add(new(relative, 0, null)); continue; }
                var destination = Under(stage, "files/" + relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var input = File.OpenRead(source);
                var hash = Convert.ToHexString(SHA256.HashData(input));
                input.Position = 0;
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                if (TranslationAssets.Hash(destination) != hash) throw new IOException("patch_copy_failed");
                entries.Add(new(relative, input.Length, hash));
            }
            var current = audit.Game(game.GameId);
            if (!Names.Equals(current.CacheRoot, game.CacheRoot) || audit.Load(current).Fingerprint != fingerprint) throw new IOException("patch_baseline_changed");
            var prefix = before ? "before-" : "bundle-";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Manifest(game.GameId, fingerprint, prefix, entries.ToArray()));
            if (bytes.Length > 16 * 1024 * 1024) throw new IOException("patch_manifest_limit");
            using (var output = File.Open(Under(stage, "manifest.json"), FileMode.CreateNew, FileAccess.Write))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            var final = Under(root, $"{prefix}{DateTime.UtcNow.Ticks:D19}-{Digest(bytes)}");
            Directory.Move(stage, final);
            return new(final, entries.Count, entries.Sum(e => e.Size), fingerprint);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    private static bool Exists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("patch_target_unsafe");
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static Manifest Read(GameRecord game, string path, Baseline baseline)
    {
        var root = Root(game);
        var name = Path.GetFileName(path);
        if (!Names.Equals(Path.GetDirectoryName(path), root) || !name.StartsWith("bundle-", StringComparison.Ordinal) ||
            name.Length != 91 || name[26] != '-' || !name[7..26].All(char.IsAsciiDigit))
            throw new IOException("unmanaged_patch_bundle");
        SaveRadar.EnsureLocalUnlinked(path);
        using var input = File.OpenRead(Under(path, "manifest.json"));
        if (input.Length > 16 * 1024 * 1024) throw new IOException("patch_manifest_limit");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (Digest(bytes) != name[27..]) throw new IOException("patch_manifest_corrupt");
        var manifest = JsonSerializer.Deserialize<Manifest>(bytes);
        if (manifest == null || manifest.GameId != game.GameId || manifest.Purpose != "bundle-" || manifest.Entries is not { Length: > 0 } ||
            baseline.Fingerprint == null || manifest.SourceFingerprint != baseline.Fingerprint)
            throw new IOException("patch_version_mismatch");
        var seen = new HashSet<string>(Names);
        foreach (var item in manifest.Entries)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.RelativePath)) throw new IOException("invalid_patch_entry");
            var relative = Relative(item.RelativePath);
            baseline.Files.TryGetValue(relative, out var original);
            if (relative != item.RelativePath || !seen.Add(relative) || !IsDigest(item.Sha256) || item.Size < 0 ||
                !AllowedPath(relative) || !AllowedKind(Kind(relative, original != null, original?.Role)))
                throw new IOException("invalid_patch_entry");
            var payload = Under(path, "files/" + relative);
            if (new FileInfo(payload).Length != item.Size || TranslationAssets.Hash(payload) != item.Sha256)
                throw new IOException("patch_payload_corrupt");
        }
        return manifest;
    }

    private static void RequireOriginal(GameRecord game, Baseline baseline, string relative)
    {
        var target = Under(game.CacheRoot, relative);
        if (baseline.Files.TryGetValue(relative, out var original))
        {
            if (!Exists(target) || Compare(new FileInfo(target), original) != null)
                throw new IOException("patch_target_not_verified_original");
        }
        else if (Exists(target)) throw new IOException("patch_target_already_exists");
    }

    private static bool Ready(GameRecord game) =>
        game.CacheStatus == CacheStatus.Ready && game.CacheRevision == game.SourceRevision;

    public string? Restorable(string gameId)
    {
        var game = audit.Game(gameId);
        var root = Root(game);
        if (!Directory.Exists(root)) return null;
        var baseline = audit.Load(game);
        if (!Ready(game) || baseline.Fingerprint == null || !Directory.Exists(game.CacheRoot)) return null;
        foreach (var path in Directory.EnumerateDirectories(root, "bundle-*").OrderDescending(Names))
        {
            try
            {
                var bundle = Read(game, path, baseline);
                foreach (var entry in bundle.Entries) RequireOriginal(game, baseline, entry.RelativePath);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        }
        return null;
    }

    public PatchRestore Restore(string gameId, string? bundle = null)
    {
        using var lease = Lock(gameId);
        var game = audit.Game(gameId);
        var baseline = audit.Load(game);
        if (!Ready(game) || !Directory.Exists(game.CacheRoot)) throw new IOException("patch_cache_not_ready");
        bundle ??= Restorable(gameId) ?? throw new IOException("no_matching_patch_bundle");
        var manifest = Read(game, bundle, baseline);
        foreach (var entry in manifest.Entries) RequireOriginal(game, baseline, entry.RelativePath);
        var backup = Publish(game, manifest.SourceFingerprint, manifest.Entries.Select(e => e.RelativePath).ToArray(), true);
        var stage = Under(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(game.CacheRoot))!,
            ".vgc-patch-stage-" + Guid.NewGuid().ToString("N"));
        var applied = new Stack<(string Target, string? Previous)>();
        var created = new Stack<string>();
        Directory.CreateDirectory(stage);
        try
        {
            for (var i = 0; i < manifest.Entries.Length; i++)
            {
                var entry = manifest.Entries[i];
                var staged = Under(stage, $"new-{i}");
                File.Copy(Under(bundle, "files/" + entry.RelativePath), staged);
                if (TranslationAssets.Hash(staged) != entry.Sha256) throw new IOException("patch_payload_changed");
            }
            var current = audit.Game(gameId);
            if (!Ready(current) || !Names.Equals(current.CacheRoot, game.CacheRoot) || audit.Load(current).Fingerprint != manifest.SourceFingerprint)
                throw new IOException("patch_source_changed");
            for (var i = 0; i < manifest.Entries.Length; i++)
            {
                var relative = manifest.Entries[i].RelativePath;
                RequireOriginal(game, baseline, relative);
                var target = Under(game.CacheRoot, relative);
                var parent = Path.GetDirectoryName(target)!;
                var missing = new Stack<string>();
                for (var p = parent; p != null && !Directory.Exists(p); p = Path.GetDirectoryName(p)) missing.Push(p);
                while (missing.TryPop(out var dir)) { Directory.CreateDirectory(dir); created.Push(dir); }
                var staged = Under(stage, $"new-{i}");
                var previous = baseline.Files.ContainsKey(relative) ? Under(stage, $"old-{i}") : null;
                if (previous == null) File.Move(staged, target);
                else File.Replace(staged, target, previous);
                applied.Push((target, previous));
                if (previous != null && Compare(new FileInfo(previous), baseline.Files[relative]) != null)
                    throw new IOException("patch_target_changed_during_swap");
            }
            applied.Clear();
            return new(bundle, backup.Path, manifest.Entries.Length);
        }
        catch
        {
            while (applied.TryPeek(out var item))
            {
                if (item.Previous == null) File.Delete(item.Target);
                else File.Replace(item.Previous, item.Target, null);
                applied.Pop();
            }
            while (created.TryPop(out var dir)) Directory.Delete(dir);
            throw;
        }
        finally
        {
            if (applied.Count == 0)
            {
                try { Directory.Delete(stage, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
