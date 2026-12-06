namespace FocusKey.Foundation.Sessions;

/// <summary>
/// Splits one terminal session's credited time across local calendar days by wall-clock overlap.
/// A 4-hour session that starts 23:59 credits 1 minute to the start day and 3h59m to the next day.
/// Attribution is computed at read time from the stored UTC facts, so it applies retroactively to
/// every stored session without any data migration, and the per-day amounts always conserve the
/// session's <see cref="SessionRecord.EffectiveDuration"/>.
/// </summary>
/// <remarks>
/// <para>
/// The stored record distinguishes two intervals. The final active leg
/// [<see cref="SessionRecord.ResumedAt"/>, <see cref="SessionRecord.EndedAt"/>) is known to be
/// continuously active, so its overlap with each day is exact. Everything before
/// <see cref="SessionRecord.ResumedAt"/> is the sealed checkpoint lump
/// <see cref="SessionRecord.AccumulatedActiveDuration"/> whose envelope is
/// [<see cref="SessionRecord.StartedAt"/>, <see cref="SessionRecord.ResumedAt"/>); because each
/// checkpoint advances <c>ResumedAt</c> by the exact seconds it seals, a session that never paused
/// fills that envelope completely and splits exactly. When the session paused, the pause gaps sit
/// somewhere inside the envelope and cannot be recovered from the stored facts, so the lump is
/// spread proportionally to each day's wall-clock share of the envelope. Totals stay conserved in
/// every case; only the day placement of pause time is approximate.
/// </para>
/// <para>
/// Day windows are derived with <see cref="Today.TodayService.NextDay"/>, so skipped (invalid) and
/// ambiguous local midnights — including DST shift days — are handled by the same single source of
/// truth the daily views already use. Overlaps are computed on absolute UTC ticks, so a 23-hour or
/// 25-hour local day credits exactly the wall-clock time that fell inside it.
/// </para>
/// </remarks>
public static class SessionDayAttribution
{
    /// <summary>
    /// Returns every local day the terminal session credited time to, with the exact credited
    /// ticks per day. Days with zero credit are omitted. The values sum to
    /// <see cref="SessionRecord.EffectiveDuration"/> exactly.
    /// </summary>
    public static IReadOnlyList<(DateOnly Day, long CreditTicks)> DistributeTicks(SessionRecord session, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(zone);

        if (!IsTerminal(session) || session.EffectiveDuration <= TimeSpan.Zero)
        {
            return [];
        }

        long effectiveTicks = session.EffectiveDuration.Ticks;
        long legStartTicks = session.ResumedAt.UtcTicks;
        long endTicks = session.EndedAt!.Value.UtcTicks;
        long finalLegTicks = Math.Max(0, endTicks - legStartTicks);
        long lumpTicks = Math.Max(0, session.AccumulatedActiveDuration.Ticks);

        // The sealed lump's envelope is [StartedAt, ResumedAt) — but a session stopped while paused
        // overwrites ResumedAt with the pause instant (EndedAt), collapsing that envelope to zero
        // even though the lump is positive. Clamp the envelope end to the session end so the lump
        // always has a span to distribute over; for a stop-from-pause record the true active run
        // [StartedAt, EndedAt) fills that envelope exactly, so the split stays exact.
        long envelopeEndTicks = Math.Min(legStartTicks, endTicks);
        long envelopeTicks = Math.Max(0, envelopeEndTicks - session.StartedAt.UtcTicks);
        if (envelopeTicks == 0 && lumpTicks > 0)
        {
            envelopeEndTicks = endTicks;
            envelopeTicks = Math.Max(0, endTicks - session.StartedAt.UtcTicks);
        }

        var days = new List<(DateOnly Day, long CreditTicks)>();
        long distributedFinal = 0;
        long distributedLump = 0;

        if (envelopeTicks > 0 || finalLegTicks > 0)
        {
            long spanStartTicks = envelopeTicks > 0 ? session.StartedAt.UtcTicks : legStartTicks;
            DateOnly day = LocalDay(new DateTimeOffset(spanStartTicks, TimeSpan.Zero), zone);
            long windowStart = DayWindowStartUtc(day, zone);
            long spanEndTicks = Math.Max(endTicks, legStartTicks);

            // Guard against a pathological zone that reports a non-advancing midnight, and against
            // the last representable day (DateOnly.MaxValue.AddDays(1) would throw).
            int safety = 0;
            while (windowStart < spanEndTicks && safety++ < 400_000)
            {
                long windowEnd = day == DateOnly.MaxValue
                    ? DateTimeOffset.MaxValue.UtcTicks
                    : DayWindowStartUtc(day.AddDays(1), zone);
                long overlap = Math.Min(spanEndTicks, windowEnd) - Math.Max(spanStartTicks, windowStart);
                if (overlap > 0)
                {
                    long lumpShare = 0;
                    if (lumpTicks > 0 && envelopeTicks > 0)
                    {
                        long lumpOverlap = Math.Min(envelopeEndTicks, windowEnd) - Math.Max(spanStartTicks, windowStart);
                        lumpOverlap = Math.Max(0, Math.Min(lumpOverlap, envelopeTicks));
                        lumpShare = (long)((decimal)lumpOverlap * lumpTicks / envelopeTicks);
                        distributedLump += lumpShare;
                    }

                    long finalShare = Math.Max(0, Math.Min(endTicks, windowEnd) - Math.Max(legStartTicks, windowStart));
                    finalShare = Math.Min(finalShare, finalLegTicks - distributedFinal);
                    distributedFinal += finalShare;

                    long credit = lumpShare + finalShare;
                    if (credit > 0)
                    {
                        days.Add((day, credit));
                    }
                }

                day = day.AddDays(1);
                windowStart = windowEnd;
            }
        }

        // Exact whole-second checkpoints make lumpTicks == envelopeTicks for pauseless sessions, so
        // the remainder below is zero there. For paused sessions the per-day integer scaling can
        // drop a few ticks; hand them out one tick at a time, cyclically in chronological order,
        // so the lump total is conserved exactly.
        long lumpRemainder = lumpTicks - distributedLump;
        if (lumpRemainder != 0 && days.Count > 0)
        {
            long step = lumpRemainder > 0 ? 1 : -1;
            int index = 0;
            while (distributedLump != lumpTicks)
            {
                int slot = index % days.Count;
                days[slot] = (days[slot].Day, days[slot].CreditTicks + step);
                distributedLump += step;
                index++;
            }
        }

        // Defensive conservation: clamp the total to EffectiveDuration. Engine-written records
        // always satisfy Accumulated + finalLeg == EffectiveDuration (the engine caps pause legs
        // at the remaining plan), so this path only fires for records written outside the engine;
        // the clamp never drives a day negative.
        long distributed = days.Sum(entry => entry.CreditTicks);
        if (distributed != effectiveTicks && days.Count > 0)
        {
            long delta = effectiveTicks - distributed;
            int index = days.Count - 1;
            days[index] = (days[index].Day, Math.Max(0, days[index].CreditTicks + delta));
        }

        return days
            .Where(entry => entry.CreditTicks > 0)
            .ToArray();
    }

