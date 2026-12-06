using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Shell;

namespace FocusKey.Foundation.Overlay;

/// <summary>
/// UI-thread presentation state only. Reads and starts delegate to the existing session
/// coordinator; no session rules, timing, completion or mutable session authority live here.
/// </summary>
public sealed class QuickOverlayController : IDisposable
{
    private readonly Func<IQuickOverlayView> _createView;
    private readonly Func<CancellationToken, Task<SessionSnapshot?>> _getActive;
    private readonly Func<CancellationToken, Task<SessionDurations>> _getDurations;
    private readonly Func<SessionType, CancellationToken, Task<SessionRecord>> _start;
    private readonly Func<SessionId, CancellationToken, Task<SessionOutcome>> _stop;
    private readonly Func<SessionId, CancellationToken, Task<SessionOutcome>>? _pause;
    private readonly Func<SessionId, CancellationToken, Task<SessionOutcome>>? _continue;
    private readonly Func<SessionType, TimeSpan, CancellationToken, Task<SessionRecord>>? _startDuration;
    private SessionDurations? _preparedDurations;
    private int _durationVersion;
    private Task _durationUpdates = Task.CompletedTask;
    private bool _durationSaveFailed;
    private readonly Func<SessionType, int, DurationUnit, CancellationToken, Task<SessionDurations>>? _adjustDefaults;
    private IQuickOverlayView? _view;
    private bool _visible;
    private bool _starting;
    private bool _disposed;
    private int _observation;
    private QuickOverlayState _state = new(SessionType.Work, false, false, null);

    public QuickOverlayController(Func<IQuickOverlayView> createView,
        Func<CancellationToken, Task<SessionSnapshot?>> getActive,
        Func<CancellationToken, Task<SessionDurations>> getDurations,
        Func<SessionType, CancellationToken, Task<SessionRecord>> start,
        Func<SessionId, CancellationToken, Task<SessionOutcome>> stop,
        Func<SessionId, CancellationToken, Task<SessionOutcome>>? pause = null,
        Func<SessionId, CancellationToken, Task<SessionOutcome>>? @continue = null,
        Func<SessionType, TimeSpan, CancellationToken, Task<SessionRecord>>? startDuration = null,
        Func<SessionType, int, DurationUnit, CancellationToken, Task<SessionDurations>>? adjustDefaults = null)
    {
        ArgumentNullException.ThrowIfNull(createView);
        ArgumentNullException.ThrowIfNull(getActive);
        ArgumentNullException.ThrowIfNull(getDurations);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(stop);
        _createView = createView;
        _getActive = getActive;
        _getDurations = getDurations;
        _start = start;
        _stop = stop;
        _pause = pause;
        _continue = @continue;
        _startDuration = startDuration;
        _adjustDefaults = adjustDefaults;
    }

    public event Action<Exception>? ErrorOccurred;

    public async Task HandleActivationAsync(ShellActivationKind kind)
    {
        if (_disposed || (kind != ShellActivationKind.Hotkey && kind != ShellActivationKind.MiniTimer)) return;
        if (_view is null)
        {
            _view = _createView();
            _view.SelectionRequested += Select;
            _view.StartRequested += OnStartRequested;
            _view.PauseRequested += OnPauseRequested;
            _view.StartNewRequested += OnStartNewRequested;
            _view.StopRequested += OnStopRequested;
            _view.DismissRequested += Dismiss;
            if (_view is IQuickOverlayDurationView durationView)
                durationView.DurationAdjustmentRequested += OnDurationAdjustmentRequested;
        }
        if (_visible || _starting)
        {
            _visible = true;
            _view.ShowAndFocus();
            if (!_starting && !_state.IsBusy) await RefreshIfVisibleAsync();
            return;
        }

        _visible = true;
        _preparedDurations = null;
        int observation = ++_observation;
        int durationVersion = _durationVersion;
        SetState(_state with { IsBusy = true, CanStart = false, Feedback = null });
        _view.ShowAndFocus();
        try
        {
            (SessionSnapshot? active, SessionDurations durations) = await ReadStateAsync();
            if (!IsCurrent(observation)) return;
            if (durationVersion != _durationVersion && _state.Durations is { } saved) durations = saved;
            _durationSaveFailed = false;
            bool canStart = active is null || active.Status == SessionStatus.Paused;
            SessionType selected = active?.Status == SessionStatus.Paused ? active.Type : SessionType.Work;
            SetState(new(selected, false, canStart, null)
                { Durations = durations, Active = active });
        }
        catch (Exception exception)
        {
            if (IsCurrent(observation))
                SetState(new(SessionType.Work, false, false, "Could not read session state. Close and reopen to retry."));
            ErrorOccurred?.Invoke(exception);
        }
    }

