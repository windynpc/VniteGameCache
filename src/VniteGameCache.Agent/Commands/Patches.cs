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
            {
                List<string>? files = null;
                for (int i = 1; i < args.Length; i++)
                {
                    var key = args[i];
                    if (key is not ("--file" or "--game-id" or "--db-path") ||
                        ++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException("请用 --file 指定一个相对路径，可重复传入。");
                    if (key == "--file") (files ??= []).Add(args[i]);
                }
                await WriteJsonAsync(ReadLocal(database, f => new LocalPatchVault(f).Backup(id, files)));
            }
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
