using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Tests.Sessions;
using FocusKey.Foundation.Today;

namespace FocusKey.Foundation.Tests.Today;

public sealed class DailyNavigationTests
{
    [Theory]
    [InlineData(-14)]
    [InlineData(0)]
    [InlineData(14)]
    public async Task EarliestDateHasSafeQueryEnvelopeAndNavigationBoundary(int offset)
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var zone = TimeZoneInfo.CreateCustomTimeZone("boundary", TimeSpan.FromHours(offset), "boundary", "boundary");
        var service = new TodayService(store.Repository, clock, () => zone);
        using var controller = new TodayController(service.ReadAsync, null, (_, _) => throw new NotSupportedException(),
            _ => { }, readDate: service.ReadDateAsync);
        await controller.OpenAsync();
        await controller.SelectDateAsync(DateOnly.MinValue);
        Assert.Null(controller.Error);
        Assert.Equal(DateOnly.MinValue, controller.Snapshot!.Date);
        Assert.Empty(controller.Snapshot.Sessions);
        await controller.MoveDayAsync(-1);
        Assert.Equal(DateOnly.MinValue, controller.Date);
        Assert.Equal(DateTimeOffset.MaxValue, TodayService.NextDay(DateOnly.MaxValue, zone));
    }

    [Fact]
    public async Task HistoricalDatePinsRefreshAndFreshEntryResolvesRealToday()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var service = new TodayService(store.Repository, clock, () => TimeZoneInfo.Utc);
        DateOnly Current() => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        using var controller = new TodayController(service.ReadAsync, null,
            (_, _) => throw new NotSupportedException(), _ => { }, readDate: service.ReadDateAsync, currentDate: Current);
        await controller.OpenAsync();
        Assert.Equal(Current(), controller.Snapshot!.Date);
        await controller.MoveDayAsync(-1);
        Assert.Equal(Current().AddDays(-1), controller.Snapshot!.Date);
        clock.Advance(TimeSpan.FromDays(1));
        await controller.RefreshAsync();
        Assert.Equal(Current().AddDays(-2), controller.Snapshot!.Date);
        await controller.ReturnToTodayAsync();
        Assert.Equal(Current(), controller.Snapshot!.Date);
        Assert.False(controller.CanGoNext);
        await controller.MoveDayAsync(1);
        Assert.Equal(Current(), controller.Snapshot!.Date);
        await controller.MoveDayAsync(-1);
        await controller.NavigateAsync(MainPage.Reports);
        await controller.NavigateAsync(MainPage.Today);
        Assert.Equal(Current(), controller.Snapshot!.Date);
        await controller.MoveDayAsync(-1);
        controller.Hide();
        await controller.OpenAsync();
        Assert.Equal(Current(), controller.Snapshot!.Date);
        clock.Advance(TimeSpan.FromDays(1));
        await controller.RefreshAsync();
        Assert.Equal(Current(), controller.Snapshot!.Date);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-7)]
    public async Task HistoricalTimelineAttributesPartialTimeToEachSpannedDay(int offset)
    {
        using var store = new SessionStore();
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(offset), "test", "test");
        var midnight = new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.FromHours(offset));
        // 15 minutes from 23:50: 10 credited minutes on Oct 14, 5 on Oct 15 (midnight split).
        var interrupted = TestSessions.Finished(SessionStatus.Interrupted,
            startedAt: midnight.AddMinutes(-10), actualDuration: TimeSpan.FromMinutes(15));
        var active = TestSessions.Running(startedAt: midnight.AddHours(1));
        await store.Repository.AddAsync(interrupted);
        await store.Repository.AddAsync(active);
        var clock = new ManualTimeProvider(midnight.AddHours(2));
        var service = new TodayService(store.Repository, clock, () => zone);
        var yesterday = await service.ReadDateAsync(new DateOnly(2026, 10, 14));
        Assert.Equal(interrupted, Assert.Single(yesterday.Sessions));
        Assert.Equal(TimeSpan.FromMinutes(10), yesterday.WorkTime);
        Assert.Equal(0, yesterday.CompletedWorkCount);
        Assert.Null(yesterday.Active);
        var today = await service.ReadAsync();
        Assert.Equal(active, today.Active);
        // Today lists the carried-over share of the interrupted session plus the active one.
        Assert.Equal(new[] { interrupted.Id, active.Id }, today.Sessions.Select(s => s.Id));
        Assert.Equal(TimeSpan.FromMinutes(5), today.WorkTime);
        Assert.Equal(today.Date, (await service.ReadDateAsync(today.Date.AddDays(4))).Date);
        Assert.Empty((await service.ReadDateAsync(today.Date.AddDays(-20))).Sessions);
    }

    [Fact]
    public async Task LateHistoricalReadCannotReplaceNewerDay()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var service = new TodayService(store.Repository, clock, () => TimeZoneInfo.Utc);
        var pending = new TaskCompletionSource<TodaySnapshot>();
        DateOnly today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        using var controller = new TodayController(service.ReadAsync, null, (_, _) => throw new NotSupportedException(),
            _ => { }, readDate: (_, _) => pending.Task, currentDate: () => today);
        await controller.OpenAsync();
        var previous = controller.MoveDayAsync(-1);
        await controller.ReturnToTodayAsync();
        pending.SetResult(await service.ReadDateAsync(today.AddDays(-1)));
        await previous;
        Assert.Equal(today, controller.Snapshot!.Date);
    }
}
