namespace FocusKey.Foundation.Sessions;

/// <summary>
/// Application-lifetime deadline scheduling. The session coordinator remains the only authority
/// for transitions. No timer runs while idle, and callbacks never invent an end timestamp.
/// </summary>
public sealed class CompletionCoordinator : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(30);
    private readonly SessionCoordinator _sessions;
    private readonly TimeProvider _time;
    private readonly Func<SessionRecord, Task> _notify;
    private readonly Action<Exception> _report;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ITimer _timer;
    private volatile bool _disposed;
    private bool _shutdown;

    public CompletionCoordinator(SessionCoordinator sessions, Func<SessionRecord, Task> notify,
        Action<Exception> report, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(notify);
        ArgumentNullException.ThrowIfNull(report);
        _sessions = sessions;
        _notify = notify;
        _report = report;
        _time = timeProvider ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => RequestEvaluation(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public async Task<SessionRecord> StartAsync(SessionType type, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdown) throw new InvalidOperationException("Completion coordination has shut down.");
            SessionRecord session = await _sessions.StartAsync(type, cancellationToken).ConfigureAwait(false);
            // Accepted persistence is never turned into a failed Start by caller cancellation.
            ArmActive(session.PlannedEndAt - _time.GetUtcNow());
            return session;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Safe entry point for native clock/resume signals and the one-shot timer.</summary>
    public void RequestEvaluation() => _ = EvaluateAsync();

    public async Task<SessionRecord> StartAsync(SessionType type, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdown) throw new InvalidOperationException("Completion coordination has shut down.");
            var session = await _sessions.StartAsync(type, duration, cancellationToken).ConfigureAwait(false);
            ArmActive(session.PlannedEndAt - _time.GetUtcNow());
            return session;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> AdjustDurationAsync(SessionId expectedId, int direction, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdown) throw new InvalidOperationException("Completion coordination has shut down.");
            bool adjusted = await _sessions.AdjustDurationAsync(expectedId, direction, cancellationToken).ConfigureAwait(false);
            var active = await _sessions.GetActiveAsync(CancellationToken.None).ConfigureAwait(false);
            if (active is { Status: SessionStatus.Running }) ArmActive(active.Remaining);
            return adjusted;
        }
        finally { _gate.Release(); }
    }

    public async Task<SessionOutcome> PauseAsync(SessionId expectedId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdown) throw new InvalidOperationException("Completion coordination has shut down.");
            SessionOutcome outcome = await _sessions.PauseAsync(expectedId, cancellationToken).ConfigureAwait(false);
            if (outcome.Kind == SessionOutcomeKind.Completed) await NotifyAsync(outcome.Session!).ConfigureAwait(false);
            if (outcome.Kind != SessionOutcomeKind.Conflict) Disarm();
            return outcome;
        }
        finally { _gate.Release(); }
    }

    public async Task<SessionOutcome> ContinueAsync(SessionId expectedId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdown) throw new InvalidOperationException("Completion coordination has shut down.");
            SessionOutcome outcome = await _sessions.ContinueAsync(expectedId, cancellationToken).ConfigureAwait(false);
            if (outcome.Kind == SessionOutcomeKind.Continued && outcome.Session is { } continued)
            {
                ArmActive(continued.PlannedEndAt - _time.GetUtcNow());
            }
            return outcome;
        }
        finally { _gate.Release(); }
    }

    public async Task<SessionOutcome> StopAsync(SessionId expectedId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_shutdown) throw new InvalidOperationException("Completion coordination has shut down.");
            SessionOutcome outcome = await _sessions.StopAsync(expectedId, cancellationToken).ConfigureAwait(false);
            if (outcome.Kind == SessionOutcomeKind.Completed) await NotifyAsync(outcome.Session!).ConfigureAwait(false);
            if (outcome.Kind != SessionOutcomeKind.Conflict) Disarm();
            return outcome;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Sleep/stall freshness rule (fix #5): a healthy Running session checkpoints every
    /// <see cref="CheckpointInterval"/> (30s), so at any due evaluation its current leg is at most
    /// one interval old. Twice that absorbs scheduling jitter; anything older means no evaluation
    /// ran — the machine slept, hibernated, or stalled — and the elapsed time must not be credited.
    /// </summary>
    private static readonly TimeSpan MaxCheckpointStaleness = TimeSpan.FromSeconds(60);

    private volatile bool _clockJumpObserved;

    /// <summary>
    /// Marks that the system clock was observed to change (WM_TIMECHANGE). A forward clock jump
    /// leaves a stale checkpoint identical to sleep; this flag lets the next evaluation keep the
    /// documented clock-change policy (complete at the planned end) instead of interrupting.
    /// Cleared once the clock has been accounted for.
    /// </summary>
    public void MarkClockChange() => _clockJumpObserved = true;

    public async Task EvaluateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _shutdown) return;
            Disarm();
            try
            {
                // Sleep/stall guard: an overdue Running session whose checkpoint is stale was not
                // being evaluated — interrupt at the last durable checkpoint instead of crediting
                // the gap. Whichever wake-up event wins the race (the OS timer or the resume
                // broadcast), this rule is enforced inside the evaluation itself.
                SessionSnapshot? pre = await _sessions.GetActiveAsync().ConfigureAwait(false);
                if (pre is { Status: SessionStatus.Running }
                    && _time.GetUtcNow() >= pre.PlannedEndAt
                    && !_clockJumpObserved
                    && _time.GetUtcNow() - pre.ResumedAt > MaxCheckpointStaleness)
                {
                    SessionRecoveryResult interrupted = await _sessions.InterruptRunningAtCheckpointAsync().ConfigureAwait(false);
                    _clockJumpObserved = false;
                    if (interrupted.Kind == SessionRecoveryKind.Interrupted)
                    {
                        return; // silent: an interrupted session never emits a completion bell
                    }

                    // The interrupt lost a race (the row just changed) — fall through to the
                    // normal path below.
                }

                SessionOutcome result = await _sessions.CompleteIfDueAsync().ConfigureAwait(false);
                if (result.Kind == SessionOutcomeKind.StillRunning)
                    await _sessions.CheckpointAsync().ConfigureAwait(false);
                if (result.Kind == SessionOutcomeKind.Completed)
                {
                    // Only the winning durable transition emits UX. Never replay history or retry
                    // an uncertain OS submission: doing so could duplicate a notification/sound.
                    await NotifyAsync(result.Session!).ConfigureAwait(false);
                }
                SessionSnapshot? active = await _sessions.GetActiveAsync().ConfigureAwait(false);
                if (active is not null && active.Status == SessionStatus.Running)
                {
                    TimeSpan remaining = active.PlannedEndAt - _time.GetUtcNow();
                    // A conflicted completion exactly at the planned end re-arms on the retry delay
                    // instead of an immediate re-fire (which would busy-poll the conflict).
                    if (remaining <= TimeSpan.Zero)
                    {
                        Arm(RetryDelay);
                    }
                    else
                    {
                        ArmActive(remaining);
                    }
                }
                _clockJumpObserved = false; // the current clock has been accounted for
            }
            catch (Exception exception)
            {
                Report(exception);
                Arm(RetryDelay);
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Resume-path evaluation: when the machine wakes with a Running session already past its
    /// planned end, the session is recorded Interrupted at its last durable checkpoint — the
    /// completion timer would have finished it within one checkpoint interval had the machine
    /// stayed awake, so still-running-and-overdue at resume means the machine slept through the
    /// end, and sleep is never credited. No completion notification is emitted (an interruption is
    /// silent). Otherwise this behaves like a normal evaluation and returns false.
    /// </summary>
    public async Task<bool> InterruptOverdueAfterResumeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _shutdown) return false;
            Disarm();
            try
            {
                SessionSnapshot? active = await _sessions.GetActiveAsync().ConfigureAwait(false);
                if (active is not { Status: SessionStatus.Running } || _time.GetUtcNow() < active.PlannedEndAt)
                {
                    // Not a sleep case: run the normal evaluation path (complete if due,
                    // checkpoint otherwise, re-arm for the remaining time).
                    SessionOutcome result = await _sessions.CompleteIfDueAsync().ConfigureAwait(false);
                    if (result.Kind == SessionOutcomeKind.StillRunning)
                    {
                        await _sessions.CheckpointAsync().ConfigureAwait(false);
                    }
                    if (result.Kind == SessionOutcomeKind.Completed)
                    {
                        await NotifyAsync(result.Session!).ConfigureAwait(false);
                    }
                    SessionSnapshot? current = await _sessions.GetActiveAsync().ConfigureAwait(false);
                    if (current is not null && current.Status == SessionStatus.Running)
                    {
                        ArmActive(current.PlannedEndAt - _time.GetUtcNow());
                    }
                    return false;
                }

                SessionRecoveryResult result2 = await _sessions.InterruptRunningAtCheckpointAsync().ConfigureAwait(false);
                return result2.Kind == SessionRecoveryKind.Interrupted;
            }
            catch (Exception exception)
            {
                Report(exception);
                Arm(RetryDelay);
                return false;
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<SessionRecoveryResult> ShutdownAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Disarm();
            try
            {
                SessionRecoveryResult result = await _sessions.ShutdownAsync().ConfigureAwait(false);
                bool firstShutdown = !_shutdown;
                _shutdown = true;
                // Recovery may win the due transition when Exit races the timer. Its cached
                // repeated result must not emit UX again. Interrupted shutdown remains silent.
                if (firstShutdown && result.Kind == SessionRecoveryKind.Completed)
                    await NotifyAsync(result.Session!).ConfigureAwait(false);
                return result;
            }
            catch
            {
                // Phase 3 deliberately leaves a failed shutdown usable. Keep its timer usable too.
                if (!_shutdown) Arm(RetryDelay);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private void Arm(TimeSpan delay)
    {
        if (_disposed) return;
        delay = delay <= TimeSpan.Zero ? TimeSpan.Zero : delay;
        try { _timer.Change(delay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    private void ArmActive(TimeSpan remaining) => Arm(remaining > CheckpointInterval ? CheckpointInterval : remaining);

    private async Task NotifyAsync(SessionRecord session)
    {
        try { if (!_disposed) await _notify(session).ConfigureAwait(false); }
        catch (Exception exception) { Report(exception); }
    }

    private void Disarm()
    {
        if (_disposed) return;
        try { _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    private void Report(Exception exception)
    {
        // Diagnostics must not escape a ThreadPool timer callback.
        try { _report(exception); } catch { }
    }

    /// <summary>Call ShutdownAsync first to drain accepted work before releasing native resources.</summary>
    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }
}
