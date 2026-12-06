using FocusKey.Foundation.Overlay;
using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Settings;
using FocusKey.Foundation.Shell;
using FocusKey.Foundation.Tests.Sessions;
using FocusKey.Foundation.Today;

namespace FocusKey.Foundation.Tests.Settings;

public sealed class TimerDurationEditingTests
{
    [Theory]
    [InlineData(DurationUnit.Seconds, 1)]
    [InlineData(DurationUnit.Minutes, 60)]
    [InlineData(DurationUnit.Hours, 3600)]
    public async Task SelectedUnitPersistsAcrossRepositoryReopen(DurationUnit unit, int seconds)
    {
        using var store = new SessionStore();
        var service = Settings(store);
        await service.UpdateAppearanceAsync(Appearance.Dark);
        await service.AdjustDurationAsync(SessionType.Work, 1, unit);
        var saved = await Settings(store).LoadAsync();
        Assert.Equal(ApplicationSettings.Default.WorkDuration + TimeSpan.FromSeconds(seconds), saved.WorkDuration);
        Assert.Equal(ApplicationSettings.Default.BreakDuration, saved.BreakDuration);
        Assert.Equal(Appearance.Dark, saved.Appearance);
    }

    [Fact]
    public async Task ConcurrentRelativeEditsDoNotLoseStepsOrOtherSettings()
    {
        using var store = new SessionStore();
        var service = Settings(store);
        var edits = Enumerable.Range(0, 40).Select(i => Task.Run(() =>
            service.AdjustDurationAsync(i % 2 == 0 ? SessionType.Work : SessionType.Break, 1, DurationUnit.Seconds))).ToList();
        await Task.WhenAll(edits.Append(service.UpdateAppearanceAsync(Appearance.Dark)));
        var saved = await service.LoadAsync();
        Assert.Equal(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(20), saved.WorkDuration);
        Assert.Equal(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(20), saved.BreakDuration);
        Assert.Equal(Appearance.Dark, saved.Appearance);
    }

