using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Tests.Sessions;
using FocusKey.Foundation.Today;

namespace FocusKey.Foundation.Tests.Today;

public sealed class TodayPreparedDurationTests
{
    [Theory]
    [InlineData(SessionType.Work)]
    [InlineData(SessionType.Break)]
    public async Task CardAdjustmentIsTemporaryAndStartsChosenType(SessionType type)
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var service = new TodayService(store.Repository, clock, () => TimeZoneInfo.Utc);
        using var controller = new TodayController(service.ReadAsync, engine.StartAsync, engine.StopAsync,
            _ => { }, readDate: service.ReadDateAsync, currentDate: () => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime),
            startDuration: engine.StartAsync);
        await controller.OpenAsync();
        Assert.True(controller.AdjustPreparedDuration(type, 1));
        Assert.True(controller.AdjustPreparedDuration(type, 1));
        var target = SessionDurations.Default.For(type) + TimeSpan.FromMinutes(10);
        await controller.RefreshAsync();
        Assert.Equal(target, controller.Durations.For(type));
        Assert.Equal(SessionDurations.Default, await engine.GetDurationsAsync());
        await controller.StartAsync(type);
        var started = (await engine.GetActiveAsync())!;
        Assert.Equal(type, started.Type);
        Assert.Equal(target, started.PlannedDuration);
        Assert.False(controller.AdjustPreparedDuration(type, 1));
        Assert.Equal(target, (await engine.GetActiveAsync())!.PlannedDuration);
        await engine.PauseAsync();
        await controller.RefreshAsync();
        Assert.False(controller.AdjustPreparedDuration(type, -1));
        await engine.StopAsync();
        await controller.RefreshAsync();
        Assert.Equal(SessionDurations.Default, controller.Durations);
        Assert.True(controller.AdjustPreparedDuration(type, 1));
        controller.Hide();
        await controller.OpenAsync();
        Assert.Equal(SessionDurations.Default, controller.Durations);
    }

    [Fact]
    public async Task HistoricalDaysAndFreshNavigationCannotReuseTemporarySelection()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var service = new TodayService(store.Repository, clock, () => TimeZoneInfo.Utc);
        using var controller = new TodayController(service.ReadAsync, engine.StartAsync, engine.StopAsync,
            _ => { }, readDate: service.ReadDateAsync, currentDate: () => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime),
            startDuration: engine.StartAsync);
        await controller.OpenAsync();
        Assert.True(controller.AdjustPreparedDuration(SessionType.Work, 1));
        await controller.NavigateAsync(MainPage.Settings);
        await controller.NavigateAsync(MainPage.Today);
        Assert.Equal(SessionDurations.Default, controller.Durations);
        await controller.MoveDayAsync(-1);
        Assert.False(controller.AdjustPreparedDuration(SessionType.Work, 1));
        await controller.StartAsync(SessionType.Work);
        Assert.Null(await engine.GetActiveAsync());
        await controller.ReturnToTodayAsync();
        Assert.False(controller.AdjustPreparedDuration(SessionType.Break, -1) &&
            controller.AdjustPreparedDuration(SessionType.Break, -1));
        Assert.Equal(TimeSpan.FromMinutes(5), controller.Durations.Break);
    }
}
