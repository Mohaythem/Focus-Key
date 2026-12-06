using FocusKey.Foundation.Sessions;

namespace FocusKey.Foundation.Tests.Sessions;

/// <summary>
/// Resume-path sleep accounting (fix #5, repeal of "live process completes at planned end,
/// including sleep"): a resume with a still-Running overdue session records Interrupted at the
/// last durable checkpoint — sleep is never credited.
/// </summary>
public sealed class ResumeInterruptTests
{
    [Fact]
    public async Task ResumeAfterDue_RecordsInterruptedAtCheckpointWithoutNotifying()
    {
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        int notifications = 0;
        using var coordinator = new CompletionCoordinator(sessions, _ => { notifications++; return Task.CompletedTask; }, _ => { }, clock);

        SessionRecord started = await coordinator.StartAsync(SessionType.Work, TimeSpan.FromMinutes(30));

        // Awake for one checkpoint (35 seconds), then the machine sleeps past the planned end.
        clock.Set(started.ResumedAt.AddSeconds(35));
        await coordinator.EvaluateAsync();
        Assert.Equal(TimeSpan.FromSeconds(35), (await store.Repository.GetAsync(started.Id))!.AccumulatedActiveDuration);

        clock.Set(started.PlannedEndAt.AddHours(2)); // wake two hours after the planned end
        bool interrupted = await coordinator.InterruptOverdueAfterResumeAsync();

        Assert.True(interrupted);
        Assert.Equal(0, notifications);
        var row = await store.Repository.GetAsync(started.Id)!;
        Assert.Equal(SessionStatus.Interrupted, row.Status);
        Assert.Equal(TimeSpan.FromSeconds(35), row.EffectiveDuration);
        Assert.Equal(started.ResumedAt.AddSeconds(35), row.EndedAt); // cut at the durable checkpoint, sleep excluded

        // A second resume finds nothing overdue-running: idempotent.
        Assert.False(await coordinator.InterruptOverdueAfterResumeAsync());
        Assert.Equal(SessionStatus.Interrupted, (await store.Repository.GetAsync(started.Id))!.Status);
    }

    [Fact]
    public async Task ResumeBeforeDue_KeepsRunningAndCompletesNormallyAtTheEnd()
    {
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        int notifications = 0;
        using var coordinator = new CompletionCoordinator(sessions, _ => { notifications++; return Task.CompletedTask; }, _ => { }, clock);

        SessionRecord started = await coordinator.StartAsync(SessionType.Work, TimeSpan.FromMinutes(30));
        clock.Set(started.ResumedAt.AddMinutes(10)); // wake well before the planned end

        Assert.False(await coordinator.InterruptOverdueAfterResumeAsync());

        var running = await store.Repository.GetAsync(started.Id)!;
        Assert.Equal(SessionStatus.Running, running.Status);

        // The machine stays awake: checkpoints continue every 30 seconds until the planned end.
        for (var instant = started.ResumedAt.AddSeconds(30); instant < started.PlannedEndAt; instant = instant.AddSeconds(30))
        {
            clock.Set(instant);
            await coordinator.EvaluateAsync();
        }

        clock.Set(started.PlannedEndAt);
        await coordinator.EvaluateAsync();

        Assert.Equal(SessionStatus.Completed, (await store.Repository.GetAsync(started.Id))!.Status);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task ResumeWithPausedSession_DoesNotInterrupt()
    {
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        using var coordinator = new CompletionCoordinator(sessions, _ => Task.CompletedTask, _ => { }, clock);

        SessionRecord started = await coordinator.StartAsync(SessionType.Work, TimeSpan.FromMinutes(30));
        await coordinator.PauseAsync(started.Id);
        clock.Set(started.PlannedEndAt.AddHours(3)); // wake long after the planned end

        Assert.False(await coordinator.InterruptOverdueAfterResumeAsync());

        var row = await store.Repository.GetAsync(started.Id)!;
        Assert.Equal(SessionStatus.Paused, row.Status);
    }

    [Fact]
    public async Task TimerWinsTheWakeRace_OverdueRunningWithStaleCheckpoint_IsInterruptedNotCompleted()
    {
        // The OS timer due during sleep fires on wake and can beat the resume broadcast: the
        // freshness rule inside EvaluateAsync must interrupt instead of crediting the sleep.
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        int notifications = 0;
        using var coordinator = new CompletionCoordinator(sessions, _ => { notifications++; return Task.CompletedTask; }, _ => { }, clock);

        SessionRecord started = await coordinator.StartAsync(SessionType.Work, TimeSpan.FromMinutes(30));
        clock.Set(started.ResumedAt.AddSeconds(35));
        await coordinator.EvaluateAsync(); // checkpoint: accumulated 35 seconds

        clock.Set(started.PlannedEndAt.AddHours(2)); // wake: the due timer fires on the stale session
        await coordinator.EvaluateAsync();

        var row = await store.Repository.GetAsync(started.Id)!;
        Assert.Equal(SessionStatus.Interrupted, row.Status);
        Assert.Equal(TimeSpan.FromSeconds(35), row.EffectiveDuration);
        Assert.Equal(0, notifications);
    }

    [Fact]
    public async Task MarkedClockJump_KeepsTheClockChangeCompletionPolicy()
    {
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        int notifications = 0;
        using var coordinator = new CompletionCoordinator(sessions, _ => { notifications++; return Task.CompletedTask; }, _ => { }, clock);

        SessionRecord started = await coordinator.StartAsync(SessionType.Work, TimeSpan.FromMinutes(30));
        clock.Set(started.ResumedAt.AddSeconds(10));
        coordinator.MarkClockChange(); // WM_TIMECHANGE observed before the due evaluation
        clock.Set(started.PlannedEndAt.AddHours(5)); // the user jumped the clock forward
        await coordinator.EvaluateAsync();

        var row = await store.Repository.GetAsync(started.Id)!;
        Assert.Equal(SessionStatus.Completed, row.Status);
        Assert.Equal(started.PlannedEndAt, row.EndedAt);
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task InterruptRunningAtCheckpoint_IsIdempotent()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        var session = TestSessions.Running(startedAt: TestSessions.Anchor, plannedDuration: TimeSpan.FromMinutes(30));
        await store.Repository.AddAsync(session);

        clock.Set(TestSessions.Anchor.AddHours(3)); // overdue running row
        var first = await sessions.InterruptRunningAtCheckpointAsync();
        Assert.Equal(SessionRecoveryKind.Interrupted, first.Kind);
        Assert.Equal(SessionStatus.Interrupted, (await store.Repository.GetAsync(session.Id))!.Status);

        var second = await sessions.InterruptRunningAtCheckpointAsync();
        Assert.Equal(SessionRecoveryKind.NoActiveSession, second.Kind);
    }
}
