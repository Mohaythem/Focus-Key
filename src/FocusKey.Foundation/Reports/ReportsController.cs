namespace FocusKey.Foundation.Reports;

/// <summary>UI-thread navigation and refresh ordering. Hidden reports never query persistence.</summary>
public sealed class ReportsController(Func<ReportPeriod, DateOnly, CancellationToken, Task<ReportsSnapshot>> read,
    Func<DateOnly> currentDate, Action<Exception> report) : IDisposable
{
    private bool _visible, _disposed;
    private int _generation;
    private bool _followCurrent = true;
    public ReportPeriod Period { get; private set; } = ReportPeriod.Weekly;
    public DateOnly Date { get; private set; } = currentDate();
    public DateOnly CurrentDate() => currentDate();
    public ReportsSnapshot? Snapshot { get; private set; }
    public bool IsRefreshing { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;

    public Task OpenAsync()
    {
        if (_disposed) return Task.CompletedTask;
        _visible = true;
        // Every navigation into Reports enters on Week, resolved against the current local
        // date at the moment of entry. A prior in-session selection (Month/Year, or a pinned
        // historical date) must never leak across a Hide/Open boundary, and the entry date
        // must never be a value captured at construction or a previous visit.
        Period = ReportPeriod.Weekly;
        _followCurrent = true;
        Date = currentDate();
        return RefreshAsync();
    }
    public void Hide() { _visible = false; ++_generation; IsRefreshing = false; }
    public Task SelectAsync(ReportPeriod period, DateOnly date)
    {
        if (_disposed) return Task.CompletedTask;
        if (period == ReportPeriod.Yearly && date.Year > currentDate().Year)
            date = new DateOnly(currentDate().Year, Math.Min(date.Month, 12), Math.Min(date.Day, 28));
        ReportRange.For(period, date);
        Period = period; Date = date; _followCurrent = false;
        return RefreshAsync();
    }
    public Task CurrentAsync() { _followCurrent = true; return RefreshAsync(); }

    /// <summary>
    /// Segmented-selector action: show the CURRENT period of the given type (Week/Month/Year), re-anchored
    /// to the current local date. Unlike <see cref="SelectAsync"/> (which pins a specific historical date),
    /// this keeps following the clock, so switching to Week always lands on the real current week and a later
    /// refresh (or crossing midnight) recomputes against the new current date.
    /// </summary>
    public Task SelectPeriodAsync(ReportPeriod period)
    {
        if (_disposed) return Task.CompletedTask;
        Period = period;
        _followCurrent = true;
        Date = currentDate();
        return RefreshAsync();
    }
    public Task MoveAsync(int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        DateOnly next;
        try
        {
            next = Period switch
            {
                ReportPeriod.Monthly => Date.AddMonths(direction),
                ReportPeriod.Yearly => Date.AddYears(direction),
                _ => Date.AddDays(direction * 7)
            };
        }
        catch (ArgumentOutOfRangeException) { return Task.CompletedTask; }
        if (next < ReportRange.MinimumDate || next > ReportRange.MaximumDate) return Task.CompletedTask;
        // Fix #10: never navigate into a period that starts after today (an all-future period) —
        // for every period, not just yearly. Backward navigation is always allowed.
        if (direction > 0 && ReportRange.For(Period, next).Start > currentDate())
        {
            return Task.CompletedTask;
        }
        return SelectAsync(Period, next);
    }
    public async Task RefreshAsync()
    {
        if (!_visible || _disposed) return;
        if (_followCurrent) Date = currentDate();
        int generation = ++_generation;
        IsRefreshing = true; Error = null; Snapshot = null;
        Changed?.Invoke();
        try
        {
            var snapshot = await read(Period, Date, CancellationToken.None);
            if (generation == _generation && !_disposed) Snapshot = snapshot;
        }
        catch (Exception exception)
        {
            if (generation == _generation && !_disposed) Error = "Could not load Reports. Try Refresh again.";
            report(exception);
        }
        finally
        {
            if (generation == _generation && !_disposed) { IsRefreshing = false; Changed?.Invoke(); }
        }
    }
    public void Dispose() { Hide(); _disposed = true; Changed = null; }
}
