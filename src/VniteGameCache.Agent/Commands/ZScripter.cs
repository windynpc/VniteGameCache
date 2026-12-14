using VniteGameCache.Caching;
using VniteGameCache.Contracts;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> ZScripterExportCliAsync(string[] args)
    {
        try
        {
            var gameId = RequireOption(args, "--game-id");
            var database = ResolveDatabasePath(args);
            LocalCacheDiff.EnsureLocalDatabase(database);
            var factory = OpenReadOnlyFactory(database);
            var service = new ZScripterHandoff(factory, ZScripterHandoff.DefaultRoot);
            var options = new ZScripterExportOptions(!args.Contains("--saves-only"), ReadOption(args, "--confirmed-save-directory"),
                args.Contains("--confirmed-translation"), args.Contains("--deflate"),
                args.Contains("--bake-mtool", StringComparer.OrdinalIgnoreCase) ? RequireOption(args, "--bake-mtool") : null);
            if (args[0] is "zscripter-preview" or "zscripter-export-preview")
            {
                var preview = ReadLocal(database, f => new ZScripterHandoff(f, ZScripterHandoff.DefaultRoot).PreviewExport(gameId, options));
                await WriteJsonAsync(preview);
                return preview.Ready ? 0 : 20;
            }
            var outbox = ReadOption(args, "--handoff-root");
            var local = ReadOption(args, "--output-directory");
            if ((outbox is null) == (local is null))
                throw new ArgumentException("请指定 --handoff-root 或 --output-directory。");
            await WriteJsonAsync(service.Export(gameId, options, outbox ?? local!, outbox is not null));
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            await WriteJsonAsync(new { success = false, error = error.Message });
            return 20;
        }
    }
    private static async Task<int> ZScripterReturnCliAsync(string[] args)
    {
        try
        {
            var gameId = RequireOption(args, "--game-id");
            var root = RequireOption(args, "--handoff-root");
            var exportId = RequireOption(args, "--export-id");
            var factory = OpenReadOnlyFactory(ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath());
            var service = new ZScripterHandoff(factory, ZScripterHandoff.DefaultRoot);
            switch (args[0])
            {
                case "zscripter-return-preview":
                    var preview = service.PreviewReturn(gameId, root, exportId);
                    await WriteJsonAsync(preview);
                    return preview.Status is ZScripterReturnStatus.MissingBaseline or ZScripterReturnStatus.VersionMismatch ? 20 : 0;
                case "zscripter-return-apply":
                    await WriteJsonAsync(service.ApplyReturn(gameId, root, exportId, RequireOption(args, "--confirmation")));
                    return 0;
                default:
                    await WriteJsonAsync(service.UndoReturn(gameId, root, exportId));
                    return 0;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or System.Text.Json.JsonException)
        {
            await WriteJsonAsync(new { success = false, error = error.Message });
            return 20;
        }
    }

}
