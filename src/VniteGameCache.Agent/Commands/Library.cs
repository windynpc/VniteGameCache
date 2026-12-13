using VniteGameCache.Contracts;
using VniteGameCache.Indexing;
using VniteGameCache.LibraryImport;
using VniteGameCache.Persistence;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static async Task<int> LibraryDryRunCliAsync(string[] args)
    {
        var config = ReadLibraryConfig(args);
        var databasePath = ResolveDatabasePath(args);
        GameRepository? games = File.Exists(databasePath) ? new GameRepository(OpenReadOnlyFactory(databasePath)) : null;
        var result = new LibraryDiscoveryService(games).Discover(config);
        await WriteJsonAsync(result);
        return 0;
    }

    private static async Task<int> LibraryImportCliAsync(string[] args)
    {
        var config = ReadLibraryConfig(args);
        var factory = OpenFactory(args);
        var games = new GameRepository(factory);
        var dryRun = new LibraryDiscoveryService(games).Discover(config);
        var importNeedsConfirmation = args.Any(arg => arg.Equals("--import-needs-confirmation", StringComparison.OrdinalIgnoreCase));
        var import = new LibraryImportService(games).Import(config, dryRun.Candidates, importNeedsConfirmation);
        await WriteJsonAsync(import);
        return import.ImportedGames.Count > 0 ? 0 : 20;
    }

    private static async Task<int> EngineFingerprintCliAsync(string[] args)
    {
        var gameId = ReadOption(args, "--game-id");
        var manifestPath = ReadOption(args, "--manifest-path");
        var archivePath = ReadOption(args, "--archive-path");
        if (new[] { gameId, manifestPath, archivePath }.Count(value => !string.IsNullOrWhiteSpace(value)) != 1)
            throw new ArgumentException("Specify one of --game-id, --manifest-path or --archive-path.");

        if (!string.IsNullOrWhiteSpace(archivePath))
        {
            var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
            var fingerprint = await ArchivePreview.FingerprintAsync(Path.GetFullPath(archivePath), sevenZip);
            if (fingerprint is null)
            {
                await WriteJsonAsync(new { error = "archive_listing_unavailable" });
                return 20;
            }
            await WriteJsonAsync(fingerprint);
        }
        else if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            await using var stream = File.OpenRead(manifestPath);
            await WriteJsonAsync(await EngineFingerprint.FromManifestAsync(stream));
        }
        else
        {
            var factory = OpenReadOnlyFactory(ReadOption(args, "--db-path") ?? VgcSettingsStore.ResolveDatabasePath());
            await WriteJsonAsync(EngineFingerprint.FromIndex(factory, gameId!));
        }
        return 0;
    }

    private static async Task<int> ArchivePreviewCliAsync(string[] args)
    {
        var archivePath = RequireOption(args, "--archive-path");
        var sevenZip = Environment.GetEnvironmentVariable("VGC_7ZIP_PATH") ?? @"C:\Program Files\7-Zip\7z.exe";
        var preview = await ArchivePreview.ReadAsync(archivePath, sevenZip);
        await WriteJsonAsync(preview);
        return preview.Supported ? 0 : 20;
    }
}
