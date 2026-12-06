using FocusKey.Foundation.Sessions;

namespace FocusKey.Foundation.Today;

public sealed record TodaySnapshot(DateOnly Date, TimeZoneInfo TimeZone, DateTimeOffset ObservedAt,
    DateTimeOffset NextDayAt, IReadOnlyList<SessionRecord> Sessions, SessionRecord? Active,
    SessionDurations? Durations = null)
{
    public SessionDurations Durations { get; init; } = Durations ?? SessionDurations.Default;
    public SessionRecord? Active { get; init; } = Active;
    public SessionRecord? Running => Active?.Status == SessionStatus.Running ? Active : null;
    public SessionRecord? Paused => Active?.Status == SessionStatus.Paused ? Active : null;
    public int CompletedWorkCount => Sessions.Count(s => s.Type == SessionType.Work && s.Status == SessionStatus.Completed && StartedOnDate(s));
    public int CompletedBreakCount => Sessions.Count(s => s.Type == SessionType.Break && s.Status == SessionStatus.Completed && StartedOnDate(s));
    public TimeSpan WorkTime => CreditedTime(SessionType.Work);
    public TimeSpan BreakTime => CreditedTime(SessionType.Break);
    public double? CompletionRate => StartedCount == 0 ? null :
        100.0 * Sessions.Count(s => s.Status == SessionStatus.Completed && StartedOnDate(s)) / StartedCount;

    /// <summary>
    /// The credited time one listed session contributes to <see cref="Date"/>. Sessions that
    /// started this day still show their whole day-share (which may be a split across midnight);
    /// sessions carried over from an earlier day show only the share this day received.
    /// </summary>
    public TimeSpan DayCredit(SessionRecord session) =>
        SessionDayAttribution.CreditForDay(session, Date, TimeZone);

    /// <summary>Sessions a day-list row can be counted against: the rows this day owns by start date.</summary>
    private bool StartedOnDate(SessionRecord session) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.StartedAt, TimeZone).DateTime) == Date;

    private int StartedCount => Sessions.Count(StartedOnDate);

    private TimeSpan CreditedTime(SessionType type) => TimeSpan.FromTicks(Sessions
        .Where(s => s.Type == type && s.Status != SessionStatus.Running && s.Status != SessionStatus.Paused)
        .Aggregate(0L, (total, session) => checked(total + DayCredit(session).Ticks)));
}

/// <summary>Read-only daily projection. Session membership uses its local start date.</summary>
public sealed class TodayService
{
    private readonly ISessionRepository _repository;
    private readonly ISessionDurationProvider? _durationProvider;
    private readonly TimeProvider _time;
    private readonly Func<TimeZoneInfo> _zone;

    public TodayService(
        ISessionRepository repository,
        ISessionDurationProvider? durationProvider = null,
        TimeProvider? timeProvider = null,
        Func<TimeZoneInfo>? localTimeZone = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _durationProvider = durationProvider;
        _time = timeProvider ?? TimeProvider.System;
        _zone = localTimeZone ?? (() => TimeZoneInfo.Local);
    }

    public TodayService(
        ISessionRepository repository,
        TimeProvider? timeProvider,
        Func<TimeZoneInfo>? localTimeZone = null)
        : this(repository, null, timeProvider, localTimeZone)
    {
    }

    public Task<TodaySnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadCoreAsync(null, cancellationToken);

    public Task<TodaySnapshot> ReadDateAsync(DateOnly date, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(date, cancellationToken);

    private async Task<TodaySnapshot> ReadCoreAsync(DateOnly? requestedDate, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _time.GetUtcNow();
        TimeZoneInfo zone = _zone();
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateOnly date = requestedDate is { } requested && requested < today ? requested : today;
        // Query a bounded envelope, then compare actual local dates. This avoids assuming a
        // 24-hour day or forcing ambiguous/invalid local midnight into a single UTC offset.
        // TimeZoneInfo UTC offsets are bounded by +/-14 hours.
        DateTimeOffset nominal = new(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        DateTimeOffset from = nominal.UtcTicks < TimeSpan.FromHours(14).Ticks
            ? DateTimeOffset.MinValue : nominal.AddHours(-14);
        DateTimeOffset to = DateTimeOffset.MaxValue.UtcTicks - nominal.UtcTicks < TimeSpan.FromHours(38).Ticks
            ? DateTimeOffset.MaxValue : nominal.AddHours(38);
        var candidates = await _repository.GetStartedBetweenAsync(from, to, cancellationToken).ConfigureAwait(false);

        // A session that started days earlier can still credit time to this day (long sessions
        // spanning midnight repeatedly). Those are caught by their end instant, not their start.
        long dayStartUtc = date == DateOnly.MinValue
            ? DateTimeOffset.MinValue.UtcTicks
            : NextDay(date.AddDays(-1), zone).UtcTicks;
        long dayEndUtc = NextDay(date, zone).UtcTicks;
        var endedCandidates = await _repository.GetEndedBetweenAsync(
            new DateTimeOffset(dayStartUtc, TimeSpan.Zero), new DateTimeOffset(dayEndUtc, TimeSpan.Zero),
            cancellationToken).ConfigureAwait(false);

        var merged = new Dictionary<string, SessionRecord>();
        foreach (var session in candidates.Concat(endedCandidates))
        {
            merged.TryAdd(session.Id.ToText(), session);
        }

        var rows = merged.Values
            .Where(s => s.StartedAt <= now)
            .Where(s => s.IsActive
                ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.StartedAt, zone).DateTime) == date
                : SessionDayAttribution.CreditForDay(s, date, zone) > TimeSpan.Zero
                    || DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.StartedAt, zone).DateTime) == date)
            .OrderBy(s => s.StartedAt).ThenBy(s => s.Id.ToText()).ToArray();
        SessionRecord? active = date == today
            ? await _repository.GetActiveAsync(cancellationToken).ConfigureAwait(false) : null;
        SessionDurations durations = _durationProvider is not null
            ? await _durationProvider.GetDurationsAsync(cancellationToken).ConfigureAwait(false)
            : SessionDurations.Default;
        return new(date, zone, now, NextDay(date, zone), Array.AsReadOnly(rows), active, durations);
    }

    public static DateTimeOffset NextDay(DateOnly date, TimeZoneInfo zone)
    {
        if (date == DateOnly.MaxValue) return DateTimeOffset.MaxValue;
        DateTime midnight = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Some zones advance at midnight, and historical date-line changes skip an entire day.
        // Find the first valid instant rather than assuming midnight always exists.
        DateTime valid = midnight;
        while (zone.IsInvalidTime(valid)) valid = valid.AddMinutes(1);
        if (valid != midnight)
        {
            long low = valid.AddMinutes(-1).Ticks, high = valid.Ticks;
            while (high - low > 1)
            {
                long middle = low + (high - low) / 2;
                if (zone.IsInvalidTime(new DateTime(middle, DateTimeKind.Unspecified))) low = middle;
                else high = middle;
            }
            valid = new DateTime(high, DateTimeKind.Unspecified);
        }
        TimeSpan offset = zone.IsAmbiguousTime(valid) ? zone.GetAmbiguousTimeOffsets(valid).Max() : zone.GetUtcOffset(valid);
        return new DateTimeOffset(valid, offset).ToUniversalTime();
    }
}
