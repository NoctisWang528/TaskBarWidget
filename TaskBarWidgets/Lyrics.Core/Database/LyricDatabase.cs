using Microsoft.Data.Sqlite;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Database;

// Old releases created both databases during startup even when the user had
// never used a mapping or offset. A read-only existence probe lets those
// databases stay cold. EF still owns the schema and all record access.
internal static class LyricDatabase
{
    internal static bool HasOffsets() => HasRows(AppDataPaths.TrackOffsetsPath, nameof(UserDataDbContext.TrackLyricOffsets));
    internal static bool HasMappings() => HasRows(AppDataPaths.SongMappingsPath, nameof(SongSearchMapDbContext.SongSearchMaps));

    private static bool HasRows(string path, string table)
    {
        // File.Exists hides permission errors. A missing file and a locked
        // database must not both become a permanent empty offset index.
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1
            }.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT 1 FROM [{table}] LIMIT 1";
            return command.ExecuteScalar() is not null;
        }
        catch (SqliteException)
        {
            // Empty files without a schema and older database layouts still
            // go through the regular initialization and error handling.
            return true;
        }
    }
}
