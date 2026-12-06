namespace FocusKey.Foundation.Settings;

/// <summary>Persistence boundary for the single durable application settings record.</summary>
public interface ISettingsRepository
{
    /// <summary>
    /// Strict load: a persisted value that cannot be parsed for its field throws
    /// <see cref="InvalidDataException"/> instead of being silently replaced. Two fields carry
    /// built-in fallbacks even here — shortcut strings and the time format revert to their
    /// defaults without throwing. Kept for callers that must observe corruption (tests,
    /// verification); the application uses <see cref="LoadWithRecoveryAsync"/>.
    /// </summary>
    Task<ApplicationSettings> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovering load: invalid persisted fields individually revert to their defaults while every
    /// valid field is preserved, the database is backed up before the repair is written back, and
    /// the repaired fields are reported. A missing authoritative record still throws — that is a
    /// structural failure, not a corrupt value.
    /// </summary>
    Task<SettingsLoadOutcome> LoadWithRecoveryAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default);
}
