using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed record DatabaseOptions(string DatabasePath, int BusyTimeoutMilliseconds = 5000, bool ReadOnly = false)
{
    public static DatabaseOptions Default() => new(VniteGameCache.Contracts.VgcPaths.DatabasePath);
}

public sealed class SqliteConnectionFactory(DatabaseOptions options)
{
    public string DatabasePath => options.DatabasePath;

    public SqliteConnection OpenConnection()
    {
        try
        {
            if (options.ReadOnly)
            {
                var readOnlyBuilder = new SqliteConnectionStringBuilder
                {
                    DataSource = options.DatabasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                };
                var readOnlyConnection = new SqliteConnection(readOnlyBuilder.ToString());
                readOnlyConnection.DefaultTimeout = ResolveCommandTimeoutSeconds(options.BusyTimeoutMilliseconds);
                readOnlyConnection.Open();
                ExecuteScalar(readOnlyConnection, $"PRAGMA busy_timeout = {options.BusyTimeoutMilliseconds};");
                ExecuteScalar(readOnlyConnection, "PRAGMA query_only = ON;");
                return readOnlyConnection;
            }

            var directory = Path.GetDirectoryName(options.DatabasePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private
            };
            var connection = new SqliteConnection(builder.ToString());
            connection.DefaultTimeout = ResolveCommandTimeoutSeconds(options.BusyTimeoutMilliseconds);
            connection.Open();
            Configure(connection, options.BusyTimeoutMilliseconds);
            return connection;
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 26)
        {
            throw new PersistenceException("database_corrupt", "SQLite database is corrupt. It was not deleted or recreated.", error);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or SqliteException)
        {
            throw new PersistenceException("database_open_failed", $"Failed to open SQLite database: {options.DatabasePath}", error);
        }
    }

    public static void Configure(SqliteConnection connection, int busyTimeoutMilliseconds = 5000)
    {
        ExecuteScalar(connection, $"PRAGMA busy_timeout = {busyTimeoutMilliseconds};");
        ExecuteScalar(connection, "PRAGMA foreign_keys = ON;");
        var currentMode = ExecuteScalar(connection, "PRAGMA journal_mode;")?.ToString();
        if (!string.Equals(currentMode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            ExecuteScalar(connection, "PRAGMA journal_mode = WAL;");
        }
        ExecuteScalar(connection, "PRAGMA synchronous = NORMAL;");
    }

    private static int ResolveCommandTimeoutSeconds(int busyTimeoutMilliseconds) =>
        busyTimeoutMilliseconds <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(busyTimeoutMilliseconds / 1000.0));

    private static object? ExecuteScalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}

public static class SqliteMaintenance
{
    public static void BackupOnline(string sourceDatabasePath, string destinationPath, bool overwrite = false)
    {
        if (!File.Exists(sourceDatabasePath))
        {
            throw new FileNotFoundException("Source SQLite database not found.", sourceDatabasePath);
        }

        var fullDestination = Path.GetFullPath(destinationPath);
        if (!overwrite && File.Exists(fullDestination))
        {
            throw new IOException($"Destination backup file already exists: {fullDestination}");
        }

        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{fullDestination}.{Guid.NewGuid():N}.tmp";
        try
        {
            var sourceBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = sourceDatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            };
            var destBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            };

            using (var source = new SqliteConnection(sourceBuilder.ToString()))
            using (var destination = new SqliteConnection(destBuilder.ToString()))
            {
                source.DefaultTimeout = 10;
                destination.DefaultTimeout = 10;
                source.Open();
                destination.Open();
                using (var cmd = source.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA busy_timeout = 5000;";
                    cmd.ExecuteScalar();
                }
                source.BackupDatabase(destination);
            }

            File.Move(tempPath, fullDestination, overwrite);
        }
        finally
        {
            TryDeleteFile(tempPath);
            TryDeleteFile(tempPath + "-wal");
            TryDeleteFile(tempPath + "-shm");
        }
    }

    public static void VerifySnapshot(string path)
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        source.Open();
        using var snapshot = source.BeginTransaction(deferred: true);
        ValidateIntegrity(source, snapshot);
    }

    public static void RestoreAtomic(string backupPath, string targetDatabasePath, Action? commitSettings = null, Action? rollbackSettings = null)
    {
        if (!File.Exists(backupPath))
        {
            throw new FileNotFoundException("Backup SQLite database not found.", backupPath);
        }

        if (Path.GetFullPath(backupPath).Equals(Path.GetFullPath(targetDatabasePath),StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cannot restore a database onto itself");

        var fullTarget = Path.GetFullPath(targetDatabasePath);
        var directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var lease = new FileStream(fullTarget + ".maintenance", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        SqliteConnection.ClearAllPools();
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = backupPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = fullTarget, DefaultTimeout = 2, Pooling = false, Cache = SqliteCacheMode.Private }.ToString());
        source.Open();
        using var snapshot = source.BeginTransaction(deferred: true);
        ValidateIntegrity(source, snapshot);
        target.Open();
        using var gate = target.CreateCommand();
        // Keep the SQLite file lock across COMMIT and the backup API's own transaction.
        gate.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; COMMIT;";
        gate.ExecuteNonQuery();
        try
        {
            commitSettings?.Invoke();
            source.BackupDatabase(target);
        }
        catch
        {
            rollbackSettings?.Invoke();
            throw;
        }
    }

    private static void ValidateIntegrity(SqliteConnection connection, SqliteTransaction snapshot)
    {
        using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = "PRAGMA integrity_check;";
        var result = command.ExecuteScalar()?.ToString();
        if (result == "ok")
        {
            command.CommandText = """
                SELECT max(schema_version) FROM migration_history
                WHERE (SELECT count(*) FROM sqlite_master WHERE type='table'
                    AND name IN ('games','launch_sessions','save_profiles','game_frontend_bindings','archive_sources'))=5;
                """;
            if (Convert.ToInt32(command.ExecuteScalar() is long version ? version : 0) != Schema.CurrentVersion)
                throw new InvalidDataException("Expected VGC schema 6");
        }
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new PersistenceException("database_corrupt", $"Backup SQLite integrity_check failed: {result ?? "<null>"}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class DbConvert
{
    public static string Enum<T>(T value) where T : struct, Enum => value.ToString();
    public static T Enum<T>(string value) where T : struct, Enum
    {
        if (!System.Enum.TryParse<T>(value, ignoreCase: false, out var parsed) || !System.Enum.IsDefined(parsed))
        {
            throw new PersistenceException("invalid_enum", $"Invalid {typeof(T).Name}: {value}");
        }
        return parsed;
    }

    public static string Utc(DateTimeOffset value) => value.ToUniversalTime().ToString("O");
    public static string? Utc(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O");
    public static DateTimeOffset Date(string value) => DateTimeOffset.Parse(value).ToUniversalTime();
    public static DateTimeOffset? DateOrNull(string? value) => value is null ? null : DateTimeOffset.Parse(value).ToUniversalTime();
}


