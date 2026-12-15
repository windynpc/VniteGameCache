using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> SaveTimelineCliAsync(string[] args)
    {
        try
        {
            var edit = args[0] == "save-timeline-meta";
            var restore = args[0] == "save-restore-snapshot";
            var scan = args[0] == "save-scan-existing";
            var id = RequireOption(args, scan ? "--game-id" : "--profile-id");
            if (restore && !args.Contains("--confirm"))
                throw new ArgumentException("恢复将先自动备份现有存档（缺失或空目录时跳过），再替换当前存档。确认后请加 --confirm");
            var database = ResolveDatabasePath(args);
            if (!File.Exists(database))
            {
                if (restore || edit) throw new FileNotFoundException("database_missing");
                await WriteJsonAsync(Array.Empty<object>());
                return 0;
            }
            if (scan) await WriteJsonAsync(ReadLocal(database, f => SaveRadar.ScanExisting(f, id)));
            else if (edit)
            {
                var seen = new HashSet<string>();
                string? note = null;
                bool? pinned = null;
                for (int i = 1; i < args.Length; i++)
                {
                    var key = args[i];
                    if (!seen.Add(key)) throw new ArgumentException("重复参数 " + key);
                    if (key is "--pin" or "--unpin")
                    {
                        if (pinned != null) throw new ArgumentException("--pin 与 --unpin 互斥");
                        pinned = key == "--pin";
                    }
                    else if (key == "--clear-note") note = "";
                    else if (key is "--profile-id" or "--snapshot" or "--db-path" or "--note")
                    {
                        if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                            throw new ArgumentException("缺少参数值 " + key);
                        if (key == "--note") note = args[i];
                    }
                    else throw new ArgumentException("未知参数 " + key);
                }
                if (seen.Contains("--note") && seen.Contains("--clear-note"))
                    throw new ArgumentException("--note 与 --clear-note 互斥");
                var path = RequireOption(args, "--snapshot");
                await WriteJsonAsync(ReadLocal(database, f =>
                {
                    new SaveTimeline(f).Update(id, path, note, pinned);
                    return new { Updated = true };
                }));
            }
            else if (!restore)
            {
                string? warning = null;
                var points = ReadLocal(database, f => new SaveTimeline(f).List(id, out warning));
                if (warning != null) await Console.Error.WriteLineAsync(warning);
                await WriteJsonAsync(points);
            }
            else
            {
                var service = new SaveProfileService(new SqliteConnectionFactory(new DatabaseOptions(database)));
                await WriteJsonAsync(service.RestoreFromManagedArchive(id, RequireOption(args, "--snapshot")));
            }
            return 0;
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(error.Message);
            return 10;
        }
    }

    private static async Task<int> SaveProfileAddCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var displayName = RequireOption(args, "--display-name");
        var sourceTypeText = RequireOption(args, "--source-type");
        var pathTemplate = RequireOption(args, "--path-template");
        if (!Enum.TryParse<SaveProfileSourceType>(sourceTypeText, ignoreCase: false, out var sourceType))
        {
            await Console.Error.WriteLineAsync($"Invalid --source-type: {sourceTypeText}");
            return 10;
        }

        var factory = OpenFactory(args);
        var result = new SaveProfileService(factory).AddOrUpdate(new SaveProfileCreateRequest(
            gameId,
            displayName,
            sourceType,
            pathTemplate,
            ReadOption(args, "--backup-root"),
            args.Any(arg => arg.Equals("--primary", StringComparison.OrdinalIgnoreCase))));
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> SaveProfileListCliAsync(string[] args)
    {
        var gameId = RequireOption(args, "--game-id");
        var databasePath = ResolveDatabasePath(args);
        if (!File.Exists(databasePath))
        {
            await WriteJsonAsync(Array.Empty<SaveProfileRecord>());
            return 0;
        }
        var factory = OpenReadOnlyFactory(databasePath);
        await WriteJsonAsync(new SaveProfileService(factory).List(gameId));
        return 0;
    }

    private static async Task<int> SaveProfileValidateCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var factory = OpenReadOnlyFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Validate(saveProfileId));
        return 0;
    }

    private static async Task<int> SaveBackupCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Backup(saveProfileId));
        return 0;
    }

    private static async Task<int> SaveExportCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var outputPath = RequireOption(args, "--output");
        var factory = OpenReadOnlyFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Export(saveProfileId, outputPath));
        return 0;
    }

    private static async Task<int> SaveImportCliAsync(string[] args)
    {
        var saveProfileId = RequireOption(args, "--profile-id");
        var inputPath = RequireOption(args, "--input");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Import(saveProfileId, inputPath));
        return 0;
    }

    private static async Task<int> SaveRestoreCliAsync(string[] args)
    {
        var backupId = RequireOption(args, "--backup-id");
        var factory = OpenFactory(args);
        await WriteJsonAsync(new SaveProfileService(factory).Restore(backupId));
        return 0;
    }
}
