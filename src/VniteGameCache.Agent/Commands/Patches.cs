using VniteGameCache.Caching;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> PatchCliAsync(string[] args)
    {
        try
        {
            var id = RequireOption(args, "--game-id");
            var database = ResolveDatabasePath(args);
            LocalCacheDiff.EnsureLocalDatabase(database);
            if (!File.Exists(database)) throw new FileNotFoundException("database_missing");
            if (args[0] == "cache-diff")
                await WriteJsonAsync(ReadLocal(database, f => new LocalCacheDiff(f).Scan(id)));
            else if (args[0] == "patch-backup")
                await WriteJsonAsync(ReadLocal(database, f => new LocalPatchVault(f).Backup(id)));
            else
            {
                if (!args.Contains("--confirm")) throw new ArgumentException("先备份当前目标，再还原补丁。确认后请加 --confirm");
                await WriteJsonAsync(ReadLocal(database, f => new LocalPatchVault(f).Restore(id, ReadOption(args, "--bundle"))));
            }
            return 0;
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(error.Message);
            return 10;
        }
    }
}
