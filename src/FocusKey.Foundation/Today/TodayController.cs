using FocusKey.Foundation.Sessions;

namespace FocusKey.Foundation.Today;

public enum MainPage { Today, Reports, Settings }

/// <summary>UI-thread presentation and refresh ordering; no timer or session authority.</summary>
public sealed class TodayController : IDisposable
{
    private readonly Func<CancellationToken, Task<TodaySnapshot>> _read;
    private readonly Func<SessionType, CancellationToken, Task<SessionRecord>>? _start;
    private readonly Func<SessionType, TimeSpan, CancellationToken, Task<SessionRecord>>? _startDuration;
    private SessionDurations? _preparedDurations;
    private SessionDurations? _savedDurations;
    private int _durationVersion;
    private Task _durationUpdates = Task.CompletedTask;
    private readonly Func<SessionType, int, DurationUnit, CancellationToken, Task<SessionDurations>>? _adjustDefaults;
    public SessionDurations Durations => _preparedDurations ?? _savedDurations ?? Snapshot?.Durations ?? SessionDurations.Default;
    private readonly Func<SessionId, CancellationToken, Task<SessionOutcome>> _stop;
    private readonly Func<SessionId, CancellationToken, Task<SessionOutcome>>? _pause;
    private readonly Func<SessionId, CancellationToken, Task<SessionOutcome>>? _continue;
    private readonly Action<Exception> _report;
    private readonly Func<DateOnly, CancellationToken, Task<TodaySnapshot>>? _readDate;
    private readonly Func<DateOnly> _currentDate;
    private DateOnly? _selectedDate;
    public bool IsCurrentDay => _selectedDate is null || _selectedDate == _currentDate();
    public DateOnly Date => _selectedDate ?? _currentDate();
    public bool CanGoNext => Date < _currentDate();
    private int _generation;
    private bool _visible;
    private bool _disposed;

    public MainPage Page { get; private set; } = MainPage.Today;
    public TodaySnapshot? Snapshot { get; private set; }
    public bool IsRefreshing { get; private set; }
    public bool IsStopping { get; private set; }
    public bool IsStarting { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;

    public TodayController(
        Func<CancellationToken, Task<TodaySnapshot>> read,
        Func<SessionType, CancellationToken, Task<SessionRecord>>? start,
        Func<SessionId, CancellationToken, Task<SessionOutcome>> stop,
        Action<Exception> report,
        Func<SessionId, CancellationToken, Task<SessionOutcome>>? pause = null,
        Func<SessionId, CancellationToken, Task<SessionOutcome>>? @continue = null,
        Func<DateOnly, CancellationToken, Task<TodaySnapshot>>? readDate = null,
        Func<DateOnly>? currentDate = null,
        Func<SessionType, TimeSpan, CancellationToken, Task<SessionRecord>>? startDuration = null,
        Func<SessionType, int, DurationUnit, CancellationToken, Task<SessionDurations>>? adjustDefaults = null)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _start = start;
        _stop = stop ?? throw new ArgumentNullException(nameof(stop));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _pause = pause;
        _continue = @continue;
        _readDate = readDate;
        _currentDate = currentDate ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _startDuration = startDuration;
        _adjustDefaults = adjustDefaults;
    }

    public TodayController(
        Func<CancellationToken, Task<TodaySnapshot>> read,
        Func<SessionId, CancellationToken, Task<SessionOutcome>> stop,
        Action<Exception> report)
        : this(read, null, stop, report)
    {
    }

    public async Task OpenAsync()
    {
        if (_disposed) return;
        _visible = true;
        _selectedDate = null;
        _preparedDurations = null;
        await NavigateAsync(MainPage.Today);
    }

    public async Task NavigateAsync(MainPage page)
    {
        if (_disposed) return;
        if (!Enum.IsDefined(page)) throw new ArgumentOutOfRangeException(nameof(page));
        if (page == MainPage.Today && Page != MainPage.Today)
        {
            _selectedDate = null;
            _preparedDurations = null;
        }
        Page = page;
        ++_generation;
        IsRefreshing = false;
        Changed?.Invoke();
        if (page == MainPage.Today) await RefreshAsync();
    }

