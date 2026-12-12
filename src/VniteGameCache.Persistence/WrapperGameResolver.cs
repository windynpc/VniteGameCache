namespace VniteGameCache.Persistence;

public sealed class WrapperGameResolutionException(string code, string message) : ArgumentException(message)
{
    public string Code { get; } = code;
}

public sealed record WrapperGameResolutionHints(string? VniteId = null, string? SourceRoot = null,
    string? Frontend = null, string Instance = "default");

public sealed record FrontendBinding(string Frontend, string Instance, string ExternalId, string State)
{
    public bool IsDefaultVnite => Frontend.Equals("vnite", StringComparison.OrdinalIgnoreCase) && Instance == "default";
}

public static class WrapperGameResolver
{
    public static GameRecord Resolve(GameRepository repository, string gameId, WrapperGameResolutionHints? hints = null)
    {
        // Explicit external IDs live in their own namespace. Legacy launches prefer internal IDs.
        if (!string.IsNullOrWhiteSpace(hints?.Frontend))
        {
            var bound = hints.Frontend == "standalone" ? repository.GetById(gameId)
                : repository.FindBinding(hints.Frontend, hints.Instance, gameId);
            return bound ?? throw new WrapperGameResolutionException("GameRecordNotFound", "Unknown frontend binding");
        }
        var direct = repository.GetById(gameId) ?? repository.GetByVniteGameId(gameId);
        if (direct is not null) return direct;

        var candidates = new Dictionary<string, GameRecord>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(hints?.VniteId))
        {
            AddCandidate(repository.GetByVniteGameId(hints.VniteId), candidates);
        }

        if (!string.IsNullOrWhiteSpace(hints?.SourceRoot))
        {
            foreach (var candidate in repository.List().Where(game => SamePath(game.SourceRoot, hints.SourceRoot)))
            {
                AddCandidate(candidate, candidates);
            }
        }

        if (candidates.Count == 1)
        {
            return candidates.Values.Single();
        }

        if (candidates.Count > 1)
        {
            throw new WrapperGameResolutionException("AmbiguousGameRecord", $"Multiple GameRecords match launch ID {gameId}; manual confirmation is required.");
        }

        throw new WrapperGameResolutionException("GameRecordNotFound", $"Game not found: {gameId}");
    }

    private static void AddCandidate(GameRecord? game, IDictionary<string, GameRecord> candidates)
    {
        if (game is null) return;
        candidates[game.GameId] = game;
    }

    private static bool SamePath(string left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.TrimEnd('\\', '/'), right.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
    }
}
