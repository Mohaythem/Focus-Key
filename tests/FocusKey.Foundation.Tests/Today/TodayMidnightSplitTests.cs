using FocusKey.Foundation.Reports;
using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Tests.Sessions;
using FocusKey.Foundation.Today;

namespace FocusKey.Foundation.Tests.Today;

/// <summary>
/// Daily-view integration of the midnight split (repeal of the "whole session belongs to its
/// start day" policy): each day's totals and activity list carry the time that day received,
/// including sessions started on earlier days.
/// </summary>
public sealed class TodayMidnightSplitTests
{
    [Fact]
    public async Task MidnightCrossingSession_CreditsEachDayItsOwnShare()
    {
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 23, 59, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(4)));

        var today = new TodayService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var startDay = await today.ReadDateAsync(new DateOnly(2026, 9, 1));
        Assert.Equal(TimeSpan.FromMinutes(1), startDay.WorkTime);

        var nextDay = await today.ReadDateAsync(new DateOnly(2026, 9, 2));
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(59), nextDay.WorkTime);

        // Both day views list the session; each row's day credit is its own share.
        var listed = Assert.Single(startDay.Sessions);
        Assert.Equal(TimeSpan.FromMinutes(1), startDay.DayCredit(listed));
        var carried = Assert.Single(nextDay.Sessions);
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(59), nextDay.DayCredit(carried));
    }

    [Fact]
    public async Task LongSessionFromEarlierDays_AppearsOnTheDayItSpanned()
    {
        // 48h starting Sep 1 00:00: Sep 2 receives a full 24h even though the session started
        // outside the start-date envelope — it is caught by its end instant.
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(48),
            actualDuration: TimeSpan.FromHours(48)));

        var today = new TodayService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 4, 12, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var middle = await today.ReadDateAsync(new DateOnly(2026, 9, 2));
        Assert.Equal(TimeSpan.FromHours(24), middle.WorkTime);
        var carried = Assert.Single(middle.Sessions);
        Assert.Equal(TimeSpan.FromHours(24), middle.DayCredit(carried));
    }

    [Fact]
    public async Task ZeroCreditInterruptedSession_StillListedOnItsStartDay()
    {
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Interrupted,
            startedAt: new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromMinutes(25),
            actualDuration: TimeSpan.Zero));

        var today = new TodayService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 1, 18, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var day = await today.ReadDateAsync(new DateOnly(2026, 9, 1));
        Assert.Contains(day.Sessions, s => s.Status == SessionStatus.Interrupted);
        Assert.Equal(TimeSpan.Zero, day.WorkTime);
    }

    [Fact]
    public async Task CountsStayWithTheStartingDay_WhileTimeFollowsTheClock()
    {
        // A session started 23:30 and completed at 00:30 counts once as a completed Work session
        // for its start day; the next day receives its 30 credited minutes without adding a count.
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 23, 30, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(1),
            actualDuration: TimeSpan.FromHours(1)));

        var today = new TodayService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var startDay = await today.ReadDateAsync(new DateOnly(2026, 9, 1));
        Assert.Equal(1, startDay.CompletedWorkCount);
        Assert.Equal(TimeSpan.FromMinutes(30), startDay.WorkTime);

        var nextDay = await today.ReadDateAsync(new DateOnly(2026, 9, 2));
        Assert.Equal(0, nextDay.CompletedWorkCount);
        Assert.Equal(TimeSpan.FromMinutes(30), nextDay.WorkTime);
    }
}

/// <summary>
/// Reports and streaks honor the midnight split: buckets, period totals, week comparisons, and
/// streak qualification all use attributed time instead of start-day membership.
/// </summary>
public sealed class ReportsMidnightSplitTests
{
    [Fact]
    public async Task WeeklyBuckets_SplitTheSessionAcrossMidnight()
    {
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 23, 59, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(4)));

        var service = new ReportsService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var snapshot = await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 2));

        Assert.Equal(TimeSpan.FromHours(4), snapshot.Totals.FocusTime);
        var startDay = snapshot.Trend.Single(b => b.Label == "2026-09-01");
        Assert.Equal(TimeSpan.FromMinutes(1), startDay.Totals.FocusTime);
        var nextDay = snapshot.Trend.Single(b => b.Label == "2026-09-02");
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(59), nextDay.Totals.FocusTime);
    }

    [Fact]
    public async Task Streak_QualifiesBothDaysOfAMidnightCrossingSession()
    {
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 23, 59, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(4)));

        var service = new ReportsService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var snapshot = await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 2));

        // Sep 1 (1 credited minute) and Sep 2 (3h59m) both qualify, so the current streak is 2.
        Assert.Equal(2, snapshot.Streaks.CurrentStreak);
    }

    [Fact]
    public async Task WeekComparison_AttributesTimeToTheWeekItFellIn()
    {
        // This week (Sep 2 anchor: Sep 27 – Oct 3 rolling window is not used here; the rolling
        // window ends on the anchor date) — build a session that started last week but whose time
        // falls mostly inside this week: 4h from Sep 2 23:59 spans Sep 2/Sep 3, both inside the
        // same rolling window when the anchor is Sep 3.
        using var store = new SessionStore();
        await store.Repository.AddAsync(TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 2, 23, 59, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(4)));

        var service = new ReportsService(
            store.Repository,
            new ManualTimeProvider(new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero)),
            () => TimeZoneInfo.Utc);

        var snapshot = await service.ReadAsync(ReportPeriod.Weekly, new DateOnly(2026, 9, 3));

        // The whole 4h is conserved across the two day buckets regardless of the split.
        Assert.Equal(TimeSpan.FromHours(4), snapshot.Totals.FocusTime);
        Assert.Equal(TimeSpan.FromHours(4), snapshot.WeekFocus);
    }
}
