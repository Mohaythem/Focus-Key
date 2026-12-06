using FocusKey.Foundation.Sessions;

namespace FocusKey.Foundation.Tests.Sessions;

public sealed class SessionAdjustmentTests
{
    [Theory]
    [InlineData(SessionType.Work)]
    [InlineData(SessionType.Break)]
    public async Task TemporaryAndRunningAdjustmentsKeepIdentityAndDefaults(SessionType type)
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var session = await engine.StartAsync(type, TimeSpan.FromMinutes(40));
        clock.Advance(TimeSpan.FromMinutes(3));
        var before = (await engine.GetActiveAsync())!;
        Assert.True(await engine.AdjustDurationAsync(session.Id, 1));
        var after = (await engine.GetActiveAsync())!;
        Assert.Equal(before.Elapsed, after.Elapsed);
        Assert.Equal(before.StartedAt, after.StartedAt);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.PlannedEndAt.AddMinutes(5), after.PlannedEndAt);
        Assert.Equal(SessionDurations.Default, await engine.GetDurationsAsync());
        Assert.Equal(TimeSpan.FromMinutes(45), (await store.ReopenRepository().GetAsync(session.Id))!.PlannedDuration);
        Assert.True(await engine.AdjustDurationAsync(session.Id, -1));
        Assert.Equal(TimeSpan.FromMinutes(40), (await engine.GetActiveAsync())!.PlannedDuration);
        Assert.Equal(1L, store.ScalarRaw<long>("SELECT count(*) FROM sessions;"));
    }

    [Fact]
    public async Task RapidAdjustmentsSerializeAndCheckpointRecoveryKeepsChangedPlan()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var session = await engine.StartAsync(SessionType.Work);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => engine.AdjustDurationAsync(session.Id, 1)));
        Assert.All(results, Assert.True);
        Assert.Equal(TimeSpan.FromMinutes(130), (await engine.GetActiveAsync())!.PlannedDuration);
        clock.Advance(TimeSpan.FromMinutes(2));
        await engine.CheckpointAsync();
        clock.Advance(TimeSpan.FromHours(3));
        var recovered = await new SessionRecovery(store.ReopenRepository(), clock).RecoverStartupAsync();
        Assert.Equal(SessionRecoveryKind.Interrupted, recovered.Kind);
        Assert.Equal(TimeSpan.FromMinutes(2), recovered.Session!.EffectiveDuration);
        Assert.Equal(TimeSpan.FromMinutes(130), recovered.Session.PlannedDuration);
    }

    [Fact]
    public async Task InvalidTargetsStaleIdentityAndOverdueSessionCannotBeAdjusted()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var session = await engine.StartAsync(SessionType.Work, TimeSpan.FromMinutes(10));
        Assert.False(await engine.AdjustDurationAsync(SessionId.New(), 1));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await engine.AdjustDurationAsync(session.Id, -1));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await engine.AdjustDurationAsync(session.Id, 1));
        Assert.Equal(session, await store.Repository.GetAsync(session.Id));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.AdjustDurationAsync(session.Id, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.StartAsync(SessionType.Break, TimeSpan.Zero));
        Assert.True(SessionDurationAdjustment.IsValid(TimeSpan.FromSeconds(1)));
        Assert.True(SessionDurationAdjustment.IsValid(TimeSpan.FromHours(24)));
        Assert.False(SessionDurationAdjustment.IsValid(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task RepeatedAdjustmentsPersistProgressInsteadOfPostponingCheckpoint()
    {
        using var store = new SessionStore();
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock);
        var started = await engine.StartAsync(SessionType.Work);
        for (int i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(20));
            Assert.True(await engine.AdjustDurationAsync(started.Id, 1));
        }
        var recovered = await new SessionRecovery(store.ReopenRepository(), clock).RecoverStartupAsync();
        Assert.Equal(TimeSpan.FromMinutes(2), recovered.Session!.EffectiveDuration);
        Assert.Equal(TimeSpan.FromMinutes(60), recovered.Session.PlannedDuration);
    }

    [Fact]
    public async Task PausedAdjustmentPreservesElapsedAndPauseAndCompletesOnceAfterContinue()
    {
        using var store = new SessionStore();
        var clock = new CompletionTestTimeProvider(TestSessions.Anchor);
        var sessions = new SessionCoordinator(store.Repository, clock);
        await sessions.InitializeAsync();
        int notified = 0;
        using var completion = new CompletionCoordinator(sessions, _ => { notified++; return Task.CompletedTask; }, _ => { }, clock);
        var session = await completion.StartAsync(SessionType.Work, TimeSpan.FromMinutes(10));
        clock.Set(TestSessions.Anchor.AddMinutes(2));
        await completion.PauseAsync(session.Id);
        Assert.True(await completion.AdjustDurationAsync(session.Id, -1));
        var paused = (await sessions.GetActiveAsync())!;
        Assert.True(paused.IsPaused);
        Assert.Equal(TimeSpan.FromMinutes(2), paused.Elapsed);
        Assert.Equal(TimeSpan.FromMinutes(3), paused.Remaining);
        await completion.ContinueAsync(session.Id);
        // Model the real 30s checkpoint cadence: a fresh leg right before the due evaluation.
        clock.Set(TestSessions.Anchor.AddMinutes(5).AddSeconds(-25));
        await completion.EvaluateAsync();
        clock.Set(TestSessions.Anchor.AddMinutes(5));
        await completion.EvaluateAsync();
        await completion.EvaluateAsync();
        Assert.Equal(1, notified);
    }
}
