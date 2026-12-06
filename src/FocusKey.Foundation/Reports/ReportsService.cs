using FocusKey.Foundation.History;
using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Today;

namespace FocusKey.Foundation.Reports;

public enum ReportPeriod { Weekly, Monthly, Yearly }

public sealed record ReportRange(DateOnly Start, DateOnly End)
{
    public static DateOnly MinimumDate => new(2, 1, 8);
    public static DateOnly MaximumDate => new(9998, 12, 24);

    public static ReportRange For(ReportPeriod period, DateOnly date)
    {
        if (date < MinimumDate || date > MaximumDate) throw new ArgumentOutOfRangeException(nameof(date));
        return period switch
        {
            ReportPeriod.Weekly => new(date.AddDays(-6), date.AddDays(1)),
            ReportPeriod.Monthly => new(new(date.Year, date.Month, 1), new DateOnly(date.Year, date.Month, 1).AddMonths(1)),
            ReportPeriod.Yearly => new(new(date.Year, 1, 1), new DateOnly(date.Year + 1, 1, 1)),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
    }

    public static DateOnly WeekStart(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    public bool Contains(DateOnly date) => date >= Start && date < End;
}

public sealed record ReportTotals(int Started, int WorkStarted, int BreakStarted, int CompletedWork,
    int CompletedBreak, int Stopped, int Interrupted, int Running, TimeSpan FocusTime, TimeSpan BreakTime)
{
    public int Completed => CompletedWork + CompletedBreak;
    public double? CompletionRate => Started == 0 ? null : 100.0 * Completed / Started;
    public double? WorkShare => FocusTime == TimeSpan.Zero && BreakTime == TimeSpan.Zero ? null :
        100.0 * FocusTime.Ticks / (FocusTime.Ticks + (double)BreakTime.Ticks);

    public static ReportTotals From(IEnumerable<SessionRecord> sessions)
    {
        var rows = sessions.ToArray();
        TimeSpan Duration(SessionType type) => TimeSpan.FromTicks(rows
            .Where(s => s.Status != SessionStatus.Running && s.Type == type)
            .Aggregate(0L, (sum, s) => checked(sum + s.EffectiveDuration.Ticks)));
        return new(rows.Length, rows.Count(s => s.Type == SessionType.Work), rows.Count(s => s.Type == SessionType.Break),
            rows.Count(s => s.Type == SessionType.Work && s.Status == SessionStatus.Completed),
            rows.Count(s => s.Type == SessionType.Break && s.Status == SessionStatus.Completed),
            rows.Count(s => s.Status == SessionStatus.Stopped), rows.Count(s => s.Status == SessionStatus.Interrupted),
            rows.Count(s => s.Status == SessionStatus.Running), Duration(SessionType.Work), Duration(SessionType.Break));
    }

    public static readonly ReportTotals Empty = From([]);
}

public sealed record ReportBucket(string Label, ReportTotals Totals);
public sealed record FocusPeriod(int StartHour, int CompletedWork);
public sealed record ReportsSnapshot(ReportPeriod Period, ReportRange Range, TimeZoneInfo TimeZone,
    DateTimeOffset ObservedAt, ReportTotals Totals, IReadOnlyList<ReportBucket> Trend,
    IReadOnlyList<FocusPeriod> LeadingFocusPeriods, ReportRange ComparisonWeek,
    TimeSpan WeekFocus, TimeSpan PreviousWeekFocus, StreakStatistics? Streaks = null,
    TimeSpan? PreviousPeriodFocus = null,
    bool IsYearEligible = false,
    DateOnly? EarliestHistoryDate = null)
{
    public StreakStatistics Streaks { get; init; } = Streaks ?? StreakStatistics.Zero;
    public TimeSpan WeekDifference => WeekFocus - PreviousWeekFocus;
    public TimeSpan PreviousPeriodDuration => PreviousPeriodFocus ?? (Period == ReportPeriod.Weekly ? PreviousWeekFocus : TimeSpan.Zero);
    public TimeSpan PeriodDifference => Totals.FocusTime - PreviousPeriodDuration;
}

/// <summary>Read-only report projection; UTC storage, local start-date membership, no lifecycle writes.</summary>
public sealed class ReportsService
{
    private readonly ISessionRepository _repository;
    private readonly IHistoricalFocusRepository? _history;
    private readonly TimeProvider _time;
    private readonly Func<TimeZoneInfo> _zone;

    // Fix #7: the streak/earliest-date projection requires a whole-table scan; it is cached per
    // (session data version, history data version, zone, today) and recomputed only when any of
    // those changes — period navigation and refreshes reuse it without touching the table.
    private readonly object _streakCacheGate = new();
    private (long Sessions, long History, string ZoneId, DateOnly Today)? _streakCacheKey;
    private (StreakStatistics Streaks, DateOnly? EarliestDate)? _streakCacheValue;

    /// <summary>Diagnostics counter: how many whole-table streak computations have run.</summary>
    internal long StreakComputationsForTesting { get; private set; }

    public ReportsService(
        ISessionRepository repository,
        IHistoricalFocusRepository? historicalFocus,
        TimeProvider? timeProvider = null,
        Func<TimeZoneInfo>? localTimeZone = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _history = historicalFocus;
        _time = timeProvider ?? TimeProvider.System;
        _zone = localTimeZone ?? (() => TimeZoneInfo.Local);
    }

    public ReportsService(
        ISessionRepository repository,
        TimeProvider? timeProvider = null,
        Func<TimeZoneInfo>? localTimeZone = null)
        : this(repository, null, timeProvider, localTimeZone)
    {
    }

    /// <summary>
    /// Computes the dynamic Y-axis ceiling in step-hour increments based on the maximum focus duration.
    /// axisCeiling = ceil(maxHours / stepHours) * stepHours, with a minimum useful ceiling of stepHours.
    /// Defaults to 5-hour increments for weekly reports, and 10-hour increments for monthly reports.
    /// </summary>
    public static int ComputeCeilingHours(double maxSeconds, int stepHours = 5)
    {
        if (stepHours <= 0) stepHours = 5;
        if (maxSeconds <= 0) return stepHours;
        double maxHours = maxSeconds / 3600.0;
        int ceiling = (int)Math.Ceiling(maxHours / (double)stepHours) * stepHours;
        return Math.Max(stepHours, ceiling);
    }

    /// <summary>
    /// Computes an appropriate grid step size in hours for yearly charts based on max monthly focus.
    /// Produces 4 to 6 legible grid intervals regardless of whether focus volume is light or heavy.
    /// </summary>
    public static int ComputeYearlyStepHours(double maxSeconds)
    {
        double maxHours = maxSeconds / 3600.0;
        if (maxHours <= 50) return 10;
        if (maxHours <= 120) return 20;
        if (maxHours <= 250) return 50;
        return 100;
    }

    /// <summary>
    /// Determines if Yearly reports are available. Requires at least one full calendar year
    /// of history (from the earliest recorded native session or imported focus date up to today).
    /// </summary>
    public static bool IsYearEligible(DateOnly? earliestDate, DateOnly today)
    {
        if (earliestDate is null) return false;
        if (earliestDate.Value > today) return false;
        return earliestDate.Value.AddYears(1) <= today;
    }

    public DateOnly CurrentDate() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _zone()).DateTime);

