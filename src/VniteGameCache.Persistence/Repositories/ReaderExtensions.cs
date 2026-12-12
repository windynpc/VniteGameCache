using Microsoft.Data.Sqlite;

namespace VniteGameCache.Persistence;

internal static class ReaderExtensions
{
    public static string String(this SqliteDataReader reader, string name) => reader.GetString(reader.GetOrdinal(name));
    public static string? NullableString(this SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
    public static long Int64(this SqliteDataReader reader, string name) => reader.GetInt64(reader.GetOrdinal(name));
    public static long? NullableInt64(this SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }
}
