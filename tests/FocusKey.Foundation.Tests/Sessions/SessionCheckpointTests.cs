using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Today;

namespace FocusKey.Foundation.Tests.Sessions;

public sealed class SessionCheckpointTests
{
    [Fact]
    public async Task RecoveryDoesNotRewriteCompletedOrStoppedHistory()
    {
        using var store = new SessionStore();
        var completed = TestSessions.Finished(SessionStatus.Completed, startedAt: TestSessions.Anchor.AddDays(-2));
        var stopped = TestSessions.Finished(SessionStatus.Stopped, startedAt: TestSessions.Anchor.AddDays(-1),
            actualDuration: TimeSpan.FromMinutes(3));
        await store.Repository.AddAsync(completed);
        await store.Repository.AddAsync(stopped);
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        await engine.StartAsync(SessionType.Work);
        clock.Advance(TimeSpan.FromSeconds(30));
        await engine.CheckpointAsync();
        clock.Advance(TimeSpan.FromDays(1));
        await new SessionRecovery(store.ReopenRepository(), clock).RecoverStartupAsync();
        Assert.Equal(completed, await store.Repository.GetAsync(completed.Id));
        Assert.Equal(stopped, await store.Repository.GetAsync(stopped.Id));
    }

    [Fact]
    public async Task FailedCheckpointLeavesSavedRowUnchangedAndRetriesSafely()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var repository = new LifecycleTestRepository(store.Repository);
        var engine = new SessionEngine(repository, clock);
        var started = await engine.StartAsync(SessionType.Work);
        clock.Advance(TimeSpan.FromSeconds(30));
        repository.FailWrites = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.CheckpointAsync());
        Assert.Equal(started, await store.Repository.GetAsync(started.Id));
        repository.FailWrites = false;
        Assert.True(await engine.CheckpointAsync());
        Assert.Equal(TimeSpan.FromSeconds(30), (await store.Repository.GetAsync(started.Id))!.AccumulatedActiveDuration);
    }

    [Theory]
    [InlineData(SessionType.Work, 20)]
    [InlineData(SessionType.Break, 4)]
    [InlineData(SessionType.Work, 60)]
    [InlineData(SessionType.Break, 60)]
    public async Task RestartCreditsOnlyCheckpointAndKeepsHistory(SessionType type, int restartMinutes)
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var started = await engine.StartAsync(type);
        Assert.Equal(started, await store.ReopenRepository().GetAsync(started.Id));
        clock.Advance(TimeSpan.FromSeconds(90.75));
        Assert.True(await engine.CheckpointAsync());
        var saved = (await store.ReopenRepository().GetAsync(started.Id))!;
        Assert.Equal(started.PlannedEndAt, saved.PlannedEndAt);
        Assert.Equal(TimeSpan.FromSeconds(90), saved.AccumulatedActiveDuration);
        clock.Set(started.StartedAt.AddMinutes(restartMinutes));
        var restarted = new SessionCoordinator(store.ReopenRepository(), clock);
        var recovery = await restarted.InitializeAsync();
        Assert.Equal(SessionRecoveryKind.Interrupted, recovery.Kind);
        Assert.Equal(saved.ResumedAt, recovery.Session!.EndedAt);
        Assert.Equal(TimeSpan.FromSeconds(90), recovery.Session.EffectiveDuration);
        for (int i = 0; i < 3; i++)
            Assert.Equal(SessionRecoveryKind.NoActiveSession,
                (await new SessionRecovery(store.ReopenRepository(), clock).RecoverStartupAsync()).Kind);
        Assert.Equal(1L, store.ScalarRaw<long>("SELECT count(*) FROM sessions;"));
        Assert.Equal("ok", store.ScalarRaw<string>("PRAGMA integrity_check;"));
        var day = await new TodayService(store.ReopenRepository(), clock, () => TimeZoneInfo.Utc).ReadAsync();
        Assert.Equal(SessionStatus.Interrupted, Assert.Single(day.Sessions).Status);
    }

    [Fact]
    public async Task CheckpointsPreserveFractionsDeadlinePauseAndClockRollback()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor.AddMilliseconds(137));
        var engine = new SessionEngine(store.Repository, clock);
        var started = await engine.StartAsync(SessionType.Work);
        for (int i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30.75));
            Assert.True(await engine.CheckpointAsync());
            Assert.Equal(started.PlannedEndAt, (await store.Repository.GetActiveAsync())!.PlannedEndAt);
        }
        var beforeRollback = (await engine.GetActiveAsync())!;
        clock.Set(started.StartedAt.AddMinutes(-1));
        Assert.False(await engine.CheckpointAsync());
        clock.Set(beforeRollback.ObservedAt);
        await engine.PauseAsync();
        Assert.False(await engine.CheckpointAsync());
        clock.Advance(TimeSpan.FromHours(2));
        await engine.ContinueAsync();
        clock.Advance(TimeSpan.FromSeconds(30));
        await engine.CheckpointAsync();
        var recovery = await new SessionRecovery(store.ReopenRepository(), clock).RecoverStartupAsync();
        Assert.Equal(TimeSpan.FromSeconds(183), recovery.Session!.EffectiveDuration);
    }

    [Fact]
    public async Task SchedulerCheckpointsAndRemainsSilentAfterRecovery()
    {
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        int notifications = 0;
        using (var completion = new CompletionCoordinator(sessions,
            _ => { notifications++; return Task.CompletedTask; }, _ => { }, clock))
        {
            await completion.StartAsync(SessionType.Work);
            Assert.Equal(TimeSpan.FromSeconds(30), clock.Timer.LastDueTime);
            clock.Set(TestSessions.Anchor.AddSeconds(30));
            await completion.EvaluateAsync();
        }
        var restarted = new SessionCoordinator(store.ReopenRepository(), clock);
        await restarted.InitializeAsync();
        using var next = new CompletionCoordinator(restarted,
            _ => { notifications++; return Task.CompletedTask; }, _ => { }, clock);
        await next.EvaluateAsync();
        Assert.Equal(0, notifications);
        Assert.Equal(TimeSpan.FromSeconds(30),
            (await store.Repository.GetStartedBetweenAsync(TestSessions.Anchor, TestSessions.Anchor.AddDays(1)))[0].EffectiveDuration);
    }
}