    [Fact]
    public async Task LimitsRejectInvalidStepWithoutChangingSavedDuration()
    {
        using var store = new SessionStore();
        var service = Settings(store);
        await service.UpdateWorkDurationAsync(TimeSpan.FromSeconds(1));
        await service.AdjustDurationAsync(SessionType.Work, -1, DurationUnit.Seconds);
        Assert.Equal(TimeSpan.FromSeconds(1), (await service.LoadAsync()).WorkDuration);
        await service.UpdateWorkDurationAsync(TimeSpan.FromHours(24));
        await service.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Hours);
        Assert.Equal(TimeSpan.FromHours(24), (await service.LoadAsync()).WorkDuration);
        await service.AdjustDurationAsync(SessionType.Work, -1, DurationUnit.Hours);
        Assert.Equal(TimeSpan.FromHours(23), (await service.LoadAsync()).WorkDuration);
    }

    [Fact]
    public async Task TodayQueuesHeldEditsAndStartWaitsForLastSavedValue()
    {
        using var store = new SessionStore();
        var settings = Settings(store);
        var provider = new SettingsSessionDurationProvider(settings);
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock, durationProvider: provider);
        var today = new TodayService(store.Repository, provider, clock, () => TimeZoneInfo.Utc);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var controller = new TodayController(today.ReadAsync, engine.StartAsync, engine.StopAsync,
            ex => throw ex, startDuration: engine.StartAsync, adjustDefaults: async (type, direction, unit, token) =>
            {
                await release.Task;
                var saved = await settings.AdjustDurationAsync(type, direction, unit, token);
                return new(saved.WorkDuration, saved.BreakDuration);
            });
        await controller.OpenAsync();
        var changes = Enumerable.Range(0, 12).Select(_ => controller.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Seconds)).ToArray();
        var start = controller.StartAsync(SessionType.Work);
        Assert.False(start.IsCompleted);
        Assert.Null(await engine.GetActiveAsync());
        release.SetResult();
        await Task.WhenAll(changes.Append(start));
        Assert.Equal(TimeSpan.FromSeconds(1812), (await engine.GetActiveAsync())!.PlannedDuration);
        await controller.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Hours);
        Assert.Equal(TimeSpan.FromSeconds(1812), (await settings.LoadAsync()).WorkDuration);
        await engine.PauseAsync();
        await controller.RefreshAsync();
        await controller.AdjustDurationAsync(SessionType.Work, -1, DurationUnit.Minutes);
        Assert.Equal(TimeSpan.FromSeconds(1812), (await settings.LoadAsync()).WorkDuration);
    }

    [Fact]
    public async Task OverlayEditsPersistAndNotifyOpenSettingsAndToday()
    {
        using var store = new SessionStore();
        var settings = Settings(store);
        var provider = new SettingsSessionDurationProvider(settings);
        var clock = new ManualTimeProvider(TestSessions.Anchor);
        var engine = new SessionEngine(store.Repository, clock, durationProvider: provider);
        var todayService = new TodayService(store.Repository, provider, clock, () => TimeZoneInfo.Utc);
        using var today = new TodayController(todayService.ReadAsync, engine.StartAsync, engine.StopAsync, ex => throw ex);
        await today.OpenAsync();
        var page = new SettingsPageController(settings, () => Task.CompletedTask, ex => throw ex);
        await page.LoadAsync();
        var view = new View();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var overlay = new QuickOverlayController(() => view, engine.GetActiveAsync, engine.GetDurationsAsync,
            engine.StartAsync, engine.StopAsync, startDuration: engine.StartAsync,
            adjustDefaults: async (type, direction, unit, token) =>
            {
                await release.Task;
                var saved = await settings.AdjustDurationAsync(type, direction, unit, token);
                var durations = new SessionDurations(saved.WorkDuration, saved.BreakDuration);
                page.ObserveDurations(durations);
                today.ApplySavedDurations(durations);
                return durations;
            });
        await overlay.HandleActivationAsync(ShellActivationKind.Hotkey);
        overlay.Select(SessionType.Break);
        var changes = Enumerable.Range(0, 8).Select(_ => overlay.AdjustDurationAsync(SessionType.Break, 1, DurationUnit.Minutes)).ToArray();
        var start = overlay.StartAsync();
        Assert.False(start.IsCompleted);
        release.SetResult();
        await Task.WhenAll(changes.Append(start));
        Assert.Equal(TimeSpan.FromMinutes(18), page.Saved!.BreakDuration);
        Assert.Equal(TimeSpan.FromMinutes(18), today.Durations.Break);
        Assert.Equal(TimeSpan.FromMinutes(18), view.State!.Active!.PlannedDuration);
        await overlay.AdjustDurationAsync(SessionType.Break, 1, DurationUnit.Hours);
        Assert.Equal(TimeSpan.FromMinutes(18), (await settings.LoadAsync()).BreakDuration);
        await engine.PauseAsync();
        await overlay.RefreshIfVisibleAsync();
        await overlay.AdjustDurationAsync(SessionType.Break, -1, DurationUnit.Minutes);
        Assert.Equal(TimeSpan.FromMinutes(18), (await settings.LoadAsync()).BreakDuration);
        await engine.StopAsync();
        overlay.Dismiss();
        await overlay.HandleActivationAsync(ShellActivationKind.Hotkey);
        Assert.Equal(TimeSpan.FromMinutes(18), view.State.Durations!.Break);
    }

    [Fact]
    public async Task FailedSaveDoesNotStartSessionWithUnconfirmedDuration()
    {
        using var store = new SessionStore();
        var engine = new SessionEngine(store.Repository, new ManualTimeProvider(TestSessions.Anchor));
        var service = new TodayService(store.Repository);
        var errors = new List<Exception>();
        using var today = new TodayController(service.ReadAsync, engine.StartAsync, engine.StopAsync, errors.Add,
            adjustDefaults: (_, _, _, _) => Task.FromException<SessionDurations>(new IOException("write failed")));
        await today.OpenAsync();
        await today.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Minutes);
        await today.StartAsync(SessionType.Work);
        Assert.Null(await engine.GetActiveAsync());
        Assert.Contains("Could not save", today.Error);
        Assert.Single(errors);
        Assert.Equal(SessionDurations.Default, today.Durations);
        await today.RefreshAsync();
        await today.StartAsync(SessionType.Work);
        Assert.Equal(SessionDurations.Default.Work, (await engine.GetActiveAsync())!.PlannedDuration);
    }

    [Fact]
    public async Task FailedOverlaySaveCanRecoverByReopeningAuthoritativeState()
    {
        using var store = new SessionStore();
        var engine = new SessionEngine(store.Repository, new ManualTimeProvider(TestSessions.Anchor));
        var view = new View();
        using var overlay = new QuickOverlayController(() => view, engine.GetActiveAsync, engine.GetDurationsAsync,
            engine.StartAsync, engine.StopAsync,
            adjustDefaults: (_, _, _, _) => Task.FromException<SessionDurations>(new IOException("write failed")));
        await overlay.HandleActivationAsync(ShellActivationKind.Hotkey);
        await overlay.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Seconds);
        await overlay.StartAsync();
        Assert.Null(await engine.GetActiveAsync());
        overlay.Dismiss();
        await overlay.HandleActivationAsync(ShellActivationKind.Hotkey);
        await overlay.StartAsync();
        Assert.Equal(SessionDurations.Default.Work, (await engine.GetActiveAsync())!.PlannedDuration);
    }

    [Fact]
    public async Task InFlightOverlayReadCannotOverwriteNewSavedDurations()
    {
        var read = new TaskCompletionSource<SessionDurations>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new View();
        using var overlay = new QuickOverlayController(() => view, _ => Task.FromResult<SessionSnapshot?>(null),
            _ => read.Task, (_, _) => throw new NotSupportedException(), (_, _) => throw new NotSupportedException());
        var open = overlay.HandleActivationAsync(ShellActivationKind.Hotkey);
        var saved = new SessionDurations(TimeSpan.FromHours(2), TimeSpan.FromSeconds(15));
        overlay.ApplySavedDurations(saved);
        read.SetResult(SessionDurations.Default);
        await open;
        Assert.Equal(saved, view.State!.Durations);
    }

    [Fact]
    public async Task InFlightTodayReadCannotOverwriteNewSavedDurations()
    {
        using var store = new SessionStore();
        var service = new TodayService(store.Repository);
        var snapshot = await service.ReadAsync();
        var read = new TaskCompletionSource<TodaySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var today = new TodayController(_ => read.Task, null, (_, _) => throw new NotSupportedException(), ex => throw ex);
        var open = today.OpenAsync();
        today.ApplySavedDurations(new(TimeSpan.FromHours(2), TimeSpan.FromSeconds(15)));
        read.SetResult(snapshot);
        await open;
        Assert.Equal(TimeSpan.FromHours(2), today.Durations.Work);
        Assert.Equal(TimeSpan.FromSeconds(15), today.Snapshot!.Durations.Break);
    }

    private static SettingsService Settings(SessionStore store) => new(new SqliteSettingsRepository(store.Connections));

    [Fact]
    public async Task HidingClosesInputButFlushStillSavesAllAcceptedRepeats()
    {
        using var store = new SessionStore();
        var settings = Settings(store);
        var service = new TodayService(store.Repository);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var today = new TodayController(service.ReadAsync, null, (_, _) => throw new NotSupportedException(), ex => throw ex,
            adjustDefaults: async (type, direction, unit, token) =>
            {
                await release.Task;
                var saved = await settings.AdjustDurationAsync(type, direction, unit, token);
                return new(saved.WorkDuration, saved.BreakDuration);
            });
        await today.OpenAsync();
        var first = today.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Seconds);
        var second = today.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Seconds);
        today.Hide();
        var flush = today.FlushDurationChangesAsync();
        await today.AdjustDurationAsync(SessionType.Work, 1, DurationUnit.Hours);
        Assert.False(flush.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second, flush);
        Assert.Equal(TimeSpan.FromSeconds(1802), (await settings.LoadAsync()).WorkDuration);
    }

    private sealed class View : IQuickOverlayView
    {
        public QuickOverlayState? State;
#pragma warning disable CS0067
        public event Action<SessionType>? SelectionRequested;
        public event Action? StartRequested, PauseRequested, StartNewRequested, StopRequested, DismissRequested;
#pragma warning restore CS0067
        public void Render(QuickOverlayState state) => State = state;
        public void ShowAndFocus() { }
        public void Hide() { }
        public void Dispose() { }
    }
}
