using VniteGameCache.Caching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> SaveTimelineCliAsync(string[] args)
    {
        try
        {
            var restore = args[0] == "save-restore-snapshot";
            var scan = args[0] == "save-scan-existing";
            var id = RequireOption(args, scan ? "--game-id" : "--profile-id");
            if (restore && !args.Contains("--confirm"))
                throw new ArgumentException("恢复将先自动备份现有存档（缺失或空目录时跳过），再替换当前存档。确认后请加 --confirm");
            var database = ResolveDatabasePath(args);
            if (!File.Exists(database))
            {
                if (restore) throw new FileNotFoundException("database_missing");
                await WriteJsonAsync(Array.Empty<object>());
                return 0;
            }
            if (scan) await WriteJsonAsync(ReadLocal(database, f => SaveRadar.ScanExisting(f, id)));
            else if (!restore) await WriteJsonAsync(ReadLocal(database, f => new SaveTimeline(f).List(id)));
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