    public async Task<ReportsSnapshot> ReadAsync(ReportPeriod period, DateOnly date, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var range = ReportRange.For(period, date);
        var week = ReportRange.For(ReportPeriod.Weekly, date);
        var previous = new ReportRange(week.Start.AddDays(-7), week.Start);
        DateOnly prevPeriodStart;
        if (period == ReportPeriod.Yearly)
        {
            prevPeriodStart = range.Start > new DateOnly(2, 1, 1) ? range.Start.AddYears(-1) : range.Start;
        }
        else if (period == ReportPeriod.Monthly)
        {
            prevPeriodStart = range.Start > new DateOnly(1, 2, 1) ? range.Start.AddMonths(-1) : range.Start;
        }
        else
        {
            prevPeriodStart = previous.Start;
        }
        var prevPeriodRange = new ReportRange(prevPeriodStart, range.Start);

        var from = range.Start < prevPeriodStart ? range.Start : prevPeriodStart;
        if (from > previous.Start) from = previous.Start;
        var to = range.End > week.End ? range.End : week.End;
        TimeZoneInfo zone = _zone();
        DateTimeOffset now = _time.GetUtcNow();

        // 1. Read native sessions
        var records = await _repository.GetStartedBetweenAsync(
            new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).AddHours(-14),
            new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).AddHours(14), cancellationToken).ConfigureAwait(false);
        // Sessions started before the envelope can still credit time to days inside the range
        // (long sessions crossing midnight repeatedly). Catch them by their end instant.
        var endedRecords = await _repository.GetEndedBetweenAsync(
            DayWindowStartUtc(from, zone), DayWindowStartUtc(to, zone), cancellationToken).ConfigureAwait(false);
        var mergedRecords = new Dictionary<string, SessionRecord>();
        foreach (var session in records.Concat(endedRecords))
        {
            mergedRecords.TryAdd(session.Id.ToText(), session);
        }
        var localized = mergedRecords.Values.Select(s => (Session: s, Local: TimeZoneInfo.ConvertTime(s.StartedAt, zone))).ToArray();
        var selected = localized.Where(s => range.Contains(DateOnly.FromDateTime(s.Local.DateTime))).ToArray();

        // Credited time is attributed per local day (midnight splits), not by start-day membership.
        var creditedByDay = new Dictionary<DateOnly, (long Work, long Break)>();
        foreach (var entry in localized)
        {
            if (entry.Session.Status is SessionStatus.Running or SessionStatus.Paused) continue;
            foreach (var (day, ticks) in SessionDayAttribution.DistributeTicks(entry.Session, zone))
            {
                var current = creditedByDay.TryGetValue(day, out var value) ? value : (Work: 0L, Break: 0L);
                creditedByDay[day] = entry.Session.Type == SessionType.Work
                    ? (current.Work + ticks, current.Break)
                    : (current.Work, current.Break + ticks);
            }
        }

        IEnumerable<DateOnly> DaysOf(ReportRange span)
        {
            for (var day = span.Start; day < span.End; day = day.AddDays(1))
            {
                yield return day;
            }
        }

        TimeSpan Credited(ReportRange span, SessionType type) => TimeSpan.FromTicks(DaysOf(span).Sum(day =>
            creditedByDay.TryGetValue(day, out var value) ? (type == SessionType.Work ? value.Work : value.Break) : 0L));

        var totals = ReportTotals.From(selected.Select(s => s.Session));

        // 2. Read imported historical focus. Rows under the native sentinel label mirror the
        //    sessions table (written back by import round trips); native time is already counted
        //    from the sessions, so mirrors are excluded to keep totals free of double counting.
        var historyRecords = _history is not null
            ? (await _history.GetBetweenAsync(from, to, cancellationToken).ConfigureAwait(false))
                .Where(h => h.Project != HistoricalFocusService.NativeProjectSentinel).ToArray()
            : [];
        var rangeHistory = historyRecords.Where(h => range.Contains(h.Date)).ToArray();
        var rangeHistoryDuration = rangeHistory.Aggregate(TimeSpan.Zero, (acc, h) => acc + h.Duration);

        // Historical focus adds directly to FocusTime without fabricating native sessions or distorting completion rate
        totals = totals with
        {
            FocusTime = Credited(range, SessionType.Work) + rangeHistoryDuration,
            BreakTime = Credited(range, SessionType.Break),
        };

        var buckets = new List<ReportBucket>();
        if (period == ReportPeriod.Weekly)
        {
            for (var day = range.Start; day < range.End; day = day.AddDays(1))
            {
                var dayCounts = ReportTotals.From(selected.Where(s => DateOnly.FromDateTime(s.Local.DateTime) == day).Select(s => s.Session));
                var dayHistoryTime = rangeHistory.Where(h => h.Date == day).Aggregate(TimeSpan.Zero, (acc, h) => acc + h.Duration);
                var dayCredit = creditedByDay.TryGetValue(day, out var credit) ? credit : (Work: 0L, Break: 0L);
                buckets.Add(new(day.ToString("yyyy-MM-dd"), dayCounts with
                {
                    FocusTime = TimeSpan.FromTicks(dayCredit.Work) + dayHistoryTime,
                    BreakTime = TimeSpan.FromTicks(dayCredit.Break),
                }));
            }
        }
        else if (period == ReportPeriod.Monthly)
        {
            // Monthly view: exactly 4 weekly buckets
            // Week 1: days 1–7
            // Week 2: days 8–14
            // Week 3: days 15–21
            // Week 4: days 22 through the final day of that month
            var weekRanges = new[]
            {
                new ReportRange(range.Start, range.Start.AddDays(7)),
                new ReportRange(range.Start.AddDays(7), range.Start.AddDays(14)),
                new ReportRange(range.Start.AddDays(14), range.Start.AddDays(21)),
                new ReportRange(range.Start.AddDays(21), range.End)
            };

            foreach (var slice in weekRanges)
            {
                var sliceCounts = ReportTotals.From(selected.Where(s => slice.Contains(DateOnly.FromDateTime(s.Local.DateTime))).Select(s => s.Session));
                var sliceHistoryTime = rangeHistory.Where(h => slice.Contains(h.Date)).Aggregate(TimeSpan.Zero, (acc, h) => acc + h.Duration);
                var sliceCredit = DaysOf(slice).Aggregate((0L, 0L), (acc, day) =>
                {
                    var credit = creditedByDay.TryGetValue(day, out var value) ? value : (Work: 0L, Break: 0L);
                    return (acc.Item1 + credit.Work, acc.Item2 + credit.Break);
                });
                buckets.Add(new($"{slice.Start:yyyy-MM-dd} – {slice.End.AddDays(-1):yyyy-MM-dd}", sliceCounts with
                {
                    FocusTime = TimeSpan.FromTicks(sliceCredit.Item1) + sliceHistoryTime,
                    BreakTime = TimeSpan.FromTicks(sliceCredit.Item2),
                }));
            }
        }
        else // Yearly: 12 monthly buckets across the calendar year (Jan through Dec)
        {
            for (int m = 1; m <= 12; m++)
            {
                var monthStart = new DateOnly(range.Start.Year, m, 1);
                var monthEnd = monthStart.AddMonths(1);
                var slice = new ReportRange(monthStart, monthEnd);
                var sliceCounts = ReportTotals.From(selected.Where(s => slice.Contains(DateOnly.FromDateTime(s.Local.DateTime))).Select(s => s.Session));
                var sliceHistoryTime = rangeHistory.Where(h => slice.Contains(h.Date)).Aggregate(TimeSpan.Zero, (acc, h) => acc + h.Duration);
                var sliceCredit = DaysOf(slice).Aggregate((0L, 0L), (acc, day) =>
                {
                    var credit = creditedByDay.TryGetValue(day, out var value) ? value : (Work: 0L, Break: 0L);
                    return (acc.Item1 + credit.Work, acc.Item2 + credit.Break);
                });
                buckets.Add(new(monthStart.ToString("yyyy-MM"), sliceCounts with
                {
                    FocusTime = TimeSpan.FromTicks(sliceCredit.Item1) + sliceHistoryTime,
                    BreakTime = TimeSpan.FromTicks(sliceCredit.Item2),
                }));
            }
        }

        var focus = selected.Where(s => s.Session.Type == SessionType.Work && s.Session.Status == SessionStatus.Completed)
            .GroupBy(s => s.Local.Hour / 3 * 3).Select(g => new FocusPeriod(g.Key, g.Count())).ToArray();
        var leading = focus.Length == 0 ? [] : focus.Where(p => p.CompletedWork == focus.Max(f => f.CompletedWork)).OrderBy(p => p.StartHour).ToArray();

        TimeSpan RangeTime(ReportRange span)
        {
            var credited = DaysOf(span).Aggregate((0L, 0L), (acc, day) =>
            {
                var credit = creditedByDay.TryGetValue(day, out var value) ? value : (Work: 0L, Break: 0L);
                return (acc.Item1 + credit.Work, acc.Item2 + credit.Break);
            });
            var hist = historyRecords.Where(h => span.Contains(h.Date)).Aggregate(TimeSpan.Zero, (acc, h) => acc + h.Duration);
            return TimeSpan.FromTicks(credited.Item1) + hist;
        }

        TimeSpan weekFocus = RangeTime(week);
        TimeSpan previousWeekFocus = RangeTime(previous);
        TimeSpan previousPeriodFocus = period == ReportPeriod.Weekly ? previousWeekFocus : RangeTime(prevPeriodRange);

        // 3. Streak statistics & Year eligibility across native sessions and imported focus days —
        //    computed from a cached whole-table projection (fix #7).
        var (streaks, earliestDate) = await GetStreakProjectionAsync(zone, cancellationToken).ConfigureAwait(false);

        bool isYearEligible = IsYearEligible(earliestDate, CurrentDate());

        cancellationToken.ThrowIfCancellationRequested();
        return new(period, range, zone, now, totals, buckets.AsReadOnly(), Array.AsReadOnly(leading),
            week, weekFocus, previousWeekFocus, streaks, previousPeriodFocus, isYearEligible, earliestDate);
    }

    /// <summary>The UTC instant at which the local <paramref name="day"/> begins.</summary>
    private static DateTimeOffset DayWindowStartUtc(DateOnly day, TimeZoneInfo zone) =>
        day == DateOnly.MinValue
            ? DateTimeOffset.MinValue
            : TodayService.NextDay(day.AddDays(-1), zone);

    /// <summary>
    /// The cached whole-table projection behind streaks and year eligibility: qualifying streak
    /// days and the earliest recorded date across native sessions and imported focus. Recomputed
    /// only when session data, history data, the zone, or the local day changes.
    /// </summary>
    private async Task<(StreakStatistics Streaks, DateOnly? EarliestDate)> GetStreakProjectionAsync(
        TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        long sessionVersion = _repository.DataVersion;
        long historyVersion = _history?.DataVersion ?? 0;
        DateOnly today = CurrentDate();
        var key = (sessionVersion, historyVersion, zone.Id, today);

        lock (_streakCacheGate)
        {
            if (_streakCacheKey == key && _streakCacheValue is { } cached)
            {
                return cached;
            }
        }

        var allRecords = await _repository.GetStartedBetweenAsync(
            DateTimeOffset.MinValue,
            DateTimeOffset.MaxValue,
            cancellationToken).ConfigureAwait(false);
        var allHistory = _history is not null
            ? (await _history.GetAllAsync(cancellationToken).ConfigureAwait(false))
                .Where(h => h.Project != HistoricalFocusService.NativeProjectSentinel).ToArray()
            : [];
        var qualifyingDates = allHistory.Where(h => h.Duration > TimeSpan.Zero || h.SourceHours > 0).Select(h => h.Date).Distinct();
        var streaks = StreakCalculator.Calculate(allRecords, qualifyingDates, today, zone);

        DateOnly? earliestNative = allRecords.Count > 0
            ? allRecords.Select(s => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.StartedAt, zone).DateTime)).Min()
            : null;
        DateOnly? earliestHistorical = allHistory.Length > 0
            ? allHistory.Where(h => h.Duration > TimeSpan.Zero || h.SourceHours > 0).Select(h => (DateOnly?)h.Date).Min()
            : null;
        DateOnly? earliestDate = (earliestNative, earliestHistorical) switch
        {
            ({ } n, { } h) => n < h ? n : h,
            ({ } n, null) => n,
            (null, { } h) => h,
            _ => null
        };

        var projection = (streaks, earliestDate);
        lock (_streakCacheGate)
        {
            _streakCacheKey = key;
            _streakCacheValue = projection;
            StreakComputationsForTesting++;
        }

        return projection;
    }
}
