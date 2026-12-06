using FocusKey.Foundation.Data;
using FocusKey.Foundation.History;
using FocusKey.Foundation.Reports;
using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Tests.Sessions;

namespace FocusKey.Foundation.Tests.History;

/// <summary>
/// Export/import round-trip contract (repeal of the merged native+imported export row): native
/// sessions travel under their own sentinel project, imported rows keep theirs, and re-importing
/// an export can never inflate report totals.
/// </summary>
public sealed class ExportImportRoundTripTests
{
    [Fact]
    public async Task RoundTrip_SeparatesImportedFromNativeAndNeverInflates()
    {
        using var temp = new TempDirectory();
        var connections = new SqliteConnectionFactory(Path.Combine(temp.Path, "roundtrip.db"));
        new DatabaseBootstrapper(connections).Initialize();
        var sessionRepo = new SqliteSessionRepository(connections);
        var historyRepo = new SqliteHistoricalFocusRepository(connections);
        var historyService = new HistoricalFocusService(historyRepo, sessionRepo, () => TimeZoneInfo.Utc);

        var date = new DateOnly(2026, 9, 10);
        var start = new DateTimeOffset(2026, 9, 10, 10, 0, 0, TimeSpan.Zero);
        await historyRepo.ImportAsync(new List<HistoricalFocusEntry> { new(date, "", 3.0) }, 1, 0);
        await sessionRepo.AddAsync(TestSessions.Finished(SessionStatus.Completed,
            startedAt: start, plannedDuration: TimeSpan.FromMinutes(20), actualDuration: TimeSpan.FromMinutes(20)));

        var reports = new ReportsService(sessionRepo, historyRepo, new ManualTimeProvider(start.AddHours(2)), () => TimeZoneInfo.Utc);
        var before = await reports.ReadAsync(ReportPeriod.Weekly, date);
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(20), before.Totals.FocusTime);

        // First export: two separate rows — the imported row keeps its own project, native time
        // travels under the sentinel label, and nothing is summed.
        string firstExport = await historyService.ExportWebsiteCsvAsync();
        Assert.Contains($"20260910\t\"\"\t180{Environment.NewLine}", firstExport);
        Assert.Contains($"20260910\t\"{HistoricalFocusService.NativeProjectSentinel}\"\t20{Environment.NewLine}", firstExport);

        // First re-import stores the sentinel mirror row; report totals are unchanged because
        // mirrors are excluded from imported-history aggregation.
        var firstReimport = await historyService.ImportWebsiteCsvAsync(firstExport);
        Assert.True(firstReimport.Success);
        Assert.Equal(1, firstReimport.NewRecords);
        Assert.Equal(0, firstReimport.UpdatedRecords);
        var afterFirst = await reports.ReadAsync(ReportPeriod.Weekly, date);
        Assert.Equal(before.Totals.FocusTime, afterFirst.Totals.FocusTime);

        // Second re-import is a pure no-op: every row already equals its stored value.
        var secondReimport = await historyService.ImportWebsiteCsvAsync(firstExport);
        Assert.True(secondReimport.Success);
        Assert.Equal(0, secondReimport.NewRecords);
        Assert.Equal(0, secondReimport.UpdatedRecords);
        Assert.Equal(2, secondReimport.DuplicateRecords);
        var afterSecond = await reports.ReadAsync(ReportPeriod.Weekly, date);
        Assert.Equal(before.Totals.FocusTime, afterSecond.Totals.FocusTime);

        // The export is a fixed point: exporting again is byte-identical, so the loop cannot grow.
        string secondExport = await historyService.ExportWebsiteCsvAsync();
        Assert.Equal(firstExport, secondExport);
    }

    [Fact]
    public async Task SubMinuteSession_IsExportedAsOneMinuteInsteadOfBeingDropped()
    {
        using var temp = new TempDirectory();
        var connections = new SqliteConnectionFactory(Path.Combine(temp.Path, "subminute.db"));
        new DatabaseBootstrapper(connections).Initialize();
        var sessionRepo = new SqliteSessionRepository(connections);
        var historyRepo = new SqliteHistoricalFocusRepository(connections);
        var historyService = new HistoricalFocusService(historyRepo, sessionRepo, () => TimeZoneInfo.Utc);

        await sessionRepo.AddAsync(TestSessions.Finished(SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 10, 10, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromSeconds(29),
            actualDuration: TimeSpan.FromSeconds(29)));

        string exported = await historyService.ExportWebsiteCsvAsync();

        // 29 seconds used to round to zero and vanish silently from the backup file.
        Assert.Contains($"20260910\t\"{HistoricalFocusService.NativeProjectSentinel}\"\t1{Environment.NewLine}", exported);
    }

    [Fact]
    public async Task StaleSentinelMirrorRows_AreNotReExportedOrDuplicated()
    {
        using var temp = new TempDirectory();
        var connections = new SqliteConnectionFactory(Path.Combine(temp.Path, "mirror.db"));
        new DatabaseBootstrapper(connections).Initialize();
        var sessionRepo = new SqliteSessionRepository(connections);
        var historyRepo = new SqliteHistoricalFocusRepository(connections);
        var historyService = new HistoricalFocusService(historyRepo, sessionRepo, () => TimeZoneInfo.Utc);

        var date = new DateOnly(2026, 9, 10);
        // A stale mirror left by an earlier import round trip claims 5 hours for this date.
        await historyRepo.ImportAsync(new List<HistoricalFocusEntry>
        {
            new(date, HistoricalFocusService.NativeProjectSentinel, 5.0),
        }, 1, 0);
        await sessionRepo.AddAsync(TestSessions.Finished(SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 10, 10, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromMinutes(20),
            actualDuration: TimeSpan.FromMinutes(20)));

        string exported = await historyService.ExportWebsiteCsvAsync();

        // Exactly one sentinel row per date, derived from the sessions table — never two rows
        // for the same key (which the importer would reject as a conflict).
        var sentinelLines = exported.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(HistoricalFocusService.NativeProjectSentinel, StringComparison.Ordinal))
            .ToArray();
        var line = Assert.Single(sentinelLines);
        Assert.Contains("\t20", line, StringComparison.Ordinal);
        Assert.DoesNotContain("300", line, StringComparison.Ordinal);
    }
}
