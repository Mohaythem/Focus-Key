using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Tests.Sessions;

namespace FocusKey.Foundation.Tests.Sessions;

/// <summary>
/// Midnight-split attribution: credited time is distributed across local calendar days by
/// wall-clock overlap, conserving EffectiveDuration exactly (the repeal of the
/// "whole session belongs to its start day" policy).
/// </summary>
public sealed class SessionDayAttributionTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static void AssertConserved(SessionRecord session, TimeZoneInfo zone)
    {
        var days = SessionDayAttribution.DistributeTicks(session, zone);
        Assert.Equal(session.EffectiveDuration.Ticks, days.Sum(entry => entry.CreditTicks));
    }

    [Fact]
    public void FourHourSessionFrom2359_SplitsOneMinuteToStartDay()
    {
        // The documented example: 4 hours from 23:59 -> 1 minute to the old day, 3h59m to the new day.
        var start = new DateTimeOffset(2026, 9, 1, 23, 59, 0, TimeSpan.Zero);
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: start,
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(4));

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        Assert.Equal(2, days.Count);
        Assert.Equal(new DateOnly(2026, 9, 1), days[0].Day);
        Assert.Equal(TimeSpan.FromMinutes(1).Ticks, days[0].CreditTicks);
        Assert.Equal(new DateOnly(2026, 9, 2), days[1].Day);
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(59), TimeSpan.FromTicks(days[1].CreditTicks));
        AssertConserved(session, Utc);
    }

    [Fact]
    public void SessionWithinOneDay_CreditsEverythingToThatDay()
    {
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromMinutes(25),
            actualDuration: TimeSpan.FromMinutes(25));

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        var entry = Assert.Single(days);
        Assert.Equal(new DateOnly(2026, 9, 1), entry.Day);
        Assert.Equal(TimeSpan.FromMinutes(25).Ticks, entry.CreditTicks);
    }

    [Fact]
    public void SessionStartingExactlyAtMidnight_CreditsNothingToThePreviousDay()
    {
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 2, 0, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromMinutes(10),
            actualDuration: TimeSpan.FromMinutes(10));

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        var entry = Assert.Single(days);
        Assert.Equal(new DateOnly(2026, 9, 2), entry.Day);
    }

    [Fact]
    public void ThreeDaySession_SplitsByWallClockOverlap()
    {
        // 48h from 12:00 on day 1: 12h on day 1, 24h on day 2, 12h on day 3.
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(48),
            actualDuration: TimeSpan.FromHours(48));

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        Assert.Equal(3, days.Count);
        Assert.Equal(TimeSpan.FromHours(12).Ticks, days[0].CreditTicks);
        Assert.Equal(new DateOnly(2026, 9, 2), days[1].Day);
        Assert.Equal(TimeSpan.FromHours(24).Ticks, days[1].CreditTicks);
        Assert.Equal(TimeSpan.FromHours(12).Ticks, days[2].CreditTicks);
        AssertConserved(session, Utc);
    }

    [Fact]
    public void StoppedSession_KeepsOnlyCreditedTimeAcrossTheSplit()
    {
        // 4h planned from 23:00, stopped after 3h (ends 02:00): 1h old day, 2h new day.
        var session = TestSessions.Finished(
            SessionStatus.Stopped,
            startedAt: new DateTimeOffset(2026, 9, 1, 23, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(3));

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        Assert.Equal(2, days.Count);
        Assert.Equal(TimeSpan.FromHours(1).Ticks, days[0].CreditTicks);
        Assert.Equal(TimeSpan.FromHours(2).Ticks, days[1].CreditTicks);
        AssertConserved(session, Utc);
    }

    [Fact]
    public void StoppedFromPause_SplitsExactlyBecauseTheActiveRunFillsTheEnvelope()
    {
        // Real stored shape for stop-from-pause (StopCoreAsync sets ResumedAt = EndedAt = the
        // pause instant): ran 22:00 -> 01:00 (3h active, no pause before this one), paused at
        // 01:00, stopped from pause. The active run fills [StartedAt, EndedAt) exactly, so the
        // split is exact: 2h to Sep 1, 1h to Sep 2.
        var start = new DateTimeOffset(2026, 9, 1, 22, 0, 0, TimeSpan.Zero);
        var session = new SessionRecord
        {
            Id = SessionId.New(),
            Type = SessionType.Work,
            Status = SessionStatus.Stopped,
            StartedAt = start,
            ResumedAt = start.AddHours(3),
            PlannedDuration = TimeSpan.FromHours(4),
            AccumulatedActiveDuration = TimeSpan.FromHours(3),
            EndedAt = start.AddHours(3),
            CreatedAt = start,
        };

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        AssertConserved(session, Utc);
        Assert.Equal(2, days.Count);
        Assert.Equal(TimeSpan.FromHours(2).Ticks, days[0].CreditTicks);
        Assert.Equal(TimeSpan.FromHours(1).Ticks, days[1].CreditTicks);
    }

    [Fact]
    public void PausedAcrossMidnightThenContinued_TotalsAreConservedWithApproximatePlacement()
    {
        // Ran 22:00 -> 23:00 (1h, checkpointed), paused until 01:00, continued, stopped 02:00.
        // The first pause gap sits inside the lump envelope and its placement is not recoverable
        // from the stored facts, so the lump is spread proportionally; the total must still
        // equal EffectiveDuration (2h) exactly.
        var start = new DateTimeOffset(2026, 9, 1, 22, 0, 0, TimeSpan.Zero);
        var session = new SessionRecord
        {
            Id = SessionId.New(),
            Type = SessionType.Work,
            Status = SessionStatus.Stopped,
            StartedAt = start,
            ResumedAt = new DateTimeOffset(2026, 9, 2, 1, 0, 0, TimeSpan.Zero),
            PlannedDuration = TimeSpan.FromHours(4),
            AccumulatedActiveDuration = TimeSpan.FromHours(1),
            EndedAt = new DateTimeOffset(2026, 9, 2, 2, 0, 0, TimeSpan.Zero),
            CreatedAt = start,
        };

        var days = SessionDayAttribution.DistributeTicks(session, Utc);

        AssertConserved(session, Utc);
        Assert.Equal(2, days.Count);
        Assert.True(days[0].CreditTicks > 0);
        Assert.True(days[1].CreditTicks > 0);
    }

    [Fact]
    public void SessionAcrossDstSpringForward_UsesUtcOverlapSoTheShortDayIsShort()
    {
        // America/New_York, 2026-03-08: clocks jump 02:00 -> 03:00 (23-hour day).
        // Session 23:00 EST Mar 7 (= 04:00 UTC Mar 8) + 6h -> ends 06:00 EDT Mar 8 (10:00 UTC).
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var start = new DateTimeOffset(2026, 3, 8, 4, 0, 0, TimeSpan.Zero);
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: start,
            plannedDuration: TimeSpan.FromHours(6),
            actualDuration: TimeSpan.FromHours(6));

        var days = SessionDayAttribution.DistributeTicks(session, zone);

        Assert.Equal(2, days.Count);
        Assert.Equal(new DateOnly(2026, 3, 7), days[0].Day);
        Assert.Equal(TimeSpan.FromHours(1).Ticks, days[0].CreditTicks);
        Assert.Equal(new DateOnly(2026, 3, 8), days[1].Day);
        Assert.Equal(TimeSpan.FromHours(5).Ticks, days[1].CreditTicks);
        AssertConserved(session, zone);
    }

    [Fact]
    public void SessionAcrossDstFallBack_UsesUtcOverlapSoTheLongDayIsLong()
    {
        // America/New_York, 2026-11-01: clocks fall back 02:00 -> 01:00 (25-hour day).
        // Session 23:00 EDT Oct 31 (= 03:00 UTC Nov 1) + 6h -> ends 08:00 EST Nov 1 (13:00 UTC).
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var start = new DateTimeOffset(2026, 11, 1, 3, 0, 0, TimeSpan.Zero);
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: start,
            plannedDuration: TimeSpan.FromHours(6),
            actualDuration: TimeSpan.FromHours(6));

        var days = SessionDayAttribution.DistributeTicks(session, zone);

        Assert.Equal(2, days.Count);
        Assert.Equal(new DateOnly(2026, 10, 31), days[0].Day);
        Assert.Equal(TimeSpan.FromHours(1).Ticks, days[0].CreditTicks);
        Assert.Equal(new DateOnly(2026, 11, 1), days[1].Day);
        Assert.Equal(TimeSpan.FromHours(5).Ticks, days[1].CreditTicks);
        AssertConserved(session, zone);
    }

    [Fact]
    public void ZeroCreditInterruptedSession_AttributesNothing()
    {
        var session = TestSessions.Finished(
            SessionStatus.Interrupted,
            startedAt: new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromMinutes(30),
            actualDuration: TimeSpan.Zero);

        Assert.Empty(SessionDayAttribution.DistributeTicks(session, Utc));
    }

    [Fact]
    public void ActiveSession_AttributesNothing()
    {
        var session = TestSessions.Running(
            startedAt: new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromMinutes(30));

        Assert.Empty(SessionDayAttribution.DistributeTicks(session, Utc));
    }

    [Fact]
    public void CreditForDay_ReturnsOnlyThatDaysShare()
    {
        var session = TestSessions.Finished(
            SessionStatus.Completed,
            startedAt: new DateTimeOffset(2026, 9, 1, 23, 59, 0, TimeSpan.Zero),
            plannedDuration: TimeSpan.FromHours(4),
            actualDuration: TimeSpan.FromHours(4));

        Assert.Equal(TimeSpan.FromMinutes(1), SessionDayAttribution.CreditForDay(session, new DateOnly(2026, 9, 1), Utc));
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(59), SessionDayAttribution.CreditForDay(session, new DateOnly(2026, 9, 2), Utc));
        Assert.Equal(TimeSpan.Zero, SessionDayAttribution.CreditForDay(session, new DateOnly(2026, 9, 3), Utc));
    }
}
