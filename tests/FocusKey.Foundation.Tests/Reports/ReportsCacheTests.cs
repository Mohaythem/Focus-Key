using FocusKey.Foundation.Data;
using FocusKey.Foundation.History;
using FocusKey.Foundation.Reports;
using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Tests.Sessions;

namespace FocusKey.Foundation.Tests.Reports;

/// <summary>
/// Report cache (fix #7): the whole-table streak/earliest projection is computed once per data
/// version and reused across period navigation and refreshes; any session write or history import
/// invalidates it immediately.
/// </summary>
public sealed class ReportsCacheTests
{
    [Fact]
    public async Task NavigationAndRefreshes_ReuseTheProjectionWithoutRescanning()
    {
        using var store = new SessionStore();
        var service = NewService(store);
        await seedAsync(store, service);

        var first = await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
        long afterFirst = service.StreakComputationsForTesting;
        Assert.Equal(1, afterFirst);

        // Period navigation and refreshes reuse the cached projection.
        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 8));
        await service.ReadAsync(ReportPeriod.Monthly, new DateOnly(2026, 9, 10));
        await service.ReadAsync(ReportPeriod.Yearly, new DateOnly(2026, 9, 10));
        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
        Assert.Equal(afterFirst, service.StreakComputationsForTesting);

        // Cached values are the real ones.
        Assert.Equal(1, first.Streaks.CurrentStreak);
    }

    [Fact]
    public async Task SessionWrite_InvalidatesTheProjection()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero));
        var service = new ReportsService(store.Repository, clock, () => TimeZoneInfo.Utc);
        await seedAsync(store, service);
        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
        long before = service.StreakComputationsForTesting;

        // A new completed Work session on Sep 11 extends the streak to 2 days (once the clock
        // reaches that day — future days never qualify).
        await store.Repository.AddAsync(completed(new DateTimeOffset(2026, 9, 11, 9, 0, 0, TimeSpan.Zero)));
        clock.Set(new DateTimeOffset(2026, 9, 11, 12, 0, 0, TimeSpan.Zero));

        Assert.True(store.Repository.DataVersion > 0);
        var after = await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 11));
        Assert.Equal(before + 1, service.StreakComputationsForTesting);
        Assert.Equal(2, after.Streaks.CurrentStreak);
    }

    [Fact]
    public async Task HistoryImport_InvalidatesTheProjection()
    {
        using var temp = new TempDirectory();
        var connections = new SqliteConnectionFactory(Path.Combine(temp.Path, "cache.db"));
        new DatabaseBootstrapper(connections).Initialize();
        var sessionRepo = new SqliteSessionRepository(connections);
        var historyRepo = new SqliteHistoricalFocusRepository(connections);
        var service = new ReportsService(sessionRepo, historyRepo, new ManualTimeProvider(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero)), () => TimeZoneInfo.Utc);

        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
        long before = service.StreakComputationsForTesting;
        Assert.Equal(0, sessionRepo.DataVersion); // no session writes yet

        await historyRepo.ImportAsync(new List<HistoricalFocusEntry> { new(new DateOnly(2026, 9, 10), "", 3.0) }, 1, 0);
        Assert.Equal(1, historyRepo.DataVersion);

        var after = await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
        Assert.Equal(before + 1, service.StreakComputationsForTesting);
        // Imported focus qualifies its day for the streak.
        Assert.Equal(1, after.Streaks.CurrentStreak);
    }

    [Fact]
    public async Task LocalDayRollover_RecomputesTheProjection()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 9, 10, 23, 50, 0, TimeSpan.Zero));
        var service = new ReportsService(store.Repository, clock, () => TimeZoneInfo.Utc);
        await store.Repository.AddAsync(completed(new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero)));

        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
        long before = service.StreakComputationsForTesting;

        clock.Set(new DateTimeOffset(2026, 9, 11, 0, 5, 0, TimeSpan.Zero)); // local day rolled over
        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 11));
        Assert.Equal(before + 1, service.StreakComputationsForTesting);
    }

    private static ReportsService NewService(SessionStore store) =>
        new(store.Repository, new ManualTimeProvider(new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero)), () => TimeZoneInfo.Utc);

    private static async Task seedAsync(SessionStore store, ReportsService service)
    {
        await store.Repository.AddAsync(completed(new DateTimeOffset(2026, 9, 10, 9, 0, 0, TimeSpan.Zero)));
        await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 10));
    }

    private static SessionRecord completed(DateTimeOffset start) => TestSessions.Finished(
        SessionStatus.Completed,
        startedAt: start,
        plannedDuration: TimeSpan.FromMinutes(25),
        actualDuration: TimeSpan.FromMinutes(25));
}