    public void Select(SessionType type)
    {
        if (_disposed || !_visible || _state.IsBusy || !_state.CanStart) return;
        if (type is not (SessionType.Work or SessionType.Break)) throw new ArgumentOutOfRangeException(nameof(type));
        SetState(_state with { Selected = type });
    }

    /// <summary>Observe authoritative state without opening a hidden view.</summary>
    public async Task RefreshIfVisibleAsync()
    {
        if (_disposed || !_visible || _starting) return;
        int observation = ++_observation;
        int durationVersion = _durationVersion;
        try
        {
            (SessionSnapshot? active, SessionDurations durations) = await ReadStateAsync();
            if (durationVersion != _durationVersion && _state.Durations is { } saved) durations = saved;
            if (IsCurrent(observation) && !_starting)
            {
                SessionType selected = active is not null ? active.Type : _state.Selected;
                bool canStart = active is null || active.Status == SessionStatus.Paused;
                if (_state.Active is not null && active is null) _preparedDurations = null;
                SetState(new(selected, false, canStart, null)
                    { Durations = active is null ? _preparedDurations ?? durations : durations, Active = active });
            }
        }
        catch (Exception exception)
        {
            if (IsCurrent(observation))
                SetState(new(_state.Selected, false, false, "Could not read session state. Close and reopen to retry."));
            ErrorOccurred?.Invoke(exception);
        }
    }

    public async Task PauseAsync()
    {
        if (_disposed || !_visible || _starting || _state.IsBusy || _state.Active is not { Status: SessionStatus.Running } active || _pause is null) return;
        _starting = true; ++_observation; bool reconcile = true;
        SetState(_state with { IsBusy = true, Feedback = null });
        try { await _pause(active.Id, CancellationToken.None); }
        catch (Exception ex) { reconcile = false; if (!_disposed) SetState(_state with { IsBusy = false, Feedback = "Could not pause the session. Please try again." }); ErrorOccurred?.Invoke(ex); }
        finally { _starting = false; }
        if (reconcile) await RefreshIfVisibleAsync();
    }

    public async Task StartAsync()
    {
        if (_disposed || !_visible || _starting || _state.IsBusy) return;

        if (_state.Active is { Status: SessionStatus.Paused } paused)
        {
            if (_continue is not null)
            {
                _starting = true; ++_observation; bool reconcile = true;
                SetState(_state with { IsBusy = true, CanStart = false, Feedback = null });
                try { await _continue(paused.Id, CancellationToken.None); }
                catch (Exception ex) { reconcile = false; if (!_disposed) SetState(new(_state.Selected, false, true, "Could not continue the session. Please try again.")); ErrorOccurred?.Invoke(ex); }
                finally { _starting = false; }
                if (reconcile) await RefreshIfVisibleAsync();
                return;
            }
        }

        if (!_state.CanStart) return;
        _starting = true;
        ++_observation;
        bool reconcileNormal = true;
        SessionType selected = _state.Selected;
        SetState(_state with { IsBusy = true, CanStart = false, Feedback = null });
        try
        {
            // An accepted Start is not cancelled by Escape: a committed write must stay successful.
            await _durationUpdates;
            if (_durationSaveFailed) throw new InvalidOperationException("The duration was not saved. Reopen the timer and try again.");
            if (_startDuration is not null && _preparedDurations is { } durations)
                await _startDuration(selected, durations.For(selected), CancellationToken.None);
            else
                await _start(selected, CancellationToken.None);
        }
        catch (ActiveSessionAlreadyExistsException)
        {
            // A different request may have won; display the actual persisted session.
        }
        catch (Exception exception)
        {
            reconcileNormal = false;
            if (!_disposed) SetState(_state with { Selected = selected, IsBusy = false, CanStart = true,
                Feedback = "Could not start the session. Please try again." });
            ErrorOccurred?.Invoke(exception);
        }
        finally { _starting = false; }
        if (reconcileNormal) await RefreshIfVisibleAsync();
    }

    public async Task StopAsync()
    {
        if (_disposed || !_visible || _starting || _state.IsBusy || _state.Active is not { } active) return;
        _starting = true;
        ++_observation;
        bool reconcile = true;
        SetState(_state with { IsBusy = true, Feedback = null });
        try { await _stop(active.Id, CancellationToken.None); }
        catch (Exception exception)
        {
            reconcile = false;
            if (!_disposed) SetState(_state with { IsBusy = false, Feedback = "Could not stop the session. Please try again." });
            ErrorOccurred?.Invoke(exception);
        }
        finally { _starting = false; }
        if (reconcile) await RefreshIfVisibleAsync();
    }

