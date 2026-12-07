using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Read-only host-selection evidence, not a license or credential check.
/// A missing or unreadable licensing file must not permit a standalone database
/// to enter a legacy operational composition.</summary>
public static class StandaloneDatabaseBoundary
{
    public static bool RequiresIsolatedHost(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        try
        {
            var attributes = File.GetAttributes(databasePath);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return true;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
                DefaultTimeout = 2,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND lower(name) = 'local_settings' LIMIT 1";
            if (command.ExecuteScalar() is null)
                return false; // An older, valid SQLite schema can predate local settings.
            command.CommandText = "SELECT 1 FROM local_settings WHERE Key = $owner OR Key LIKE $staff LIMIT 1";
            command.Parameters.AddWithValue("$owner", StandaloneAdminBootstrapStore.RecordKey);
            command.Parameters.AddWithValue("$staff", StandaloneAccessStore.Prefix + "%");
            return command.ExecuteScalar() is not null;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            // Unknown or corrupt database evidence is never permission to start
            // a legacy host. Do not migrate, recreate, delete or log its records.
            return true;
        }
    }
}
