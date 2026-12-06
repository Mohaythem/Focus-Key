using FocusKey.Foundation.Sessions;

namespace FocusKey.Foundation.Settings;

/// <summary>Application boundary for validated whole-record and individual settings updates.</summary>
public sealed class SettingsService(ISettingsRepository repository, Func<string?>? createBackup = null)
{
    private readonly ISettingsRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly Func<string?>? _createBackup = createBackup;
    private readonly SemaphoreSlim _updates = new(1, 1);

    /// <summary>
    /// The most recent load that had to repair corrupt persisted values, or null when the current
    /// settings loaded cleanly. Retained after the repair so the UI can surface a one-time notice.
    /// </summary>
    public SettingsLoadOutcome? LastRecovery { get; private set; }

    public async Task<ApplicationSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        SettingsLoadOutcome outcome = await _repository.LoadWithRecoveryAsync(cancellationToken).ConfigureAwait(false);
        if (outcome.RepairedFields.Count > 0)
        {
            LastRecovery = outcome;
        }

        return outcome.Settings;
    }

    /// <summary>
    /// Restores every setting to its default value, taking a database backup first. Returns the
    /// backup path, or null when the backup could not be created (the restore still proceeds —
    /// the defaults are valid values).
    /// </summary>
    public async Task<string?> RestoreDefaultsWithBackupAsync(CancellationToken cancellationToken = default)
    {
        string? backupPath = _createBackup?.Invoke();
        await SaveAsync(ApplicationSettings.Default, cancellationToken).ConfigureAwait(false);
        LastRecovery = null;
        return backupPath;
    }

    public async Task SaveAsync(ApplicationSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        await _updates.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await _repository.SaveAsync(settings, cancellationToken).ConfigureAwait(false); }
        finally { _updates.Release(); }
    }

    public Task<ApplicationSettings> UpdateWorkDurationAsync(TimeSpan value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { WorkDuration = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateBreakDurationAsync(TimeSpan value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { BreakDuration = value }, cancellationToken);

    /// <summary>Apply a relative timer edit to the latest saved value under the settings write gate.</summary>
    public Task<ApplicationSettings> AdjustDurationAsync(SessionType type, int direction, DurationUnit unit,
        CancellationToken cancellationToken = default)
    {
        SessionDurationAdjustment.ValidateDirection(direction);
        if (type is not (SessionType.Work or SessionType.Break)) throw new ArgumentOutOfRangeException(nameof(type));
        TimeSpan step = SessionDurationAdjustment.StepFor(unit) * direction;
        return UpdateAsync(current =>
        {
            TimeSpan value = (type == SessionType.Work ? current.WorkDuration : current.BreakDuration) + step;
            // At a limit, leave the saved value unchanged rather than write an invalid duration.
            if (!SessionDurationAdjustment.IsValid(value)) return current;
            return type == SessionType.Work ? current with { WorkDuration = value } : current with { BreakDuration = value };
        }, cancellationToken);
    }
    public Task<ApplicationSettings> UpdateAppearanceAsync(Appearance value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { Appearance = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateContrastAsync(Contrast value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { Contrast = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateWorkColorAsync(HexColor value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { WorkColor = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateBreakColorAsync(HexColor value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { BreakColor = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateLightThemeAsync(ThemeConfiguration value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { LightTheme = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateDarkThemeAsync(ThemeConfiguration value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { DarkTheme = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateSessionSoundsEnabledAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { SessionSoundsEnabled = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateStartSoundEnabledAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { StartSoundEnabled = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateCompletionSoundEnabledAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { CompletionSoundEnabled = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateActivityCollapsedAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { ActivityCollapsed = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateGlobalShortcutAsync(GlobalShortcut value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { GlobalShortcut = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateMainWindowShortcutAsync(GlobalShortcut value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { MainWindowShortcut = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateTimeFormatAsync(TimeFormat value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { TimeFormat = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateOverlayPositionAsync(int? x, int? y, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { OverlayPositionX = x, OverlayPositionY = y }, cancellationToken);
    public Task<ApplicationSettings> ResetOverlayPositionAsync(CancellationToken cancellationToken = default) =>
        UpdateOverlayPositionAsync(null, null, cancellationToken);
    public Task<ApplicationSettings> UpdateAppearanceExpandedAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { AppearanceExpanded = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateShortcutsExpandedAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { ShortcutsExpanded = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateAdvancedExpandedAsync(bool value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { AdvancedExpanded = value }, cancellationToken);
    public Task<ApplicationSettings> UpdateUiScalePercentAsync(int value, CancellationToken cancellationToken = default) =>
        UpdateAsync(current => current with { UiScalePercent = value }, cancellationToken);

    private async Task<ApplicationSettings> UpdateAsync(
        Func<ApplicationSettings, ApplicationSettings> change, CancellationToken cancellationToken)
    {
        await _updates.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ApplicationSettings updated = change(await _repository.LoadAsync(cancellationToken).ConfigureAwait(false));
            updated.Validate();
            await _repository.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally { _updates.Release(); }
    }
}
