namespace FocusKey.Foundation.Sessions;

public enum DurationUnit { Seconds, Minutes, Hours }

/// <summary>Quick controls accept positive whole seconds up to 24 hours.</summary>
public static class SessionDurationAdjustment
{
    public static readonly TimeSpan Step = TimeSpan.FromMinutes(5);
    public static TimeSpan StepFor(DurationUnit unit) => unit switch
    {
        DurationUnit.Seconds => TimeSpan.FromSeconds(1),
        DurationUnit.Minutes => TimeSpan.FromMinutes(1),
        DurationUnit.Hours => TimeSpan.FromHours(1),
        _ => throw new ArgumentOutOfRangeException(nameof(unit))
    };
    public static bool IsValid(TimeSpan duration) => duration >= TimeSpan.FromSeconds(1) &&
        duration <= TimeSpan.FromHours(24) && duration.Ticks % TimeSpan.TicksPerSecond == 0;

    public static void Validate(TimeSpan duration)
    {
        if (!IsValid(duration)) throw new ArgumentOutOfRangeException(nameof(duration));
    }

    public static void ValidateDirection(int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
    }
}
