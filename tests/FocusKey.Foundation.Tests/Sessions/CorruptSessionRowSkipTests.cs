using FocusKey.Foundation.Data;
using FocusKey.Foundation.Sessions;
using Microsoft.Data.Sqlite;

namespace FocusKey.Foundation.Tests.Sessions;

/// <summary>
/// Corrupt-session-row skip (fix #3): a listing read skips a stored row that survived SQLite's
/// CHECK constraints but fails application parsing, instead of failing whole pages. Single-record
/// reads and writes stay strict.
/// </summary>
public sealed class CorruptSessionRowSkipTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 10, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ListingReads_SkipTheCorruptRowAndReturnTheValidOnes()
    {
        using var fixture = new Fixture();
        var validA = Completed(Start);
        var validB = Completed(Start.AddMinutes(30));
        await fixture.Repository.AddAsync(validA);
        await fixture.Repository.AddAsync(validB);
        // CHECK constraints only verify the text length, so impossible-but-28-char timestamps
        // can be stored externally and fail application parsing.
        fixture.Corrupt($"UPDATE sessions SET started_at_utc = '2026-99-99T99:99:99.9999999Z', ended_at_utc = '2026-99-99T99:99:99.9999999Z' WHERE id = '{validB.Id.ToText()}';");

        var started = await fixture.Repository.GetStartedBetweenAsync(
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        Assert.Equal([validA.Id], started.Select(s => s.Id));

        var ended = await fixture.Repository.GetEndedBetweenAsync(
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        Assert.Equal([validA.Id], ended.Select(s => s.Id));
    }

    [Fact]
    public async Task CorruptActiveRow_IsSkippedSoReadsDoNotFail()
    {
        using var fixture = new Fixture();
        var running = TestSessions.Running(startedAt: Start, plannedDuration: TimeSpan.FromMinutes(30));
        await fixture.Repository.AddAsync(running);
        fixture.Corrupt($"UPDATE sessions SET resumed_at_utc = '2026-99-99T99:99:99.9999999Z' WHERE id = '{running.Id.ToText()}';");

        Assert.Null(await fixture.Repository.GetActiveAsync());
        Assert.Null(await fixture.Repository.GetRunningAsync());
    }

    [Fact]
    public async Task SingleRecordRead_StaysStrict()
    {
        using var fixture = new Fixture();
        var session = Completed(Start);
        await fixture.Repository.AddAsync(session);
        fixture.Corrupt($"UPDATE sessions SET started_at_utc = '2026-99-99T99:99:99.9999999Z' WHERE id = '{session.Id.ToText()}';");

        await Assert.ThrowsAsync<FormatException>(() => fixture.Repository.GetAsync(session.Id));
    }

    private static SessionRecord Completed(DateTimeOffset start) => TestSessions.Finished(
        SessionStatus.Completed,
        startedAt: start,
        plannedDuration: TimeSpan.FromMinutes(25),
        actualDuration: TimeSpan.FromMinutes(25));

    private sealed class Fixture : IDisposable
    {
        public TempDirectory Directory { get; } = new();
        public SqliteConnectionFactory Connections { get; }
        public SqliteSessionRepository Repository { get; }

        public Fixture()
        {
            Connections = new SqliteConnectionFactory(Path.Combine(Directory.Path, "focus_key.db"));
            new DatabaseBootstrapper(Connections).Initialize();
            Repository = new SqliteSessionRepository(Connections);
        }

        public void Corrupt(string sql)
        {
            // Simulated external corruption bypasses the schema's CHECK constraints, exactly like
            // an external tool writing a corrupt value would.
            using SqliteConnection connection = Connections.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA ignore_check_constraints = ON; {sql}; PRAGMA ignore_check_constraints = OFF;";
            command.ExecuteNonQuery();
        }

        public void Dispose() => Directory.Dispose();
    }
}
