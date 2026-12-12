using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using VniteGameCache.Persistence;

namespace VniteGameCache.Caching;

public enum ZScripterReturnStatus { MissingBaseline, VersionMismatch, Identical, PcAhead, MobileAhead, Conflict, RecoveryRequired, Imported, Undone }
public sealed record ZScripterReturnPreview(ZScripterReturnStatus Status, string? Confirmation, string? SaveDirectory,
    int PcFiles, int MobileFiles, int Added = 0, int Replaced = 0, int Removed = 0);
public sealed record ZScripterReturnResult(string Status, string? Path = null);

public sealed partial class ZScripterHandoff
{
    private const int MaxSaveFiles = 4096;
    private const long MaxSaveBytes = 1024L * 1024 * 1024;
    private sealed record SaveMember(string Path, long Size, string Hash);
    private sealed record ReturnInputs(ZScripterReturnPreview Preview, SaveMember[] Pc, SaveMember[] Mobile);
    private sealed record ImportJournal(string ExportId, string GameId, string Version, string SaveDirectory,
        string Before, string After, string PackageHash, string HandoffRoot);

    public ZScripterReturnPreview PreviewReturn(string gameId, string handoffRoot, string exportId)
    {
        using var gameLock = Acquire(gameId);
        var baseline = FindBaseline(gameId, exportId);
        if (baseline is null) return Paused(ZScripterReturnStatus.MissingBaseline);
        var game = GetGame(gameId);
        var save = LocalSave(game, baseline);
        if (!MatchesVersion(game, baseline)) return Paused(ZScripterReturnStatus.VersionMismatch);
        var journal = ReadJournal(exportId);
        if (journal is not null)
        {
            RequireJournal(journal, baseline, handoffRoot);
            var root = JournalFolder(exportId);
            if (Directory.Exists(SwapFolder(save, journal, undo: false)) ||
                Directory.Exists(SwapFolder(save, journal, undo: true)))
                return Paused(ZScripterReturnStatus.RecoveryRequired) with { Confirmation = "resume" };
            if (File.Exists(Child(root, "undone"))) return Paused(ZScripterReturnStatus.Undone);
            if (File.Exists(Child(root, "imported")))
                return Paused(ZScripterReturnStatus.Imported) with { Confirmation = "resume" };
        }
        using var package = OpenReturn(handoffRoot, exportId);
        var packageHash = Convert.ToHexString(SHA256.HashData(package));
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read);
        return Assess(game, baseline, save, zip, packageHash).Preview;
    }

    public ZScripterReturnResult ApplyReturn(string gameId, string handoffRoot, string exportId, string confirmation)
    {
        using var gameLock = Acquire(gameId);
        var baseline = FindBaseline(gameId, exportId) ?? throw new IOException("缺少匹配的导出基线。");
        var game = GetGame(gameId);
        var save = LocalSave(game, baseline);
        if (!MatchesVersion(game, baseline)) throw new IOException("当前游戏版本与导出基线不匹配。");
        var journal = ReadJournal(exportId);
        var journalRoot = JournalFolder(exportId);
        if (journal is not null)
        {
            RequireJournal(journal, baseline, handoffRoot);
            var interrupted = Directory.Exists(SwapFolder(save, journal, undo: false)) ||
                Directory.Exists(SwapFolder(save, journal, undo: true));
            if (interrupted && confirmation != "resume")
                throw new IOException("存在中断的存档切换，请重新预览并确认恢复。");
            if (interrupted)
            {
                RecoverSwap(save, journalRoot, journal, undo: false);
                RecoverSwap(save, journalRoot, journal, undo: true);
            }
            if (File.Exists(Child(journalRoot, "undone"))) return new("undone");
            if (File.Exists(Child(journalRoot, "imported")))
            {
                return FinishImport(handoffRoot, journal);
            }
            if (interrupted) return new("review_again");
        }
        var inboxPath = InboxFile(handoffRoot, exportId);
        using var package = OpenReturn(handoffRoot, exportId);
        var packageHash = Convert.ToHexString(SHA256.HashData(package));
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        var inputs = Assess(game, baseline, save, zip, packageHash);
        if (inputs.Preview.Confirmation != confirmation)
            throw new IOException("回传包或 PC 存档在预览后已变化，请重新预览。");

        if (inputs.Preview.Status == ZScripterReturnStatus.Conflict)
            return SaveConflict(handoffRoot, exportId, save, inputs, package, packageHash);
        if (inputs.Preview.Status != ZScripterReturnStatus.MobileAhead)
            return new(inputs.Preview.Status.ToString());

        var proposed = new ImportJournal(exportId, gameId, baseline.Version, baseline.SaveDirectory,
            Fingerprint(inputs.Pc), Fingerprint(inputs.Mobile), packageHash, Path.GetFullPath(handoffRoot));
        if (journal is not null && (journal.Before != proposed.Before || journal.After != proposed.After || journal.PackageHash != proposed.PackageHash))
            throw new IOException("已有未完成的导入记录，回传内容已变化，请保留原包并检查快照。");
        if (journal is null) PublishSnapshot(journalRoot, proposed, save, inputs.Pc);

        Swap(save, journalRoot, proposed, undo: false, stage => ReadMobile(zip, game, baseline, stage));
        zip.Dispose();
        package.Dispose();
        if (!File.Exists(inboxPath)) throw new IOException("PC 已导入，Inbox 中的原包路径已变化。");
        return FinishImport(handoffRoot, proposed);
    }

    public ZScripterReturnResult UndoReturn(string gameId, string handoffRoot, string exportId)
    {
        using var gameLock = Acquire(gameId);
        var baseline = FindBaseline(gameId, exportId) ?? throw new IOException("缺少导出基线。");
        var journal = ReadJournal(exportId) ?? throw new IOException("找不到可撤销的导入。");
        RequireJournal(journal, baseline, handoffRoot);
        var game = GetGame(gameId);
        var save = LocalSave(game, baseline);
        var root = JournalFolder(exportId);
        if (!MatchesVersion(game, baseline)) throw new IOException("游戏已换版，已保留原快照。");
        RecoverSwap(save, root, journal, undo: false);
        RecoverSwap(save, root, journal, undo: true);
        if (!File.Exists(Child(root, "imported"))) throw new IOException("找不到可撤销的导入。");
        if (File.Exists(Child(root, "undone"))) return new("undone", Child(root, "pc"));
        if (Fingerprint(ReadPc(save)) != journal.After)
            throw new IOException("导入后 PC 存档已有新改动，已保留当前存档和原快照。");
        var snapshot = Child(root, "pc");
        var files = ReadPc(snapshot);
        if (Fingerprint(files) != journal.Before) throw new IOException("撤销快照校验失败。");
        Swap(save, root, journal, undo: true, stage => CopyPc(snapshot, stage, files));
        return new("undone", snapshot);
    }

    private ZScripterBaseline? FindBaseline(string gameId, string exportId)
    {
        CheckOutsideGames(stateRoot);
        var path = Child(stateRoot, $"export-{ValidateId(exportId)}.json");
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        var baseline = JsonSerializer.Deserialize<ZScripterBaseline>(file, Json);
        return baseline?.GameId == gameId && baseline.ExportId == exportId ? baseline : null;
    }

    private string LocalSave(GameRecord game, ZScripterBaseline baseline)
    {
        TranslationAssets.EnsureOutside(game.CacheRoot, new GameRepository(factory).List()
            .Select(item => item.SourceRoot));
        if (new DriveInfo(Path.GetPathRoot(game.CacheRoot)!).DriveType != DriveType.Fixed)
            throw new IOException("存档接回仅写入固定磁盘上的本地游戏缓存。");
        return Child(game.CacheRoot, baseline.SaveDirectory);
    }

    private bool MatchesVersion(GameRecord game, ZScripterBaseline baseline)
    {
        var plan = Plan(game, new(true, baseline.SaveDirectory), allowMissingSave: true);
        return plan.Preview.Ready && plan.Version == baseline.Version;
    }

    private static ZScripterReturnPreview Paused(ZScripterReturnStatus status) => new(status, null, null, 0, 0);

    private ReturnInputs Assess(GameRecord game, ZScripterBaseline baseline,
        string save, ZipArchive zip, string packageHash)
    {
        var pc = ReadPc(save);
        if (pc.Any(file => !IsSupportedSave(baseline.SaveDirectory, file.Path)))
            throw new IOException("当前 PC 存档目录包含其他类型文件，已暂停整目录接回。");
        var mobile = ReadMobile(zip, game, baseline);
        var pcHash = Fingerprint(pc);
        var mobileHash = Fingerprint(mobile);
        var status = pcHash == mobileHash ? ZScripterReturnStatus.Identical :
            mobileHash == baseline.SaveFingerprint ? ZScripterReturnStatus.PcAhead :
            pcHash == baseline.SaveFingerprint ? ZScripterReturnStatus.MobileAhead : ZScripterReturnStatus.Conflict;
        var oldFiles = pc.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var incoming = mobile.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        return new(new(status, Digest(new { baseline.ExportId, baseline.Version, pcHash, mobileHash, packageHash }),
            baseline.SaveDirectory, pc.Length, mobile.Length,
            mobile.Count(file => !oldFiles.ContainsKey(file.Path)),
            mobile.Count(file => oldFiles.TryGetValue(file.Path, out var old) && old.Hash != file.Hash),
            pc.Count(file => !incoming.ContainsKey(file.Path))), pc, mobile);
    }

    private static SaveMember[] ReadPc(string save)
    {
        if (!Directory.Exists(save)) return [];
        var files = Enumerate(save, skipExcluded: false).Take(MaxSaveFiles + 1).ToArray();
        CheckSize(files.Length, files.Sum(file => file.Size));
        return files.Select(file => new SaveMember(file.Path, file.Size, TranslationAssets.Hash(Child(save, file.Path)))).ToArray();
    }

    private static SaveMember[] ReadMobile(ZipArchive zip, GameRecord game,
        ZScripterBaseline baseline, string? destination = null)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<SaveMember>();
        long total = 0;
        if (zip.Entries.Count > MaxSaveFiles) throw new IOException("回传 ZIP 成员数量超出限制。");
        foreach (var entry in zip.Entries)
        {
            var relative = entry.FullName.Replace((char)92, '/');
            var attr = entry.ExternalAttributes;
            if ((attr & (int)FileAttributes.ReparsePoint) != 0 ||
                ((attr >> 16) & 0xf000) is not (0 or 0x8000))
                throw new IOException("回传 ZIP 含有链接、目录或特殊文件。");
            if (!IsSupportedSave(baseline.SaveDirectory, relative) || !paths.Add(relative) || entry.Length > MaxSaveBytes - total)
                throw new IOException($"回传 ZIP 须在根目录包含完整游戏存档，遇到不支持或重复的成员：{relative}");
            _ = Child(game.CacheRoot, baseline.SaveDirectory + "/" + relative);
            total += entry.Length;
            CheckSize(files.Count + 1, total);
            using var input = entry.Open();
            using var output = destination is null ? null : new FileStream(Child(destination, relative), FileMode.CreateNew);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long copied = 0;
            var crc = uint.MaxValue;
            for (int read; (read = input.Read(buffer)) > 0;)
            {
                copied += read;
                if (copied > entry.Length) throw new IOException("ZIP 成员超出声明大小。");
                hash.AppendData(buffer.AsSpan(0, read));
                foreach (var value in buffer.AsSpan(0, read)) crc = (crc >> 8) ^ CrcTable[(crc ^ value) & 255];
                output?.Write(buffer, 0, read);
            }
            if (copied != entry.Length || ~crc != entry.Crc32) throw new IOException("ZIP 存档成员大小或 CRC 校验失败。");
            output?.Flush(flushToDisk: true);
            files.Add(new(relative, copied, Convert.ToHexString(hash.GetHashAndReset())));
        }

        if (files.Count == 0) throw new IOException("回传 ZIP 无存档。");
        return [.. files];
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        var crc = (uint)index;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0u);
        return crc;
    }).ToArray();

    private static bool IsSupportedSave(string directory, string path)
    {
        if (path.Contains('/') || path.Contains((char)92) || path.Any(char.IsControl)) return false;
        var basename = path.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (basename is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            basename.Length == 4 && (basename.StartsWith("COM", StringComparison.Ordinal) ||
                basename.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(basename[3]))
            return false;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return directory.Equals("game/saves", StringComparison.OrdinalIgnoreCase)
            ? extension == ".save" || path.Equals("persistent", StringComparison.OrdinalIgnoreCase)
            : extension is ".rpgsave" or ".rmmzsave";
    }

    private static void CheckSize(int count, long bytes)
    {
        if (count > MaxSaveFiles || bytes > MaxSaveBytes) throw new IOException("存档快照超出 4096 个文件或 1 GiB。");
    }

    private static string Fingerprint(IEnumerable<SaveMember> files) => SaveFingerprint(files.Select(file => (file.Path, file.Size, file.Hash)));
    private static string ValidateId(string id) => Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id
        ? id : throw new IOException("无效的存档导出编号。");

    public static string ReturnFileName(string id) => $"vgc-{ValidateId(id)}-return.zip";

    private string InboxFile(string handoffRoot, string id)
    {
        CheckOutsideGames(handoffRoot);
        return Child(Child(handoffRoot, "Inbox"), ReturnFileName(id));
    }

    private FileStream OpenReturn(string handoffRoot, string id)
    {
        var path = InboxFile(handoffRoot, id);
        if (new FileInfo(path).Length > MaxSaveBytes + 16 * 1024 * 1024)
            throw new IOException("回传 ZIP 超出存档大小限制。");
        return new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private string JournalFolder(string id) => Child(stateRoot, $"import-{ValidateId(id)}");

    private ImportJournal? ReadJournal(string id)
    {
        var file = Child(JournalFolder(id), "journal.json");
        if (!File.Exists(file)) return null;
        using var input = File.OpenRead(file);
        return JsonSerializer.Deserialize<ImportJournal>(input, Json) ?? throw new IOException("存档导入记录无效。");
    }

    private static void RequireJournal(ImportJournal journal, ZScripterBaseline baseline, string handoffRoot)
    {
        if (journal.ExportId != baseline.ExportId || journal.GameId != baseline.GameId || journal.Version != baseline.Version ||
            journal.SaveDirectory != baseline.SaveDirectory ||
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(handoffRoot))
                .Equals(Path.TrimEndingDirectorySeparator(journal.HandoffRoot), StringComparison.OrdinalIgnoreCase))
            throw new IOException("交接目录、游戏身份或基线与导入记录不匹配。");
    }

    private static void PublishSnapshot(string root, ImportJournal journal, string save, SaveMember[] files)
    {
        var stage = root + ".stage-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(stage);
        try
        {
            CopyPc(save, Child(stage, "pc"), files);
            if (Fingerprint(ReadPc(Child(stage, "pc"))) != journal.Before)
                throw new IOException("导入前 PC 存档快照校验失败。");
            WriteNewJson(Child(stage, "journal.json"), journal);
            Directory.Move(stage, root);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    private static void CopyPc(string from, string to, SaveMember[] files)
    {
        Directory.CreateDirectory(to);
        foreach (var file in files)
        {
            var target = Child(to, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = File.OpenRead(Child(from, file.Path));
            using var output = new FileStream(target, FileMode.CreateNew);
            input.CopyTo(output);
            output.Flush(flushToDisk: true);
        }
    }

    private static string SwapFolder(string save, ImportJournal journal, bool undo) =>
        Child(Path.GetDirectoryName(save)!, $".vgc-zs-{journal.ExportId}-{(undo ? "undo" : "apply")}");

    private static void Swap(string save, string root, ImportJournal journal, bool undo, Action<string> write)
    {
        var operation = SwapFolder(save, journal, undo);
        Directory.CreateDirectory(operation);
        var stage = Child(operation, "new");
        var retired = Child(operation, "previous");
        var before = undo ? journal.After : journal.Before;
        var after = undo ? journal.Before : journal.After;

        Directory.CreateDirectory(stage);
        write(stage);
        if (Fingerprint(ReadPc(stage)) != after || Fingerprint(ReadPc(save)) != before || !Directory.Exists(save))
            throw new IOException("切换前存档已变化，请重新预览。");
        Directory.Move(save, retired);
        try
        {
            if (Fingerprint(ReadPc(retired)) != before)
                throw new IOException("已隔离的 PC 存档发生变化，已停止切换。");
            Directory.Move(stage, save);
        }
        catch
        {
            if (!Directory.Exists(save))
            {
                if (Fingerprint(ReadPc(retired)) != (undo ? journal.After : journal.Before))
                    throw new IOException("旧存档与切换记录不一致，已保留隔离目录与快照。");
                Directory.Move(retired, save);
            }
            throw;
        }
        CommitSwap(root, operation, undo);
    }

    private static void RecoverSwap(string save, string root, ImportJournal journal, bool undo)
    {
        var operation = SwapFolder(save, journal, undo);
        if (!Directory.Exists(operation)) return;
        var retired = Child(operation, "previous");
        var stage = Child(operation, "new");
        var marker = Child(root, undo ? "undone" : "imported");
        if (File.Exists(marker)) { Directory.Delete(operation, recursive: true); return; }
        if (Directory.Exists(retired))
        {
            if (!Directory.Exists(save)) Directory.Move(retired, save);
            else
            {
                var expected = undo ? journal.Before : journal.After;
                if (Directory.Exists(stage) || Fingerprint(ReadPc(save)) != expected)
                    throw new IOException("存档切换因中断停留在待复核状态，原快照已保留。");
                CommitSwap(root, operation, undo);
                return;
            }
        }
        Directory.Delete(operation, recursive: true);
    }

    private static void CommitSwap(string root, string operation, bool undo)
    {
        using (var marker = new FileStream(Child(root, undo ? "undone" : "imported"), FileMode.CreateNew))
            marker.Flush(flushToDisk: true);
        Directory.Delete(operation, recursive: true);
    }

    private ZScripterReturnResult FinishImport(string handoffRoot, ImportJournal journal)
    {
        var inbox = InboxFile(handoffRoot, journal.ExportId);
        var imported = Child(handoffRoot, "Imported");
        var target = Child(imported, ReturnFileName(journal.ExportId));
        Directory.CreateDirectory(imported);
        if (File.Exists(target))
        {
            if (TranslationAssets.Hash(target) != journal.PackageHash)
                throw new IOException("PC 已导入，Imported/ 中同名 ZIP 不匹配。");
            return new("imported", target);
        }
        if (!File.Exists(inbox) || TranslationAssets.Hash(inbox) != journal.PackageHash)
            throw new IOException("PC 已导入，原回传 ZIP 缺失或已变化，未移动该文件。");
        File.Move(inbox, target);
        return new("imported", target);
    }

    private static ZScripterReturnResult SaveConflict(string handoffRoot, string id, string save,
        ReturnInputs inputs, Stream package, string packageHash)
    {
        var conflicts = Child(handoffRoot, "Conflicts");
        Directory.CreateDirectory(conflicts);
        var token = Guid.NewGuid().ToString("N");
        var stage = Child(conflicts, ".vgc-" + token);
        var final = Child(conflicts, id + "-" + inputs.Preview.Confirmation);
        if (Directory.Exists(final))
        {
            if (Fingerprint(ReadPc(Child(final, "PC"))) != Fingerprint(inputs.Pc) ||
                TranslationAssets.Hash(Child(final, "Mobile.zip")) != packageHash)
                throw new IOException("既有冲突副本校验失败，当前存档与 Inbox 原包已保留。");
            return new("conflict_saved", final);
        }
        Directory.CreateDirectory(stage);
        try
        {
            CopyPc(save, Child(stage, "PC"), inputs.Pc);
            var mobile = Child(stage, "Mobile.zip");
            package.Position = 0;
            using (var output = new FileStream(mobile, FileMode.CreateNew))
            {
                package.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (Fingerprint(ReadPc(Child(stage, "PC"))) != Fingerprint(inputs.Pc) || TranslationAssets.Hash(mobile) != packageHash)
                throw new IOException("冲突副本校验失败。");
            Directory.Move(stage, final);
            return new("conflict_saved", final);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }
}