    public async Task StartNewAsync()
    {
        if (_disposed || !_visible || _starting || _state.IsBusy || _state.Active is not { Status: SessionStatus.Paused } paused) return;
        _starting = true;
        ++_observation;
        bool reconcile = true;
        SetState(_state with { IsBusy = true, Feedback = null });
        try { await _stop(paused.Id, CancellationToken.None); }
        catch (Exception exception)
        {
            reconcile = false;
            if (!_disposed) SetState(_state with { IsBusy = false, Feedback = "Could not finalize the paused session. Please try again." });
            ErrorOccurred?.Invoke(exception);
        }
        finally { _starting = false; }
        if (reconcile) await RefreshIfVisibleAsync();
    }

    public void Dismiss()
    {
        if (_disposed) return;
        ++_observation;
        _visible = false;
        _view?.Hide();
    }

    private async void OnStartRequested() => await StartAsync();
    private async void OnPauseRequested() => await PauseAsync();
    private async void OnStartNewRequested() => await StartNewAsync();
    private async void OnStopRequested() => await StopAsync();
    private async void OnDurationAdjustmentRequested(SessionType type, int direction)
    {
        if (_adjustDefaults is not null)
            await AdjustDurationAsync(type, direction, ((IQuickOverlayDurationView)_view!).AdjustmentUnit);
        else await AdjustDurationAsync(type, direction);
    }

    public Task FlushDurationChangesAsync() => _durationUpdates;

    public void ApplySavedDurations(SessionDurations durations)
    {
        if (_disposed) return;
        _preparedDurations = null;
        ++_durationVersion;
        SetState(_state with { Durations = durations });
    }

    public Task AdjustDurationAsync(SessionType type, int direction, DurationUnit unit)
    {
        SessionDurationAdjustment.ValidateDirection(direction);
        _ = SessionDurationAdjustment.StepFor(unit);
        if (type is not (SessionType.Work or SessionType.Break)) throw new ArgumentOutOfRangeException(nameof(type));
        if (_disposed || !_visible || _starting || _state.IsBusy || !_state.CanStart || _state.Active is not null ||
            _adjustDefaults is null || _state.Durations is null) return Task.CompletedTask;
        return _durationUpdates = SaveDurationAfterAsync(_durationUpdates, type, direction, unit);
    }

    private async Task SaveDurationAfterAsync(Task previous, SessionType type, int direction, DurationUnit unit)
    {
        await previous;
        try
        {
            ApplySavedDurations(await _adjustDefaults!(type, direction, unit, CancellationToken.None));
            _durationSaveFailed = false;
            if (!_disposed) SetState(_state with { Feedback = null });
        }
        catch (Exception exception)
        {
            _durationSaveFailed = true;
            if (!_disposed) SetState(_state with { Feedback = "Could not save the duration. Please try again." });
            ErrorOccurred?.Invoke(exception);
        }
    }

    public Task AdjustDurationAsync(int direction) => AdjustDurationAsync(_state.Selected, direction);

    public Task AdjustDurationAsync(SessionType type, int direction)
    {
        SessionDurationAdjustment.ValidateDirection(direction);
        if (type is not (SessionType.Work or SessionType.Break)) throw new ArgumentOutOfRangeException(nameof(type));
        if (_disposed || !_visible || _starting || _state.IsBusy || !_state.CanStart || _state.Active is not null ||
            _startDuration is null || _state.Durations is not { } durations) return Task.CompletedTask;
        var target = durations.For(type) + SessionDurationAdjustment.Step * direction;
        if (!SessionDurationAdjustment.IsValid(target)) return Task.CompletedTask;
        _preparedDurations = type == SessionType.Work
            ? new(target, durations.Break) : new(durations.Work, target);
        SetState(_state with { Selected = type, Durations = _preparedDurations, Feedback = null });
        return Task.CompletedTask;
    }
    private async Task<(SessionSnapshot? Active, SessionDurations Durations)> ReadStateAsync()
    {
        Task<SessionSnapshot?> active = _getActive(CancellationToken.None);
        Task<SessionDurations> durations = _getDurations(CancellationToken.None);
        await Task.WhenAll(active, durations);
        return (await active, await durations);
    }

    private bool IsCurrent(int observation) => !_disposed && _visible && observation == _observation;
    private void SetState(QuickOverlayState state)
    {
        _state = state;
        _view?.Render(state);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Dismiss();
        _disposed = true;
        if (_view is null) return;
        _view.SelectionRequested -= Select;
        _view.StartRequested -= OnStartRequested;
        _view.PauseRequested -= OnPauseRequested;
        _view.StartNewRequested -= OnStartNewRequested;
        _view.StopRequested -= OnStopRequested;
        _view.DismissRequested -= Dismiss;
        if (_view is IQuickOverlayDurationView durationView)
            durationView.DurationAdjustmentRequested -= OnDurationAdjustmentRequested;
        _view.Dispose();
    }
}