    public void Hide()
    {
        _visible = false;
        ++_generation;
        IsRefreshing = false;
    }

    public async Task SelectDateAsync(DateOnly date)
    {
        if (_disposed || !_visible || Page != MainPage.Today || _readDate is null) return;
        _selectedDate = date >= _currentDate() ? null : date;
        _preparedDurations = null;
        await RefreshAsync();
    }

    public Task ReturnToTodayAsync() => SelectDateAsync(_currentDate());

    public Task MoveDayAsync(int days)
    {
        if (days is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(days));
        if (days < 0 && Date == DateOnly.MinValue) return Task.CompletedTask;
        if (days > 0 && !CanGoNext) return Task.CompletedTask;
        return SelectDateAsync(Date.AddDays(days));
    }

    public async Task RefreshAsync()
    {
        if (_disposed || !_visible || Page != MainPage.Today) return;
        int generation = ++_generation;
        int durationVersion = _durationVersion;
        IsRefreshing = true;
        Changed?.Invoke();
        try
        {
            if (_selectedDate > _currentDate()) _selectedDate = null;
            TodaySnapshot snapshot = _selectedDate is { } date && _readDate is not null
                ? await _readDate(date, CancellationToken.None) : await _read(CancellationToken.None);
            if (generation != _generation || _disposed) return;
            if (durationVersion == _durationVersion) _savedDurations = snapshot.Durations;
            else snapshot = snapshot with { Durations = Durations };
            if (snapshot.Active is not null || Snapshot?.Active is not null) _preparedDurations = null;
            Snapshot = snapshot;
            Error = null;
        }
        catch (Exception exception)
        {
            if (generation == _generation && !_disposed) Error = "Could not load Today. Try Refresh again.";
            _report(exception);
        }
        finally
        {
            if (generation == _generation && !_disposed)
            {
                IsRefreshing = false;
                Changed?.Invoke();
            }
        }
    }

