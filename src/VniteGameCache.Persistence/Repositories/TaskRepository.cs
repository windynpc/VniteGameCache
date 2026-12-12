using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed class TaskRepository(SqliteConnectionFactory factory) : ITaskRepository
{
    public void Create(TaskRecord record)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO task_records(task_id, game_id, task_type, state, created_utc, updated_utc, started_utc, completed_utc,
            progress_current, progress_total, retry_count, last_error_code, last_error_message, recovery_payload_json)
            VALUES($task_id, $game_id, $task_type, $state, $created_utc, $updated_utc, $started_utc, $completed_utc,
            $progress_current, $progress_total, $retry_count, $last_error_code, $last_error_message, $recovery_payload_json);
            """;
        AddTaskParameters(command, record);
        command.ExecuteNonQuery();
    }

    public TaskRecord? GetById(string taskId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM task_records WHERE task_id = $task_id;";
        command.Parameters.AddWithValue("$task_id", taskId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public IReadOnlyList<TaskRecord> ListByGame(string gameId)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM task_records WHERE game_id = $game_id ORDER BY created_utc;";
        command.Parameters.AddWithValue("$game_id", gameId);
        using var reader = command.ExecuteReader();
        var records = new List<TaskRecord>();
        while (reader.Read()) records.Add(ReadTask(reader));
        return records;
    }

    public IReadOnlyList<TaskRecord> GetPendingOrInterrupted()
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM task_records WHERE state IN ('Pending','Interrupted') ORDER BY updated_utc;";
        using var reader = command.ExecuteReader();
        var records = new List<TaskRecord>();
        while (reader.Read()) records.Add(ReadTask(reader));
        return records;
    }

    public int MarkStaleActiveTasksInterrupted(DateTimeOffset staleBeforeUtc)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE task_records
            SET state='Interrupted',
                updated_utc=$updated_utc,
                last_error_code='stale_task_recovered',
                last_error_message='Active cache task was stale after Agent restart.'
            WHERE state IN ('Checking','Copying','Verifying') AND updated_utc < $stale_before_utc;
            """;
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$stale_before_utc", DbConvert.Utc(staleBeforeUtc));
        return command.ExecuteNonQuery();
    }

    public void UpdateState(string taskId, TaskState state, string? errorCode = null, string? errorMessage = null)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE task_records SET state=$state, updated_utc=$updated_utc,
            started_utc=COALESCE(started_utc, CASE WHEN $state IN ('Checking','Launching','Running') THEN $updated_utc ELSE started_utc END),
            completed_utc=CASE WHEN $state IN ('Completed','Failed','Cancelled','Conflict') THEN $updated_utc ELSE completed_utc END,
            last_error_code=$last_error_code, last_error_message=$last_error_message
            WHERE task_id=$task_id;
            """;
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$state", DbConvert.Enum(state));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$last_error_code", (object?)errorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_error_message", (object?)errorMessage ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void UpdateProgress(string taskId, long current, long? total)
    {
        using var connection = factory.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE task_records SET progress_current=$current, progress_total=$total, updated_utc=$updated_utc WHERE task_id=$task_id;";
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$current", current);
        command.Parameters.AddWithValue("$total", (object?)total ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
    }

    internal static void AddTaskParameters(SqliteCommand command, TaskRecord record)
    {
        command.Parameters.AddWithValue("$task_id", record.TaskId);
        command.Parameters.AddWithValue("$game_id", (object?)record.GameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$task_type", record.TaskType);
        command.Parameters.AddWithValue("$state", DbConvert.Enum(record.State));
        command.Parameters.AddWithValue("$created_utc", DbConvert.Utc(record.CreatedUtc));
        command.Parameters.AddWithValue("$updated_utc", DbConvert.Utc(record.UpdatedUtc));
        command.Parameters.AddWithValue("$started_utc", (object?)DbConvert.Utc(record.StartedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed_utc", (object?)DbConvert.Utc(record.CompletedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$progress_current", record.ProgressCurrent);
        command.Parameters.AddWithValue("$progress_total", (object?)record.ProgressTotal ?? DBNull.Value);
        command.Parameters.AddWithValue("$retry_count", record.RetryCount);
        command.Parameters.AddWithValue("$last_error_code", (object?)record.LastErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$last_error_message", (object?)record.LastErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$recovery_payload_json", (object?)record.RecoveryPayloadJson ?? DBNull.Value);
    }

    internal static TaskRecord ReadTask(SqliteDataReader reader) => new()
    {
        TaskId = reader.String("task_id"),
        GameId = reader.NullableString("game_id"),
        TaskType = reader.String("task_type"),
        State = DbConvert.Enum<TaskState>(reader.String("state")),
        CreatedUtc = DbConvert.Date(reader.String("created_utc")),
        UpdatedUtc = DbConvert.Date(reader.String("updated_utc")),
        StartedUtc = DbConvert.DateOrNull(reader.NullableString("started_utc")),
        CompletedUtc = DbConvert.DateOrNull(reader.NullableString("completed_utc")),
        ProgressCurrent = reader.Int64("progress_current"),
        ProgressTotal = reader.NullableInt64("progress_total"),
        RetryCount = (int)reader.Int64("retry_count"),
        LastErrorCode = reader.NullableString("last_error_code"),
        LastErrorMessage = reader.NullableString("last_error_message"),
        RecoveryPayloadJson = reader.NullableString("recovery_payload_json")
    };
}
