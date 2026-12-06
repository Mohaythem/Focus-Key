using System.Diagnostics;
using FocusKey.Foundation.Data;
using FocusKey.Foundation.Sessions;
using FocusKey.Foundation.Today;
using Microsoft.Data.Sqlite;

namespace FocusKey.Foundation.Tests.Sessions;

public sealed class ForcedProcessRecoveryTests
{
    [Fact]
    public async Task ActualChildProcessKillPreservesWorkAndBreakBeforeAndAfterDeadline()
    {
        // Each child owns a separate database. Run the independent kill scenarios together.
        await Task.WhenAll(
            VerifyAsync(SessionType.Work, false), VerifyAsync(SessionType.Break, false),
            VerifyAsync(SessionType.Work, true), VerifyAsync(SessionType.Break, true));
    }

    private static async Task VerifyAsync(SessionType type, bool restartAfterDeadline)
    {
        using var temp = new TempDirectory();
        var repositoryRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (repositoryRoot is not null && !File.Exists(Path.Combine(repositoryRoot.FullName, "FocusKey.slnx")))
            repositoryRoot = repositoryRoot.Parent;
        Assert.NotNull(repositoryRoot);
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string harness = Path.Combine(repositoryRoot.FullName, "tests", "FocusKey.ProcessHarness", "bin", configuration,
            "net10.0", "FocusKey.ProcessHarness.dll");
        Assert.True(File.Exists(harness), "Build the process harness through the test project reference.");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(harness);
        start.ArgumentList.Add(temp.Path);
        start.ArgumentList.Add(type.ToString());
        start.ArgumentList.Add(restartAfterDeadline ? "45" : "180");
        using var child = Process.Start(start)!;
        try
        {
            string? ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.StartsWith("READY ", ready);
            var id = SessionId.Parse(ready![6..]);
            var connections = new SqliteConnectionFactory(Path.Combine(temp.Path, "focus_key.db"));
            var repo = new SqliteSessionRepository(connections);
            Assert.Equal(SessionStatus.Running, (await repo.GetAsync(id))!.Status);
            string? saved = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.StartsWith("CHECKPOINT ", saved);
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var persisted = (await repo.GetAsync(id))!;
            Assert.Equal(SessionStatus.Running, persisted.Status);
            Assert.True(persisted.AccumulatedActiveDuration >= TimeSpan.FromSeconds(30));
            if (restartAfterDeadline)
            {
                TimeSpan wait = persisted.PlannedEndAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100);
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
            }
            start.ArgumentList[2] = "recover";
            using var restart = Process.Start(start)!;
            string? recoveryJson = await restart.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await restart.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(0, restart.ExitCode);
            using var recoveryOutput = System.Text.Json.JsonDocument.Parse(recoveryJson!);
            Assert.Equal("Interrupted", recoveryOutput.RootElement.GetProperty("Kind").GetString());
            var recovered = (await repo.GetAsync(id))!;
            Assert.Equal(persisted.AccumulatedActiveDuration, recovered.EffectiveDuration);
            Assert.Equal(persisted.ResumedAt, recovered.EndedAt);
            Assert.Equal(id.ToText(), recoveryOutput.RootElement.GetProperty("Id").GetString());
            for (int i = 0; i < 3; i++)
                Assert.Equal(SessionRecoveryKind.NoActiveSession, (await new SessionRecovery(repo).RecoverStartupAsync()).Kind);
            var day = await new TodayService(repo).ReadAsync();
            Assert.Contains(day.Sessions, row => row.Id == id && row.Status == SessionStatus.Interrupted);
            using var connection = connections.OpenConnection();
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", check.ExecuteScalar());
            check.CommandText = "SELECT count(*) FROM sessions;";
            Assert.Equal(1L, check.ExecuteScalar());
            SqliteConnection.ClearPool(connection);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }
}
