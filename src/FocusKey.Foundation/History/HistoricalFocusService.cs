using System.Globalization;
using FocusKey.Foundation.Sessions;

namespace FocusKey.Foundation.History;

public sealed class HistoricalFocusService(
    IHistoricalFocusRepository historyRepository,
    ISessionRepository sessionRepository,
    Func<TimeZoneInfo>? localTimeZone = null)
{
    private readonly IHistoricalFocusRepository _history = historyRepository ?? throw new ArgumentNullException(nameof(historyRepository));
    private readonly ISessionRepository _sessions = sessionRepository ?? throw new ArgumentNullException(nameof(sessionRepository));
    private readonly Func<TimeZoneInfo> _zone = localTimeZone ?? (() => TimeZoneInfo.Local);

    public event Action? HistoryChanged;

    /// <summary>
    /// The project label under which the app's own native session time is exported. Exporting
    /// native sessions under their own label — instead of merging them into imported rows — is
    /// what makes an export→import round trip idempotent: each store's rows map back only to
    /// that store, so re-importing an export can never inflate report totals. Reports exclude
    /// this label from imported-history aggregation because native time is already counted from
    /// the sessions table itself.
    /// </summary>
    /// <remarks>
    /// KNOWN TRADE-OFFS, documented deliberately:
    /// 1. COLLISION: a genuine external history project named exactly
    ///    <see cref="NativeProjectSentinel"/> is indistinguishable from a native mirror. It would
    ///    be skipped on export (vanishing from the backup file) and excluded from report totals.
    ///    The label was chosen to be implausible as a user project; treat it as reserved.
    /// 2. NO RETROACTIVE REPAIR: databases holding pre-fix merged rows (empty-project rows that
    ///    already sum imported + native time from the old export loop) are NOT repaired by this
    ///    version — re-importing such an old file stores the merged value as imported time and
    ///    keeps totals inflated. No data migration was part of this fix.
    /// </remarks>
    public const string NativeProjectSentinel = "Focus Key (app sessions)";

    public async Task<CsvImportResult> ImportWebsiteCsvAsync(string csvContent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(csvContent);

        var parseResult = WebsiteHistoryCsv.Parse(csvContent);
        if (!parseResult.Success)
        {
            return new CsvImportResult(
                Success: false,
                RowsFound: parseResult.TotalRowsFound,
                NewRecords: 0,
                UpdatedRecords: 0,
                DuplicateRecords: 0,
                InvalidRows: parseResult.InvalidRows,
                TotalImportedHours: 0,
                ErrorMessage: parseResult.ErrorMessage);
        }

        var result = await _history.ImportAsync(
            parseResult.ValidEntries,
            parseResult.TotalRowsFound,
            parseResult.InvalidRows,
            parseResult.DuplicateRows,
            cancellationToken).ConfigureAwait(false);

        if (result.Success && (result.NewRecords > 0 || result.UpdatedRecords > 0))
        {
            HistoryChanged?.Invoke();
        }

        return result;
    }

    public async Task<string> ExportWebsiteCsvAsync(CancellationToken cancellationToken = default)
    {
        TimeZoneInfo zone = _zone();

        // 1. Fetch all native sessions and group credited work time by local calendar date.
        var sessions = await _sessions.GetStartedBetweenAsync(
            DateTimeOffset.MinValue,
            DateTimeOffset.MaxValue,
            cancellationToken).ConfigureAwait(false);

        var nativeFocusByDate = sessions
            .Where(s => s.Type == SessionType.Work && s.Status != SessionStatus.Running)
            .GroupBy(s => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.StartedAt, zone).DateTime))
            .ToDictionary(
                g => g.Key,
                g => g.Aggregate(TimeSpan.Zero, (acc, s) => acc + s.EffectiveDuration));

        // 2. Fetch all historical focus records. Rows already carrying the native sentinel label
        //    are mirrors written back by a previous import; native time is re-derived below, so
        //    mirrors are never re-exported (which would create in-file duplicate conflicts).
        var historical = await _history.GetAllAsync(cancellationToken).ConfigureAwait(false);

        var exportList = new List<DailyFocusExportRecord>();
        foreach (var rec in historical)
        {
            if (string.Equals(rec.Project, NativeProjectSentinel, StringComparison.Ordinal)) continue;
            exportList.Add(new DailyFocusExportRecord(rec.Date, rec.Project, rec.Duration));
        }

        // 3. Native sessions go out under the sentinel label, never summed into imported rows.
        foreach (var kvp in nativeFocusByDate)
        {
            if (kvp.Value <= TimeSpan.Zero) continue;
            exportList.Add(new DailyFocusExportRecord(kvp.Key, NativeProjectSentinel, kvp.Value));
        }

        return WebsiteHistoryCsv.Export(exportList);
    }
}
