using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

public sealed record DatabaseOptions(string DatabasePath, int BusyTimeoutMilliseconds = 5000, bool ReadOnly = false)
{
    public static DatabaseOptions Default()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VniteGameCache",
            "data");
        return new DatabaseOptions(Path.Combine(root, "vnite-game-cache.db"));
    }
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
                ExecuteScalar(readOnlyConnection, "PRAGMA query_only = ON;");
                ExecuteScalar(readOnlyConnection, $"PRAGMA busy_timeout = {options.BusyTimeoutMilliseconds};");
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
        ExecuteScalar(connection, "PRAGMA foreign_keys = ON;");
        ExecuteScalar(connection, "PRAGMA journal_mode = WAL;");
        ExecuteScalar(connection, "PRAGMA synchronous = NORMAL;");
        ExecuteScalar(connection, $"PRAGMA busy_timeout = {busyTimeoutMilliseconds};");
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

    public static void RestoreAtomic(string backupPath, string targetDatabasePath)
    {
        if (!File.Exists(backupPath))
        {
            throw new FileNotFoundException("Backup SQLite database not found.", backupPath);
        }

        ValidateIntegrity(backupPath);

        var fullTarget = Path.GetFullPath(targetDatabasePath);
        var directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{fullTarget}.{Guid.NewGuid():N}.restore.tmp";
        try
        {
            File.Copy(backupPath, tempPath, overwrite: true);
            SqliteConnection.ClearAllPools();
            TryDeleteFile(fullTarget + "-wal");
            TryDeleteFile(fullTarget + "-shm");
            File.Move(tempPath, fullTarget, overwrite: true);
            TryDeleteFile(fullTarget + "-wal");
            TryDeleteFile(fullTarget + "-shm");
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static void ValidateIntegrity(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        var result = command.ExecuteScalar()?.ToString();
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


