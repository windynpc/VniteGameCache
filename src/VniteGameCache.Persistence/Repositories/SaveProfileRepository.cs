using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class SaveProfileRepository(SqliteConnectionFactory factory) : ISaveProfileRepository
{
    public void Upsert(SaveProfileRecord record)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO save_profiles(save_profile_id, game_id, display_name, source_type, path_template, resolved_path,
            include_patterns_json, exclude_patterns_json, backup_root, last_backup_utc, last_restore_utc, is_primary,
            is_enabled, created_utc, updated_utc)
            VALUES($save_profile_id, $game_id, $display_name, $source_type, $path_template, $resolved_path,
            $include_patterns_json, $exclude_patterns_json, $backup_root, $last_backup_utc, $last_restore_utc,
            $is_primary, $is_enabled, $created_utc, $updated_utc)
            ON CONFLICT(save_profile_id) DO UPDATE SET
            display_name=excluded.display_name, source_type=excluded.source_type, path_template=excluded.path_template,
            resolved_path=excluded.resolved_path, include_patterns_json=excluded.include_patterns_json,
            exclude_patterns_json=excluded.exclude_patterns_json, backup_root=excluded.backup_root,
            last_backup_utc=excluded.last_backup_utc, last_restore_utc=excluded.last_restore_utc,
            is_primary=excluded.is_primary, is_enabled=excluded.is_enabled, updated_utc=excluded.updated_utc;
            """;
        Add(command, record);
        command.ExecuteNonQuery();
    }

    public SaveProfileRecord? GetById(string saveProfileId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM save_profiles WHERE save_profile_id=$save_profile_id;";
        command.Parameters.AddWithValue("$save_profile_id", saveProfileId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<SaveProfileRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM save_profiles WHERE game_id=$game_id ORDER BY is_primary DESC, display_name;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<SaveProfileRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    public void UpdateBackupUtc(string saveProfileId, DateTimeOffset backupUtc) => UpdateUtc(saveProfileId, "last_backup_utc", backupUtc);
    public void UpdateRestoreUtc(string saveProfileId, DateTimeOffset restoreUtc) => UpdateUtc(saveProfileId, "last_restore_utc", restoreUtc);

    private void UpdateUtc(string saveProfileId, string column, DateTimeOffset value)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE save_profiles SET {column}=$value, updated_utc=$updated_utc WHERE save_profile_id=$save_profile_id;";
        command.Parameters.AddWithValue("$save_profile_id", saveProfileId);
        command.Parameters.AddWithValue("$value", DbConvert.Utc(value));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
    }

    private static void Add(SqliteCommand command, SaveProfileRecord record)
    {
        command.Parameters.AddWithValue("$save_profile_id", record.SaveProfileId);
        command.Parameters.AddWithValue("$game_id", record.GameId);
        command.Parameters.AddWithValue("$display_name", record.DisplayName);
        command.Parameters.AddWithValue("$source_type", DbConvert.Enum(record.SourceType));
        command.Parameters.AddWithValue("$path_template", record.PathTemplate);
        command.Parameters.AddWithValue("$resolved_path", record.ResolvedPath);
        command.Parameters.AddWithValue("$include_patterns_json", record.IncludePatternsJson);
        command.Parameters.AddWithValue("$exclude_patterns_json", record.ExcludePatternsJson);
        command.Parameters.AddWithValue("$backup_root", record.BackupRoot);
        command.Parameters.AddWithValue("$last_backup_utc", (object?)DbConvert.Utc(record.LastBackupUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_restore_utc", (object?)DbConvert.Utc(record.LastRestoreUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$is_primary", record.IsPrimary ? 1 : 0);
        command.Parameters.AddWithValue("$is_enabled", record.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(record.CreatedUtc));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(record.UpdatedUtc));
    }

    private static SaveProfileRecord Read(SqliteDataReader reader) => new()
    {
        SaveProfileId = reader.String("save_profile_id"),
        GameId = reader.String("game_id"),
        DisplayName = reader.String("display_name"),
        SourceType = DbConvert.Enum<SaveProfileSourceType>(reader.String("source_type")),
        PathTemplate = reader.String("path_template"),
        ResolvedPath = reader.String("resolved_path"),
        IncludePatternsJson = reader.String("include_patterns_json"),
        ExcludePatternsJson = reader.String("exclude_patterns_json"),
        BackupRoot = reader.String("backup_root"),
        LastBackupUtc = DbConvert.DateOrNull(reader.NullableString("last_backup_utc")),
        LastRestoreUtc = DbConvert.DateOrNull(reader.NullableString("last_restore_utc")),
        IsPrimary = reader.Int64("is_primary") == 1,
        IsEnabled = reader.Int64("is_enabled") == 1,
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        UpdatedUtc = DbConvert.Date(reader.String("updated_utc"))
    };
}
