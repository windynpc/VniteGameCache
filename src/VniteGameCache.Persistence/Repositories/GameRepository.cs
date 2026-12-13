using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class GameRepository(SqliteConnectionFactory factory) : IGameRepository
{
    public IReadOnlyList<FrontendBinding> Bindings(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT frontend,frontend_instance,external_game_id,binding_state FROM game_frontend_bindings
            WHERE game_id=$id ORDER BY frontend,frontend_instance,external_game_id
            """;
        command.Parameters.AddWithValue("$id", gameId);
        using var reader = command.ExecuteReader();
        var result = new List<FrontendBinding>();
        while (reader.Read()) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return result;
    }

    public GameRecord? FindBinding(string frontend, string instance, string externalId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT game_id FROM game_frontend_bindings WHERE frontend=$frontend AND frontend_instance=$instance
              AND external_game_id=$external AND binding_state='Managed'
            """;
        command.Parameters.AddWithValue("$frontend", frontend);
        command.Parameters.AddWithValue("$instance", instance);
        command.Parameters.AddWithValue("$external", externalId);
        return command.ExecuteScalar() is string id ? GetById(id) : null;
    }

    public void Create(GameRecord game)
    {
        using var connection = factory.OpenConnection();
        ExecuteUpsert(connection, game, insertOnly: true);
    }

    public GameRecord? GetById(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM games WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadGame(reader) : null;
    }

    public GameRecord? GetByVniteGameId(string vniteGameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM games WHERE vnite_game_id = $vnite_game_id;";
        command.Parameters.AddWithValue("$vnite_game_id", vniteGameId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadGame(reader) : null;
    }

    public IReadOnlyList<GameRecord> List()
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM games ORDER BY display_name;";
        using var reader = command.ExecuteReader();
        var games = new List<GameRecord>();
        while (reader.Read()) games.Add(ReadGame(reader));
        return games;
    }

    public void Update(GameRecord game)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        AddGameParameters(command, game with { UpdatedUtc = DateTimeOffset.UtcNow });
        command.CommandText = GameUpdateSql + " WHERE game_id = $game_id;";
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {game.GameId}");
    }

    public void UpdateCacheStatus(string gameId, CacheStatus status, DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE games SET cache_status = $cache_status, updated_utc = $updated_utc WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$cache_status", DbConvert.Enum(status));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdateRuntimeState(string gameId, CacheStatus status, DateTimeOffset? lastPlayedUtc, DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = lastPlayedUtc.HasValue
            ? "UPDATE games SET cache_status = $cache_status, last_played_utc = $last_played_utc, updated_utc = $updated_utc WHERE game_id = $game_id;"
            : "UPDATE games SET cache_status = $cache_status, updated_utc = $updated_utc WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$cache_status", DbConvert.Enum(status));
        if (lastPlayedUtc.HasValue)
        {
            command.Parameters.AddWithValue("$last_played_utc", DbConvert.Utc(lastPlayedUtc.Value));
        }
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdateCacheState(
        string gameId,
        CacheStatus cacheStatus,
        long? cacheRevision,
        long? cacheSizeBytes,
        DateTimeOffset? lastCacheRefreshUtc,
        DateTimeOffset? lastPlayedUtc,
        bool? containsPossibleSaveData,
        bool? pendingManualSaveBackup,
        DateTimeOffset updatedUtc, long? expectedRevision = null)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        var sets = new List<string> { "cache_status = $cache_status", "updated_utc = $updated_utc" };
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$cache_status", DbConvert.Enum(cacheStatus));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (cacheRevision.HasValue)
        {
            sets.Add("cache_revision = $cache_revision");
            command.Parameters.AddWithValue("$cache_revision", cacheRevision.Value);
        }
        if (cacheSizeBytes.HasValue)
        {
            sets.Add("cache_size_bytes = $cache_size_bytes");
            command.Parameters.AddWithValue("$cache_size_bytes", cacheSizeBytes.Value);
        }
        if (lastCacheRefreshUtc.HasValue)
        {
            sets.Add("last_cache_refresh_utc = $last_cache_refresh_utc");
            command.Parameters.AddWithValue("$last_cache_refresh_utc", DbConvert.Utc(lastCacheRefreshUtc.Value));
        }
        if (lastPlayedUtc.HasValue)
        {
            sets.Add("last_played_utc = $last_played_utc");
            command.Parameters.AddWithValue("$last_played_utc", DbConvert.Utc(lastPlayedUtc.Value));
        }
        if (containsPossibleSaveData.HasValue)
        {
            sets.Add("contains_possible_save_data = $contains_possible_save_data");
            command.Parameters.AddWithValue("$contains_possible_save_data", containsPossibleSaveData.Value ? 1 : 0);
        }
        if (pendingManualSaveBackup.HasValue)
        {
            sets.Add("pending_manual_save_backup = $pending_manual_save_backup");
            command.Parameters.AddWithValue("$pending_manual_save_backup", pendingManualSaveBackup.Value ? 1 : 0);
        }
        command.Parameters.AddWithValue("$expected", (object?)expectedRevision ?? DBNull.Value);
        command.CommandText = $"UPDATE games SET {string.Join(", ", sets)} WHERE game_id = $game_id " +
            "AND (cache_status <> 'Running' OR $cache_status = 'Running') AND ($expected IS NULL OR source_revision = $expected);";
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdateManagementIntent(string gameId, ManagementIntent intent, DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE games SET management_intent = $management_intent, updated_utc = $updated_utc WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$management_intent", DbConvert.Enum(intent));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdateLaunchModeOverride(string gameId, GameLaunchModeOverride mode, DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE games SET launch_mode_override = $launch_mode_override, updated_utc = $updated_utc WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$launch_mode_override", DbConvert.Enum(mode));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdateLaunchPolicy(string gameId, LaunchPolicy policy, DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE games SET launch_policy = $launch_policy, updated_utc = $updated_utc WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$launch_policy", DbConvert.Enum(policy));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdatePinned(string gameId, bool isPinned, DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE games SET is_pinned = $is_pinned, updated_utc = $updated_utc WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$is_pinned", isPinned ? 1 : 0);
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void UpdateLaunchTarget(
        string gameId,
        string sourceRoot,
        string workingDirectory,
        string executablePath,
        string executableRelativePath,
        string workingDirectoryRelativePath,
        CacheStatus cacheStatus,
        DateTimeOffset updatedUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE games SET
            source_root = $source_root,
            working_directory = $working_directory,
            executable_path = $executable_path,
            executable_relative_path = $executable_relative_path,
            working_directory_relative_path = $working_directory_relative_path,
            cache_status = $cache_status,
            updated_utc = $updated_utc
            WHERE game_id = $game_id;
            """;
        command.Parameters.AddWithValue("$game_id", gameId);
        command.Parameters.AddWithValue("$source_root", sourceRoot);
        command.Parameters.AddWithValue("$working_directory", workingDirectory);
        command.Parameters.AddWithValue("$executable_path", executablePath);
        command.Parameters.AddWithValue("$executable_relative_path", executableRelativePath);
        command.Parameters.AddWithValue("$working_directory_relative_path", workingDirectoryRelativePath);
        command.Parameters.AddWithValue("$cache_status", DbConvert.Enum(cacheStatus));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(updatedUtc));
        if (command.ExecuteNonQuery() == 0) throw new PersistenceException("not_found", $"Game not found: {gameId}");
    }

    public void Upsert(GameRecord game)
    {
        using var connection = factory.OpenConnection();
        ExecuteUpsert(connection, game, insertOnly: false);
    }

    public void Delete(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM games WHERE game_id = $game_id;";
        command.Parameters.AddWithValue("$game_id", gameId);
        command.ExecuteNonQuery();
    }

    private static void ExecuteUpsert(SqliteConnection connection, GameRecord game, bool insertOnly)
    {
        using var command = connection.CreateCommand();
        AddGameParameters(command, game);
        command.CommandText = insertOnly
            ? GameInsertSql
            : GameInsertSql + " ON CONFLICT(game_id) DO UPDATE SET " + GameSetSql + ";";
        command.ExecuteNonQuery();
    }

    private const string GameInsertSql = """
        INSERT INTO games(game_id, vnite_game_id, display_name, source_root, cache_root, executable_path, arguments_json,
        working_directory, launch_policy, cache_policy, verification_policy, source_revision, cache_revision,
        last_full_scan_utc, last_incremental_scan_utc, last_played_utc, cache_size_bytes, is_pinned, cache_status,
        contains_possible_save_data, pending_manual_save_backup, last_cache_refresh_utc,
        management_intent, launch_mode_override, executable_relative_path, working_directory_relative_path,
        created_utc, updated_utc)
        VALUES($game_id, $vnite_game_id, $display_name, $source_root, $cache_root, $executable_path, $arguments_json,
        $working_directory, $launch_policy, $cache_policy, $verification_policy, $source_revision, $cache_revision,
        $last_full_scan_utc, $last_incremental_scan_utc, $last_played_utc, $cache_size_bytes, $is_pinned, $cache_status,
        $contains_possible_save_data, $pending_manual_save_backup, $last_cache_refresh_utc,
        $management_intent, $launch_mode_override, $executable_relative_path, $working_directory_relative_path,
        $created_utc, $updated_utc)
        """;

    private const string GameSetSql = """
        vnite_game_id=excluded.vnite_game_id, display_name=excluded.display_name, source_root=excluded.source_root,
        cache_root=excluded.cache_root, executable_path=excluded.executable_path, arguments_json=excluded.arguments_json,
        working_directory=excluded.working_directory, launch_policy=excluded.launch_policy, cache_policy=excluded.cache_policy,
        verification_policy=excluded.verification_policy, source_revision=excluded.source_revision, cache_revision=excluded.cache_revision,
        last_full_scan_utc=excluded.last_full_scan_utc, last_incremental_scan_utc=excluded.last_incremental_scan_utc,
        last_played_utc=excluded.last_played_utc, cache_size_bytes=excluded.cache_size_bytes, is_pinned=excluded.is_pinned,
        cache_status=excluded.cache_status, contains_possible_save_data=excluded.contains_possible_save_data,
        pending_manual_save_backup=excluded.pending_manual_save_backup, last_cache_refresh_utc=excluded.last_cache_refresh_utc,
        management_intent=excluded.management_intent, launch_mode_override=excluded.launch_mode_override,
        executable_relative_path=excluded.executable_relative_path,
        working_directory_relative_path=excluded.working_directory_relative_path,
        updated_utc=excluded.updated_utc
        """;

    private const string GameUpdateSql = """
        UPDATE games SET
        vnite_game_id=$vnite_game_id, display_name=$display_name, source_root=$source_root,
        cache_root=$cache_root, executable_path=$executable_path, arguments_json=$arguments_json,
        working_directory=$working_directory, launch_policy=$launch_policy, cache_policy=$cache_policy,
        verification_policy=$verification_policy, source_revision=$source_revision, cache_revision=$cache_revision,
        last_full_scan_utc=$last_full_scan_utc, last_incremental_scan_utc=$last_incremental_scan_utc,
        last_played_utc=$last_played_utc, cache_size_bytes=$cache_size_bytes, is_pinned=$is_pinned,
        cache_status=$cache_status, contains_possible_save_data=$contains_possible_save_data,
        pending_manual_save_backup=$pending_manual_save_backup, last_cache_refresh_utc=$last_cache_refresh_utc,
        management_intent=$management_intent, launch_mode_override=$launch_mode_override,
        executable_relative_path=$executable_relative_path,
        working_directory_relative_path=$working_directory_relative_path,
        updated_utc=$updated_utc
        """;

    private static void AddGameParameters(SqliteCommand command, GameRecord game)
    {
        command.Parameters.AddWithValue("$game_id", game.GameId);
        command.Parameters.AddWithValue("$vnite_game_id", (object?)game.VniteGameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$display_name", game.DisplayName);
        command.Parameters.AddWithValue("$source_root", game.SourceRoot);
        command.Parameters.AddWithValue("$cache_root", game.CacheRoot);
        command.Parameters.AddWithValue("$executable_path", game.ExecutablePath);
        command.Parameters.AddWithValue("$arguments_json", game.ArgumentsJson);
        command.Parameters.AddWithValue("$working_directory", game.WorkingDirectory);
        command.Parameters.AddWithValue("$launch_policy", DbConvert.Enum(game.LaunchPolicy));
        command.Parameters.AddWithValue("$cache_policy", DbConvert.Enum(game.CachePolicy));
        command.Parameters.AddWithValue("$verification_policy", DbConvert.Enum(game.VerificationPolicy));
        command.Parameters.AddWithValue("$source_revision", game.SourceRevision);
        command.Parameters.AddWithValue("$cache_revision", game.CacheRevision);
        command.Parameters.AddWithValue("$last_full_scan_utc", (object?)DbConvert.Utc(game.LastFullScanUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_incremental_scan_utc", (object?)DbConvert.Utc(game.LastIncrementalScanUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_played_utc", (object?)DbConvert.Utc(game.LastPlayedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$cache_size_bytes", game.CacheSizeBytes);
        command.Parameters.AddWithValue("$is_pinned", game.IsPinned ? 1 : 0);
        command.Parameters.AddWithValue("$cache_status", DbConvert.Enum(game.CacheStatus));
        command.Parameters.AddWithValue("$contains_possible_save_data", game.ContainsPossibleSaveData ? 1 : 0);
        command.Parameters.AddWithValue("$pending_manual_save_backup", game.PendingManualSaveBackup ? 1 : 0);
        command.Parameters.AddWithValue("$last_cache_refresh_utc", (object?)DbConvert.Utc(game.LastCacheRefreshUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$management_intent", DbConvert.Enum(game.ManagementIntent));
        command.Parameters.AddWithValue("$launch_mode_override", DbConvert.Enum(game.LaunchModeOverride));
        command.Parameters.AddWithValue("$executable_relative_path", (object?)game.ExecutableRelativePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$working_directory_relative_path", (object?)game.WorkingDirectoryRelativePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(game.CreatedUtc));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(game.UpdatedUtc));
    }

    internal static GameRecord ReadGame(SqliteDataReader reader) => new()
    {
        GameId = reader.String("game_id"),
        VniteGameId = reader.NullableString("vnite_game_id"),
        DisplayName = reader.String("display_name"),
        SourceRoot = reader.String("source_root"),
        CacheRoot = reader.String("cache_root"),
        ExecutablePath = reader.String("executable_path"),
        ArgumentsJson = reader.String("arguments_json"),
        WorkingDirectory = reader.String("working_directory"),
        LaunchPolicy = DbConvert.Enum<LaunchPolicy>(reader.String("launch_policy")),
        CachePolicy = DbConvert.Enum<CachePolicy>(reader.String("cache_policy")),
        VerificationPolicy = DbConvert.Enum<VerificationPolicy>(reader.String("verification_policy")),
        SourceRevision = reader.Int64("source_revision"),
        CacheRevision = reader.Int64("cache_revision"),
        LastFullScanUtc = DbConvert.DateOrNull(reader.NullableString("last_full_scan_utc")),
        LastIncrementalScanUtc = DbConvert.DateOrNull(reader.NullableString("last_incremental_scan_utc")),
        LastPlayedUtc = DbConvert.DateOrNull(reader.NullableString("last_played_utc")),
        CacheSizeBytes = reader.Int64("cache_size_bytes"),
        IsPinned = reader.Int64("is_pinned") == 1,
        ContainsPossibleSaveData = reader.Int64("contains_possible_save_data") == 1,
        PendingManualSaveBackup = reader.Int64("pending_manual_save_backup") == 1,
        LastCacheRefreshUtc = DbConvert.DateOrNull(reader.NullableString("last_cache_refresh_utc")),
        ManagementIntent = DbConvert.Enum<ManagementIntent>(reader.String("management_intent")),
        LaunchModeOverride = DbConvert.Enum<GameLaunchModeOverride>(reader.String("launch_mode_override")),
        ExecutableRelativePath = reader.NullableString("executable_relative_path"),
        WorkingDirectoryRelativePath = reader.NullableString("working_directory_relative_path"),
        CacheStatus = DbConvert.Enum<CacheStatus>(reader.String("cache_status")),
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        UpdatedUtc = DbConvert.Date(reader.String("updated_utc"))
    };
}
