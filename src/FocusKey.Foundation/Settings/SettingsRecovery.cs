using System.Globalization;
using FocusKey.Foundation.Data;

namespace FocusKey.Foundation.Settings;

/// <summary>
/// The outcome of a settings load that repaired corrupt persisted values: the recovered settings,
/// the persisted fields that had to revert to their defaults, and the path of the database backup
/// taken before the repair was written back (null when no repair happened, or when the backup copy
/// failed — in which case the corrupt row is left untouched for the next start to retry).
/// </summary>
public sealed record SettingsLoadOutcome(
    ApplicationSettings Settings,
    IReadOnlyList<string> RepairedFields,
    string? BackupPath);

/// <summary>
/// Copies the local database (including WAL/SHM sidecars) into a timestamped backup folder next to
/// the database file, before any repair write. Returns null when the copy fails; callers must
/// treat null as "do not write the repair yet" so the original data is preserved.
/// </summary>
public static class SettingsDatabaseBackup
{
    public static string? CreateSnapshot(SqliteConnectionFactory connections)
    {
        try
        {
            string databaseFile = connections.DatabaseFile;
            string? directory = Path.GetDirectoryName(databaseFile);
            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            string backupDirectory = Path.Combine(directory, "backups");
            Directory.CreateDirectory(backupDirectory);
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string extension = Path.GetExtension(databaseFile);
            string target = Path.Combine(backupDirectory, $"settings-backup-{stamp}{extension}");

            File.Copy(databaseFile, target, overwrite: true);
            foreach (string sidecar in new[] { "-wal", "-shm" })
            {
                string source = databaseFile + sidecar;
                if (File.Exists(source))
                {
                    File.Copy(source, target + sidecar, overwrite: true);
                }
            }

            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