    public async Task PauseAsync()
    {
        if (_disposed || !_visible || Page != MainPage.Today || IsStopping || IsStarting || IsRefreshing || Error is not null || Snapshot?.Running is not { } running || _pause is null) return;
        IsStopping = true;
        Changed?.Invoke();
        try
        {
            await _pause(running.Id, CancellationToken.None);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed) Error = "Could not pause the session. Refresh and try again.";
            _report(ex);
        }
        finally
        {
            IsStopping = false;
            if (!_disposed) Changed?.Invoke();
        }
    }

    public async Task ContinueAsync()
    {
        if (_disposed || !_visible || Page != MainPage.Today || IsStopping || IsStarting || IsRefreshing || Error is not null || Snapshot?.Paused is not { } paused || _continue is null) return;
        IsStarting = true;
        Changed?.Invoke();
        try
        {
            await _continue(paused.Id, CancellationToken.None);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed) Error = "Could not continue the session. Refresh and try again.";
            _report(ex);
        }
        finally
        {
            IsStarting = false;
            if (!_disposed) Changed?.Invoke();
        }
    }

    public async Task StartNewAsync()
    {
        if (_disposed || !_visible || Page != MainPage.Today || IsStopping || IsStarting || IsRefreshing || Error is not null || Snapshot?.Paused is not { } paused || _stop is null) return;
        IsStopping = true;
        Changed?.Invoke();
        try
        {
            await _stop(paused.Id, CancellationToken.None);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed) Error = "Could not finalize the paused session. Refresh and try again.";
            _report(ex);
        }
        finally
        {
            IsStopping = false;
            if (!_disposed) Changed?.Invoke();
        }
    }

    public async Task StartAsync(SessionType type)
    {
        if (!IsCurrentDay) return;
        if (_disposed || !_visible || Page != MainPage.Today || IsStarting || IsStopping || IsRefreshing || Error is not null || Snapshot?.Running is not null || _start is null) return;

        if (Snapshot?.Paused is { } paused)
        {
            if (paused.Type == type)
            {
                await ContinueAsync();
                return;
            }

            // Alternate type: stop paused session before starting new
            await _stop(paused.Id, CancellationToken.None);
        }

        IsStarting = true;
        Changed?.Invoke();
        try
        {
            await _durationUpdates;
            if (Error is not null) return;
            if (_preparedDurations is { } prepared && _startDuration is not null)
                await _startDuration(type, prepared.For(type), CancellationToken.None);
            else
                await _start(type, CancellationToken.None);
            await RefreshAsync();
        }
        catch (ActiveSessionAlreadyExistsException)
        {
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            if (!_disposed) Error = "Could not start the session. Refresh and try again.";
            _report(exception);
        }
        finally
        {
            IsStarting = false;
            if (!_disposed) Changed?.Invoke();
        }
    }

    public async Task StopAsync()
    {
        SessionRecord? active = Snapshot?.Running ?? Snapshot?.Paused;
        if (_disposed || !_visible || Page != MainPage.Today || IsStopping || IsStarting || IsRefreshing || Error is not null || active is null) return;
        IsStopping = true;
        Changed?.Invoke();
        try
        {
            await _stop(active.Id, CancellationToken.None);
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            if (!_disposed) Error = "Could not stop the session. Refresh and try again.";
            _report(exception);
        }
        finally
        {
            IsStopping = false;
            if (!_disposed) Changed?.Invoke();
        }
    }

    public bool AdjustPreparedDuration(SessionType type, int direction)
    {
        SessionDurationAdjustment.ValidateDirection(direction);
        if (type is not (SessionType.Work or SessionType.Break)) throw new ArgumentOutOfRangeException(nameof(type));
        if (_disposed || !_visible || Page != MainPage.Today || !IsCurrentDay || IsStarting || IsStopping ||
            IsRefreshing || Error is not null || Snapshot is null || Snapshot.Active is not null || _startDuration is null) return false;
        var durations = Durations;
        var target = durations.For(type) + SessionDurationAdjustment.Step * direction;
        if (!SessionDurationAdjustment.IsValid(target)) return false;
        _preparedDurations = type == SessionType.Work ? new(target, durations.Break) : new(durations.Work, target);
        Changed?.Invoke();
        return true;
    }

    public Task FlushDurationChangesAsync() => _durationUpdates;

    public void ApplySavedDurations(SessionDurations durations)
    {
        if (_disposed) return;
        _preparedDurations = null;
        _savedDurations = durations;
        ++_durationVersion;
        if (Snapshot is not null) Snapshot = Snapshot with { Durations = durations };
        Changed?.Invoke();
    }

    public Task AdjustDurationAsync(SessionType type, int direction, DurationUnit unit)
    {
        SessionDurationAdjustment.ValidateDirection(direction);
        _ = SessionDurationAdjustment.StepFor(unit);
        if (type is not (SessionType.Work or SessionType.Break)) throw new ArgumentOutOfRangeException(nameof(type));
        if (_disposed || !_visible || Page != MainPage.Today || !IsCurrentDay || IsStarting || IsStopping ||
            IsRefreshing || Error is not null || Snapshot is null || Snapshot.Active is not null || _adjustDefaults is null)
            return Task.CompletedTask;
        return _durationUpdates = SaveDurationAfterAsync(_durationUpdates, type, direction, unit);
    }

    private async Task SaveDurationAfterAsync(Task previous, SessionType type, int direction, DurationUnit unit)
    {
        await previous;
        try { ApplySavedDurations(await _adjustDefaults!(type, direction, unit, CancellationToken.None)); }
        catch (Exception exception)
        {
            if (!_disposed) { Error = "Could not save the duration. Refresh and try again."; Changed?.Invoke(); }
            _report(exception);
        }
    }

    public void Dispose() { Hide(); _disposed = true; Changed = null; }
}
