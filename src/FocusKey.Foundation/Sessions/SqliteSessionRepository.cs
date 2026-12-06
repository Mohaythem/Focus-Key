using FocusKey.Foundation.Data;
using Microsoft.Data.Sqlite;

namespace FocusKey.Foundation.Sessions;

/// <summary>
/// SQLite-backed session storage. Opens a short-lived pooled connection per operation, so there is
/// no shared connection state to reason about.
/// </summary>
/// <remarks>
/// Writes that must be all-or-nothing use an immediate transaction, which takes the write lock
/// before reading, so a check followed by a write cannot interleave with another writer.
/// Microsoft.Data.Sqlite's async methods are not truly asynchronous I/O — SQLite is synchronous —
/// but the async contract keeps callers off blocking assumptions and makes cancellation explicit.
/// </remarks>
public sealed class SqliteSessionRepository : ISessionRepository
{
    private const string SelectSessions =
        "SELECT id, type, status, started_at_utc, planned_duration_seconds, ended_at_utc, created_at_utc, resumed_at_utc, accumulated_active_seconds, paused_at_utc FROM sessions";

    private readonly SqliteConnectionFactory _connections;
    private long _dataVersion;

    /// <inheritdoc/>
    public long DataVersion => Interlocked.Read(ref _dataVersion);

    private void BumpDataVersion() => Interlocked.Increment(ref _dataVersion);

    public SqliteSessionRepository(SqliteConnectionFactory connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        _connections = connections;
    }

