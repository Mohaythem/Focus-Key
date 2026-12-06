namespace FocusKey.Foundation.Sessions;

/// <summary>
/// Durable storage for focus sessions. Every operation is a raw persistence concern: nothing here
/// starts, stops, completes, or times a session.
/// </summary>
public interface ISessionRepository
{
    /// <summary>
    /// Stores a new session. The specification requires a session to be durable from the moment it
    /// begins, so this is the write that happens first, not at the end.
    /// </summary>
    /// <exception cref="ArgumentException">The record violates a stored-record invariant.</exception>
    /// <exception cref="DuplicateSessionIdException">A session with this id already exists.</exception>
    /// <exception cref="ActiveSessionAlreadyExistsException">
    /// The record is Running and another running session is already stored.
    /// </exception>
    Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default);

    /// <summary>Reads one session by identity. Returns null when it does not exist.</summary>
    Task<SessionRecord?> GetAsync(SessionId id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Overwrites the stored session that has the same id. Used when a session's outcome becomes
    /// known, which is why a whole-record write is the honest shape here.
    /// </summary>
    /// <exception cref="ArgumentException">The record violates a stored-record invariant.</exception>
    /// <exception cref="SessionNotFoundException">No session with this id is stored.</exception>
    /// <exception cref="ActiveSessionAlreadyExistsException">
    /// The record is Running and a different running session is already stored.
    /// </exception>
    Task UpdateAsync(SessionRecord session, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces a record only if every stored field still equals <paramref name="expected"/>.
    /// Both records must be valid and have the same identity. Returns false when the row is missing
    /// or has changed; never overwrites a competing writer. No lifecycle policy is decided here.
    /// Cancellation is honored before commit; after commit the successful result is returned.
    /// </summary>
    Task<bool> TryUpdateAsync(
        SessionRecord expected,
        SessionRecord replacement,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the single active session (Running or Paused), or null when none is stored.
    /// Storage guarantees there can never be more than one.
    /// </summary>
    Task<SessionRecord?> GetActiveAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the single Running session, or null when none is stored. Storage guarantees there can
    /// never be more than one.
    /// </summary>
    Task<SessionRecord?> GetRunningAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the raw sessions that started within a half-open range:
    /// <c>fromInclusive &lt;= StartedAt &lt; toExclusive</c>.
    /// Ordered by start time, then by id so equal timestamps still produce a stable order.
    /// Returns records only — no totals, rates, or groupings.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="toExclusive"/> precedes <paramref name="fromInclusive"/>.</exception>
    Task<IReadOnlyList<SessionRecord>> GetStartedBetweenAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toExclusive,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads terminal sessions that ended within an inclusive range:
    /// <c>fromInclusive &lt;= EndedAt &lt;= toInclusive</c>, regardless of when they started.
    /// Ordered by start time, then by id so equal timestamps still produce a stable order.
    /// Daily projections use this so a long session started days earlier still contributes its
    /// credited time to the later days it spanned; the inclusive end catches sessions that end
    /// exactly at a day boundary and credit that boundary day.
    /// Returns records only — no totals, rates, or groupings.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="toInclusive"/> precedes <paramref name="fromInclusive"/>.</exception>
    Task<IReadOnlyList<SessionRecord>> GetEndedBetweenAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toInclusive,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Monotonic version of the stored session data: incremented on every successful write, so
    /// read-heavy consumers (report projections) can cache expensive whole-table computations and
    /// invalidate them the moment any write commits. Zero until the first write.
    /// </summary>
    long DataVersion { get; }
}
