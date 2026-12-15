using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public sealed record SaveChange(string Name, string Kind, long? BeforeBytes, long? AfterBytes);
public sealed record SavePoint(DateTimeOffset CreatedUtc, string Source, int FileCount, long TotalBytes,
    string Fingerprint, string ArchivePath, IReadOnlyList<SaveChange> Changes, string? Note = null, bool IsPinned = false);

public sealed class SaveTimeline(SqliteConnectionFactory factory)
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    internal sealed record Slot(long Size, string Hash);
    internal sealed record Manifest(string Hash, Dictionary<string, Slot> Files)
    {
        public long Bytes => Files.Values.Sum(f => f.Size);
    }

    public void Update(string profileId, string archivePath, string? note = null, bool? pinned = null)
    {
        if (note == null && pinned == null) throw new ArgumentException("请选择备注或固定操作。");
        note = note?.Trim();
        if (note?.Length > 120) throw new ArgumentException("备注最多 120 个字符。");
        var root = SaveRadar.SnapshotRoot(profileId);
        using var lease = SaveTimelineMeta.Acquire(root);
        var profile = new SaveProfileRepository(factory).GetById(profileId) ?? throw new IOException("save_profile_not_found");
        var record = Resolve(profile, archivePath);
        Inspect(archivePath, record);
        var entries = SaveTimelineMeta.Read(root);
        var key = Path.GetFileName(archivePath);
        var old = entries.GetValueOrDefault(key);
        var text = note == null ? old?.Note : note.Length == 0 ? null : note;
        var pin = pinned ?? old?.Pinned ?? false;
        if (text == null && !pin) entries.Remove(key);
        else entries[key] = new(text, pin, DateTimeOffset.UtcNow);
        SaveTimelineMeta.Write(root, entries);
    }

    public IReadOnlyList<SavePoint> List(string profileId) => List(profileId, out _);

    public IReadOnlyList<SavePoint> List(string profileId, out string? warning)
    {
        var profile = new SaveProfileRepository(factory).GetById(profileId) ?? throw new IOException("save_profile_not_found");
        var root = SaveRadar.SnapshotRoot(profileId);
        warning = null;
        Dictionary<string, SaveTimelineMeta.Entry>? entries = null;
        try { entries = SaveTimelineMeta.Read(root); }
        catch (IOException) { warning = "无法读取时间线备注和固定信息，已暂停自动清理和编辑。"; }
        var archives = new List<(DateTimeOffset Time, string Path, SaveBackupRecord? Backup)>();
        SaveRadar.EnsureLocalUnlinked(root);
        if (Directory.Exists(root))
        {
            foreach (var path in Directory.EnumerateFiles(root, "auto-*.zip").Take(201))
            {
                var name = Path.GetFileName(path);
                if (SaveRadar.IsOwnedSnapshot(name) && long.TryParse(name.AsSpan(5, 19), out var ticks) &&
                    ticks <= DateTime.MaxValue.Ticks)
                    archives.Add((new DateTimeOffset(ticks, TimeSpan.Zero), path, null));
            }
        }
        foreach (var record in new SaveBackupRepository(factory).ListByProfile(profileId))
            archives.Add((record.CreatedUtc, record.BackupPath, record));

        var points = new List<SavePoint>();
        Manifest? older = null;
        foreach (var item in archives.OrderBy(a => a.Time))
        {
            try
            {
                CheckOwnership(profile, item.Path, item.Backup);
                var current = Inspect(item.Path, item.Backup);
                var changes = older == null ? [] : Diff(older, current);
                var meta = entries?.GetValueOrDefault(Path.GetFileName(item.Path));
                points.Add(new(item.Time, item.Backup?.BackupType.ToString() ?? "Auto", current.Files.Count,
                    current.Bytes, current.Hash[..12], item.Path, changes, meta?.Note, meta?.Pinned ?? false));
                older = current;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or OverflowException)
            {
                // Never offer an unreadable or unowned archive as a restore target.
            }
        }
        points.Reverse();
        return points;
    }

    private static SaveChange[] Diff(Manifest before, Manifest after)
    {
        var changes = new List<SaveChange>();
        foreach (var name in before.Files.Keys.Union(after.Files.Keys, Paths).Order(Paths))
        {
            before.Files.TryGetValue(name, out var a);
            after.Files.TryGetValue(name, out var b);
            if (a != b) changes.Add(new(name, a == null ? "Added" : b == null ? "Deleted" : "Modified", a?.Size, b?.Size));
        }
        return changes.ToArray();
    }

    internal SaveBackupRecord? Resolve(SaveProfileRecord profile, string path)
    {
        var record = new SaveBackupRepository(factory).ListByProfile(profile.SaveProfileId)
            .SingleOrDefault(b => Paths.Equals(b.BackupPath, path));
        CheckOwnership(profile, path, record);
        return record;
    }

    private static void CheckOwnership(SaveProfileRecord profile, string path, SaveBackupRecord? record)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("save_archive_not_owned");
        var name = Path.GetFileName(path);
        var root = record == null ? SaveRadar.SnapshotRoot(profile.SaveProfileId) : profile.BackupRoot;
        var owned = record == null
            ? SaveRadar.IsOwnedSnapshot(name) && long.TryParse(name.AsSpan(5, 19), out var ticks) &&
                ticks <= DateTime.MaxValue.Ticks
            : record.GameId == profile.GameId && record.SaveProfileId == profile.SaveProfileId &&
                Paths.Equals(record.SourcePath, profile.ResolvedPath) &&
                name.EndsWith($"_{record.BackupId}.zip", StringComparison.Ordinal);
        if (!owned || !Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))))
            throw new IOException("save_archive_not_owned");
        SaveRadar.EnsureLocalUnlinked(path);
    }

    internal static Manifest Inspect(string path, SaveBackupRecord? record)
    {
        var name = Path.GetFileName(path);
        var result = Read(path);
        if (record == null ? result.Hash != name.Substring(25, 64) :
            result.Bytes != record.TotalBytes || result.Files.Count != record.FileCount ||
            record.Note?.StartsWith("sha256=", StringComparison.Ordinal) == true && record.Note != "sha256=" + result.Hash)
            throw new IOException("save_archive_mismatch");
        return result;
    }

    // Match SaveRadar.Snapshot's framing and Windows full-path ordering.
    internal static Manifest Read(string path)
    {
        const int limit = 256 * 1024 * 1024;
        using var input = File.OpenRead(path);
        if (input.Length > limit + 1024 * 1024) throw new IOException("save_zip_limit");
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        if (zip.Entries.Count is 0 or > 10000) throw new IOException("save_zip_count");
        var files = new Dictionary<string, Slot>(Paths);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long remaining = limit;
        foreach (var entry in zip.Entries.OrderBy(e => e.FullName.Replace('/', Path.DirectorySeparatorChar), Paths))
        {
            var relative = entry.FullName.Replace('\\', '/');
            if (entry.Length > remaining || relative.Length > 1024 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                relative.Split('/').Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                    p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDevice(p)) ||
                files.ContainsKey(relative))
                throw new IOException("save_zip_unsafe");
            remaining -= entry.Length;
            var name = Encoding.UTF8.GetBytes(relative);
            hash.AppendData(BitConverter.GetBytes(name.Length));
            hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes((int)entry.Length));
            using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var stream = entry.Open();
            uint crc = uint.MaxValue;
            for (long left = entry.Length; left > 0;)
            {
                var chunk = buffer.AsSpan(0, (int)Math.Min(left, buffer.Length));
                stream.ReadExactly(chunk);
                foreach (var value in chunk) crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
                hash.AppendData(chunk);
                content.AppendData(chunk);
                left -= chunk.Length;
            }
            if (stream.ReadByte() != -1 || ~crc != entry.Crc32) throw new IOException("save_zip_corrupt");
            files.Add(relative, new(entry.Length, Convert.ToHexString(content.GetHashAndReset())));
        }
        return new(Convert.ToHexString(hash.GetHashAndReset()), files);
    }

    private static bool IsDevice(string part)
    {
        var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "NUL" or "PRN" or "AUX" ||
            stem.Length == 4 && (stem[..3] is "COM" or "LPT") && char.IsDigit(stem[3]);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var crc = (uint)i;
        for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
        return crc;
    }).ToArray();
}
