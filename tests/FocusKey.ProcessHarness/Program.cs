using FocusKey.Foundation.Data;
using FocusKey.Foundation.Sessions;

// Test-only process. Never resolve application paths or open the user's database.
if (args.Length != 3) throw new ArgumentException("<isolated directory> <Work|Break> <planned seconds>");
string root = Path.GetFullPath(args[0]);
string allowed = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "focus-key-tests")) + Path.DirectorySeparatorChar;
if (!root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Expected isolated test root.");
Directory.CreateDirectory(root);
var connections = new SqliteConnectionFactory(Path.Combine(root, "focus_key.db"));
new DatabaseBootstrapper(connections).Initialize();
var repository = new SqliteSessionRepository(connections);
var sessions = new SessionCoordinator(repository);
var recovery = await sessions.InitializeAsync();
if (args[1] == "recover")
{
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        Kind = recovery.Kind.ToString(), Id = recovery.Session?.Id.ToText(),
        RecordedSeconds = recovery.Session?.EffectiveDuration.TotalSeconds,
    }));
    return;
}
using var completion = new CompletionCoordinator(sessions, _ => Task.CompletedTask,
    error => Console.Error.WriteLine(error));
var duration = TimeSpan.FromSeconds(int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
var started = await completion.StartAsync(Enum.Parse<SessionType>(args[1]), duration);
Console.WriteLine("READY " + started.Id.ToText());
while (true)
{
    await Task.Delay(TimeSpan.FromSeconds(1));
    var saved = await repository.GetAsync(started.Id);
    if (saved!.AccumulatedActiveDuration >= CompletionCoordinator.CheckpointInterval)
    {
        Console.WriteLine("CHECKPOINT " + saved.AccumulatedActiveDuration.TotalSeconds);
        break;
    }
}
// The parent deliberately kills this process. No graceful shutdown is invoked.
await Task.Delay(Timeout.InfiniteTimeSpan);
