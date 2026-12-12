using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class SaveBackupRepository(SqliteConnectionFactory factory) : ISaveBackupRepository
{
    public void Create(SaveBackupRecord record)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO save_backups(backup_id, save_profile_id, game_id, backup_path, backup_type, created_utc,
            source_path, file_count, total_bytes, note, is_pinned)
            VALUES($backup_id, $save_profile_id, $game_id, $backup_path, $backup_type, $created_utc,
            $source_path, $file_count, $total_bytes, $note, $is_pinned);
            """;
        command.Parameters.AddWithValue("$backup_id", record.BackupId);
        command.Parameters.AddWithValue("$save_profile_id", record.SaveProfileId);
        command.Parameters.AddWithValue("$game_id", record.GameId);
        command.Parameters.AddWithValue("$backup_path", record.BackupPath);
        command.Parameters.AddWithValue("$backup_type", DbConvert.Enum(record.BackupType));
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(record.CreatedUtc));
        command.Parameters.AddWithValue("$source_path", record.SourcePath);
        command.Parameters.AddWithValue("$file_count", record.FileCount);
        command.Parameters.AddWithValue("$total_bytes", record.TotalBytes);
        command.Parameters.AddWithValue("$note", (object?)record.Note ?? DBNull.Value);
        command.Parameters.AddWithValue("$is_pinned", record.IsPinned ? 1 : 0);
        command.ExecuteNonQuery();
    }

    public SaveBackupRecord? GetById(string backupId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM save_backups WHERE backup_id=$backup_id;";
        command.Parameters.AddWithValue("$backup_id", backupId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<SaveBackupRecord> ListByProfile(string saveProfileId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM save_backups WHERE save_profile_id=$save_profile_id ORDER BY created_utc DESC;";
        command.Parameters.AddWithValue("$save_profile_id", saveProfileId);
        using var reader = command.ExecuteReader();
        var records = new List<SaveBackupRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    private static SaveBackupRecord Read(SqliteDataReader reader) => new()
    {
        BackupId = reader.String("backup_id"),
        SaveProfileId = reader.String("save_profile_id"),
        GameId = reader.String("game_id"),
        BackupPath = reader.String("backup_path"),
        BackupType = DbConvert.Enum<SaveBackupType>(reader.String("backup_type")),
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        SourcePath = reader.String("source_path"),
        FileCount = reader.Int64("file_count"),
        TotalBytes = reader.Int64("total_bytes"),
        Note = reader.NullableString("note"),
        IsPinned = reader.Int64("is_pinned") == 1
    };
}