    public async Task AddAsync(SessionRecord session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.Validate();

        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Created synchronously on purpose: BEGIN IMMEDIATE is a local operation and this overload
        // is the only one that guarantees the write lock up front.
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        if (await ExistsAsync(connection, transaction, session.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new DuplicateSessionIdException(session.Id);
        }

        if (session.IsActive
            && await ReadActiveIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
                is { } alreadyRunning)
        {
            throw new ActiveSessionAlreadyExistsException(alreadyRunning);
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO sessions (
                id, type, status, started_at_utc, planned_duration_seconds, ended_at_utc,
                created_at_utc, resumed_at_utc, accumulated_active_seconds, paused_at_utc)
            VALUES ($id, $type, $status, $startedAt, $plannedSeconds, $endedAt,
                $createdAt, $resumedAt, $accumulatedSeconds, $pausedAt);
            """;
        AddSessionParameters(command, session);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        BumpDataVersion();
    }

    public async Task<SessionRecord?> GetAsync(SessionId id, CancellationToken cancellationToken = default)
    {
        if (id.IsEmpty)
        {
            throw new ArgumentException("A session id is required.", nameof(id));
        }

        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"{SelectSessions} WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToText());

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Map(reader)
            : null;
    }

    public async Task UpdateAsync(SessionRecord session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.Validate();

        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        if (!await ExistsAsync(connection, transaction, session.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new SessionNotFoundException(session.Id);
        }

        if (session.IsActive
            && await ReadActiveIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
                is { } alreadyRunning
            && alreadyRunning != session.Id)
        {
            throw new ActiveSessionAlreadyExistsException(alreadyRunning);
        }

        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE sessions
            SET type                       = $type,
                status                     = $status,
                started_at_utc             = $startedAt,
                planned_duration_seconds   = $plannedSeconds,
                ended_at_utc               = $endedAt,
                created_at_utc             = $createdAt,
                resumed_at_utc             = $resumedAt,
                accumulated_active_seconds = $accumulatedSeconds,
                paused_at_utc              = $pausedAt
            WHERE id = $id;
            """;
        AddSessionParameters(command, session);

        int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected != 1)
        {
            // Unreachable while the existence check and the write share one immediate transaction.
            throw new SessionNotFoundException(session.Id);
        }

        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        BumpDataVersion();
    }

    public async Task<bool> TryUpdateAsync(
        SessionRecord expected,
        SessionRecord replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        expected.Validate();
        replacement.Validate();
        if (expected.Id != replacement.Id)
        {
            throw new ArgumentException("An atomic update cannot change session identity.", nameof(replacement));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE sessions
            SET type = $type, status = $status, started_at_utc = $startedAt,
                planned_duration_seconds = $plannedSeconds, ended_at_utc = $endedAt,
                created_at_utc = $createdAt, resumed_at_utc = $resumedAt,
                accumulated_active_seconds = $accumulatedSeconds, paused_at_utc = $pausedAt
            WHERE id = $id AND type = $expectedType AND status = $expectedStatus
                AND started_at_utc = $expectedStart AND planned_duration_seconds = $expectedSeconds
                AND ended_at_utc IS $expectedEnd AND created_at_utc = $expectedCreated
                AND resumed_at_utc = $expectedResumed AND accumulated_active_seconds = $expectedAccumulated
                AND paused_at_utc IS $expectedPaused;
            """;
        AddSessionParameters(command, replacement);
        command.Parameters.AddWithValue("$expectedType", SessionTypeText.Format(expected.Type));
        command.Parameters.AddWithValue("$expectedStatus", SessionStatusText.Format(expected.Status));
        command.Parameters.AddWithValue("$expectedStart", UtcTimestamp.Format(expected.StartedAt));
        command.Parameters.AddWithValue("$expectedSeconds", expected.PlannedDuration.Ticks / TimeSpan.TicksPerSecond);
        command.Parameters.AddWithValue("$expectedEnd",
            expected.EndedAt is { } end ? UtcTimestamp.Format(end) : (object)DBNull.Value);
        command.Parameters.AddWithValue("$expectedCreated", UtcTimestamp.Format(expected.CreatedAt));
        command.Parameters.AddWithValue("$expectedResumed", UtcTimestamp.Format(expected.ResumedAt));
        command.Parameters.AddWithValue("$expectedAccumulated", expected.AccumulatedActiveDuration.Ticks / TimeSpan.TicksPerSecond);
        command.Parameters.AddWithValue("$expectedPaused",
            expected.PausedAt is { } paused ? UtcTimestamp.Format(paused) : (object)DBNull.Value);

        int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        // There is deliberately no cancellable work after commit: cancellation cannot turn a
        // durable transition into an apparent failure. Disposal rolls back any earlier failure.
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        if (affected == 1)
        {
            BumpDataVersion();
        }

        return affected == 1;
    }

    public async Task<SessionRecord?> GetActiveAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"{SelectSessions} WHERE status IN ('running', 'paused');";

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? TryMap(reader)
            : null;
    }

    public async Task<SessionRecord?> GetRunningAsync(CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"{SelectSessions} WHERE status = $status;";
        command.Parameters.AddWithValue("$status", SessionStatusText.Running);

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? TryMap(reader)
            : null;
    }

    public async Task<IReadOnlyList<SessionRecord>> GetStartedBetweenAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toExclusive,
        CancellationToken cancellationToken = default)
    {
        if (toExclusive < fromInclusive)
        {
            throw new ArgumentException(
                $"The range end {toExclusive:O} precedes the range start {fromInclusive:O}.",
                nameof(toExclusive));
        }

        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            $"{SelectSessions} WHERE started_at_utc >= $from AND started_at_utc < $to " +
            "ORDER BY started_at_utc ASC, id ASC;";
        command.Parameters.AddWithValue("$from", UtcTimestamp.Format(fromInclusive));
        command.Parameters.AddWithValue("$to", UtcTimestamp.Format(toExclusive));

        var sessions = new List<SessionRecord>();

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
                var mapped = TryMap(reader);
                if (mapped is not null)
                {
                    sessions.Add(mapped);
                }
        }

        return sessions.AsReadOnly();
    }

    /// <summary>
    /// Reads terminal sessions whose end instant falls inside the inclusive range
    /// [<paramref name="fromInclusive"/>, <paramref name="toInclusive"/>], regardless of when they
    /// started. Used by daily projections so a session started days earlier still contributes its
    /// credited time to the days it actually spanned; the inclusive end catches sessions that end
    /// exactly at a day boundary and credit that boundary day.
    /// </summary>
    public async Task<IReadOnlyList<SessionRecord>> GetEndedBetweenAsync(
        DateTimeOffset fromInclusive,
        DateTimeOffset toInclusive,
        CancellationToken cancellationToken = default)
    {
        if (toInclusive < fromInclusive)
        {
            throw new ArgumentException(
                $"The range end {toInclusive:O} precedes the range start {fromInclusive:O}.",
                nameof(toInclusive));
        }

        await using SqliteConnection connection =
            await _connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            $"{SelectSessions} WHERE ended_at_utc IS NOT NULL AND ended_at_utc >= $from AND ended_at_utc <= $to " +
            "ORDER BY started_at_utc ASC, id ASC;";
        command.Parameters.AddWithValue("$from", UtcTimestamp.Format(fromInclusive));
        command.Parameters.AddWithValue("$to", UtcTimestamp.Format(toInclusive));

        var sessions = new List<SessionRecord>();

        await using SqliteDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
                var mapped = TryMap(reader);
                if (mapped is not null)
                {
                    sessions.Add(mapped);
                }
        }

        return sessions.AsReadOnly();
    }

    private static async Task<bool> ExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionId id,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToText());

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task<SessionId?> ReadActiveIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM sessions WHERE status IN ('running', 'paused');";

        object? id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return id is string text ? SessionId.Parse(text) : null;
    }

    private static void AddSessionParameters(SqliteCommand command, SessionRecord session)
    {
        object endedAt = session.EndedAt is { } value
            ? UtcTimestamp.Format(value)
            : DBNull.Value;
        object pausedAt = session.PausedAt is { } paused
            ? UtcTimestamp.Format(paused)
            : DBNull.Value;

        command.Parameters.AddWithValue("$id", session.Id.ToText());
        command.Parameters.AddWithValue("$type", SessionTypeText.Format(session.Type));
        command.Parameters.AddWithValue("$status", SessionStatusText.Format(session.Status));
        command.Parameters.AddWithValue("$startedAt", UtcTimestamp.Format(session.StartedAt));
        command.Parameters.AddWithValue(
            "$plannedSeconds", session.PlannedDuration.Ticks / TimeSpan.TicksPerSecond);
        command.Parameters.AddWithValue("$endedAt", endedAt);
        command.Parameters.AddWithValue("$createdAt", UtcTimestamp.Format(session.CreatedAt));
        command.Parameters.AddWithValue("$resumedAt", UtcTimestamp.Format(session.ResumedAt));
        command.Parameters.AddWithValue(
            "$accumulatedSeconds", session.AccumulatedActiveDuration.Ticks / TimeSpan.TicksPerSecond);
        command.Parameters.AddWithValue("$pausedAt", pausedAt);
    }

    /// <summary>
    /// Reads one row for a listing query. A row that survived SQLite's CHECK constraints but still
    /// fails application parsing (e.g. timestamp text with impossible fields) is skipped instead of
    /// failing the whole page; single-record reads and all writes stay strict.
    /// </summary>
    private static SessionRecord? TryMap(SqliteDataReader reader)
    {
        try
        {
            return Map(reader);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or OverflowException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads one row. Any stored value outside the canonical forms throws rather than being coerced
    /// into something valid.
    /// </summary>
    private static SessionRecord Map(SqliteDataReader reader)
    {
        var session = new SessionRecord
        {
            Id = SessionId.Parse(reader.GetString(0)),
            Type = SessionTypeText.Parse(reader.GetString(1)),
            Status = SessionStatusText.Parse(reader.GetString(2)),
            StartedAt = UtcTimestamp.Parse(reader.GetString(3)),
            PlannedDuration = TimeSpan.FromTicks(checked(reader.GetInt64(4) * TimeSpan.TicksPerSecond)),
            EndedAt = reader.IsDBNull(5) ? null : UtcTimestamp.Parse(reader.GetString(5)),
            CreatedAt = UtcTimestamp.Parse(reader.GetString(6)),
            ResumedAt = UtcTimestamp.Parse(reader.GetString(7)),
            AccumulatedActiveDuration = TimeSpan.FromTicks(checked(reader.GetInt64(8) * TimeSpan.TicksPerSecond)),
            PausedAt = reader.IsDBNull(9) ? null : UtcTimestamp.Parse(reader.GetString(9)),
        };
        session.Validate();
        return session;
    }
}