    /// <summary>The credited time a terminal session contributes to one local calendar day.</summary>
    public static TimeSpan CreditForDay(SessionRecord session, DateOnly day, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(zone);

        foreach (var (creditedDay, ticks) in DistributeTicks(session, zone))
        {
            if (creditedDay == day)
            {
                return TimeSpan.FromTicks(ticks);
            }
        }

        return TimeSpan.Zero;
    }

    /// <summary>The local days a terminal session credited time to.</summary>
    public static IReadOnlyList<DateOnly> CreditedDays(SessionRecord session, TimeZoneInfo zone) =>
        DistributeTicks(session, zone).Select(entry => entry.Day).ToArray();

    /// <summary>Only terminal records carry credited time; Running/Paused sessions credit nothing yet.</summary>
    private static bool IsTerminal(SessionRecord session) =>
        session.Status is not (SessionStatus.Running or SessionStatus.Paused) && session.EndedAt is not null;

    private static DateOnly LocalDay(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>The UTC instant at which the local <paramref name="day"/> begins.</summary>
    private static long DayWindowStartUtc(DateOnly day, TimeZoneInfo zone)
    {
        if (day == DateOnly.MinValue)
        {
            return DateTimeOffset.MinValue.UtcTicks;
        }

        if (day == DateOnly.MaxValue)
        {
            return DateTimeOffset.MaxValue.UtcTicks;
        }

        return Today.TodayService.NextDay(day.AddDays(-1), zone).UtcTicks;
    }
}
