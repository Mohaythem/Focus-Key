using FocusKey.Foundation.Data;
using FocusKey.Foundation.Settings;
using Microsoft.Data.Sqlite;

namespace FocusKey.Foundation.Tests.Settings;

/// <summary>
/// Recovering settings load (fix #3): corrupt fields revert to their defaults individually, valid
/// fields are preserved, the database is backed up before the repair is written back, and the app
/// can open instead of failing hard.
/// </summary>
public sealed class SettingsRecoveryTests
{
    [Fact]
    public async Task InvalidUiScale_RevertsToDefaultBacksUpAndPersistsTheRepair()
    {
        using var fixture = new Fixture();
        fixture.Corrupt("PRAGMA ignore_check_constraints = ON; UPDATE application_settings SET ui_scale_percent = 500 WHERE singleton = 1;");

        var outcome = await fixture.Repository.LoadWithRecoveryAsync();

        Assert.Equal(new[] { "UiScalePercent" }, outcome.RepairedFields);
        Assert.Equal(100, outcome.Settings.UiScalePercent);
        Assert.NotNull(outcome.BackupPath);
        Assert.True(File.Exists(outcome.BackupPath), "the pre-repair database backup must exist");

        // The repair was persisted: the strict loader now succeeds and the row holds the default.
        Assert.Equal(100, (await fixture.Repository.LoadAsync()).UiScalePercent);
    }

    [Fact]
    public async Task InvalidWorkDuration_RevertsWhileValidFieldsArePreserved()
    {
        using var fixture = new Fixture();
        var custom = ApplicationSettings.Default with { WorkDuration = TimeSpan.FromMinutes(45), BreakDuration = TimeSpan.FromMinutes(7) };
        await fixture.Repository.SaveAsync(custom);
        fixture.Corrupt("PRAGMA ignore_check_constraints = ON; UPDATE application_settings SET work_duration_seconds = -5 WHERE singleton = 1;");

        var outcome = await fixture.Repository.LoadWithRecoveryAsync();

        Assert.Equal(TimeSpan.FromMinutes(30), outcome.Settings.WorkDuration);
        Assert.Equal(TimeSpan.FromMinutes(7), outcome.Settings.BreakDuration);
        Assert.Contains("WorkDuration", outcome.RepairedFields);
        Assert.Equal(1, outcome.RepairedFields.Count);
    }

    [Fact]
    public async Task InvalidAppearanceAndColor_RevertToDefaults()
    {
        using var fixture = new Fixture();
        fixture.Corrupt("UPDATE application_settings SET appearance = 'sepia', work_color = '#GG0000' WHERE singleton = 1;");

        var outcome = await fixture.Repository.LoadWithRecoveryAsync();

        Assert.Equal(Appearance.System, outcome.Settings.Appearance);
        Assert.Equal(HexColor.Parse("#2F8F83"), outcome.Settings.WorkColor);
        Assert.Contains("Appearance", outcome.RepairedFields);
        Assert.Contains("WorkColor", outcome.RepairedFields);
    }

    [Fact]
    public async Task HalfSetOverlayPosition_NullsBothAndReports()
    {
        using var fixture = new Fixture();
        fixture.Corrupt("UPDATE application_settings SET overlay_position_x = 120 WHERE singleton = 1;");

        var outcome = await fixture.Repository.LoadWithRecoveryAsync();

        Assert.Null(outcome.Settings.OverlayPositionX);
        Assert.Null(outcome.Settings.OverlayPositionY);
        Assert.Contains("OverlayPosition", outcome.RepairedFields);
    }

    [Fact]
    public async Task CorruptThemeColor_RevertsToDefaultPalette()
    {
        using var fixture = new Fixture();
        fixture.Corrupt("PRAGMA ignore_check_constraints = ON; UPDATE theme_settings SET dark_background = 'not-a-color' WHERE singleton = 1;");

        var outcome = await fixture.Repository.LoadWithRecoveryAsync();

        Assert.Equal(ThemeConfiguration.DefaultDark.Background, outcome.Settings.DarkTheme?.Background);
        Assert.Contains("DarkBackground", outcome.RepairedFields);
    }

    [Fact]
    public async Task ValidSettings_LoadWithoutRepairOrBackup()
    {
        using var fixture = new Fixture();
        var outcome = await fixture.Repository.LoadWithRecoveryAsync();

        Assert.Equal(ApplicationSettings.Default, outcome.Settings);
        Assert.Empty(outcome.RepairedFields);
        Assert.Null(outcome.BackupPath);
    }

    [Fact]
    public async Task MissingAuthoritativeRecord_StillThrows()
    {
        using var fixture = new Fixture();
        fixture.Corrupt("DELETE FROM application_settings;");

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Repository.LoadWithRecoveryAsync());
    }

    [Fact]
    public async Task RestoreDefaultsWithBackupAsync_BacksUpThenRestoresDefaults()
    {
        using var fixture = new Fixture();
        var custom = ApplicationSettings.Default with { WorkDuration = TimeSpan.FromMinutes(50) };
        var service = new SettingsService(fixture.Repository, () => SettingsDatabaseBackup.CreateSnapshot(fixture.Connections));
        await service.SaveAsync(custom);

        string? backup = await service.RestoreDefaultsWithBackupAsync();

        Assert.NotNull(backup);
        Assert.True(File.Exists(backup));
        Assert.Equal(ApplicationSettings.Default, await service.LoadAsync());
        Assert.Null(service.LastRecovery);

        // The backup still holds the pre-restore values (50-minute work duration).
        string backupDb = backup!;
        var backupConnections = new SqliteConnectionFactory(backupDb);
        var backupRepository = new SqliteSettingsRepository(backupConnections);
        Assert.Equal(TimeSpan.FromMinutes(50), (await backupRepository.LoadAsync()).WorkDuration);
    }

    private sealed class Fixture : IDisposable
    {
        public TempDirectory Directory { get; } = new();
        public SqliteConnectionFactory Connections { get; }
        public SqliteSettingsRepository Repository { get; }

        public Fixture()
        {
            Connections = new SqliteConnectionFactory(Path.Combine(Directory.Path, "focus_key.db"));
            new DatabaseBootstrapper(Connections).Initialize();
            Repository = new SqliteSettingsRepository(Connections);
        }

        public void Corrupt(string sql)
        {
            // Simulated external corruption bypasses the schema's CHECK constraints, exactly like
            // an external tool writing a corrupt value would.
            Execute("PRAGMA ignore_check_constraints = ON;");
            Execute(sql);
            Execute("PRAGMA ignore_check_constraints = OFF;");
        }

        private void Execute(string sql)
        {
            using SqliteConnection connection = Connections.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public void Dispose() => Directory.Dispose();
    }
}
