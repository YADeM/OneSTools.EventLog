using System.Text.Json;
using Microsoft.Extensions.Logging;
using OneSTools.EventLog;
using OneSTools.EventLog.Exporter.Core;

using var sandbox = new Sandbox(Directory.CreateTempSubdirectory("live-test-"));
var folder = sandbox.Folder;
var file = Path.Combine(folder, "1.lgp");
File.WriteAllBytes(file, new byte[600]);
EventLogReaderSettings Settings(long id) => new()
{
    LogFolder = folder, LgpFileName = "1.lgp", ItemId = id, LgpStartPosition = id * 100
};
void Check(bool ok, string description)
{
    if (!ok) throw new Exception("FAIL " + description);
    Console.WriteLine("PASS " + description);
}

// Windows readers that omit FileShare.Delete block replacement. On Unix an open
// reader permits rename, so block the staging file instead. Release on the first
// actual failure, without relying on process startup or scheduler timing.
{
    var path = Path.Combine(folder, "stream-ci_beta.json");
    var next = path + "." + Environment.ProcessId + ".tmp";
    const string previous = """{"Pid":9460,"Id":7}""";
    File.WriteAllText(path, previous);
    IDisposable Block() => OperatingSystem.IsWindows()
        ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
        : new Sandbox(Directory.CreateDirectory(next));

    var warnings = new List<string>();
    var position = new EventLogPosition("20250302000000.lgp", 356, 0, 10);
    var status = new LiveStatus(folder, "ci_beta", (level, message) => warnings.Add($"{level} {message}"));
    using (Block())
        status.Write("reading", position);
    Check(warnings.Count == 2 && warnings[0].Contains("Debug health file retry") &&
        warnings[1].Contains("Warning health file failed") && warnings[1].Contains("HRESULT=0x") &&
        warnings[1].Contains("attempts=6") &&
        File.ReadAllText(path) == previous && !File.Exists(next),
        "persistent health lock preserves previous JSON and stops retrying");

    warnings.Clear();
    var blocker = Block();
    status = new LiveStatus(folder, "ci_beta", (level, message) =>
    {
        warnings.Add(message);
        if (warnings.Count == 1) blocker.Dispose();
    });
    status.Write("reading", position);
    var state = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
    Check(warnings.Count == 2 && warnings[0].Contains("health file retry") &&
        warnings[1].Contains("health file recovered") && warnings[1].Contains("attempts=2") &&
        state.GetProperty("Pid").GetInt32() == Environment.ProcessId &&
        state.GetProperty("Database").GetString() == "ci_beta" &&
        state.GetProperty("State").GetString() == "reading" &&
        state.GetProperty("FileName").GetString() == position.FileName &&
        state.GetProperty("Offset").GetInt64() == position.EndPosition &&
        state.GetProperty("Id").GetInt64() == position.Id && !File.Exists(next),
        "startup replaces stale PID and checkpoint after transient health lock");
}

// Exercise the exact Windows HRESULTs independently of the host filesystem.
foreach (var (code, failures) in new[] { (32, 1), (1175, 2), (1175, 6) })
{
    var messages = new List<string>();
    var path = Path.Combine(folder, "stream-probe.json");
    File.WriteAllText(path, "{}");
    var calls = 0;
    long now = 0;
    var status = new LiveStatus(folder, "probe", (level, text) => messages.Add($"{level} {text}"),
        (next, target) =>
        {
            Check(File.ReadAllText(target) == "{}", "original snapshot survives contention");
            now += 10;
            if (++calls <= failures) throw new IOException("PRIVATE", unchecked((int)0x80070000) | code);
            File.Replace(next, target, null);
        }, () => now);
    status.Write("writing", new EventLogPosition("1.lgp", 100, 0, 1));
    bool failed = failures == 6;
    var expected = Math.Min(6, failures + 1);
    Check(calls == expected && messages.Count == 2 &&
        messages[1].StartsWith(failed ? "Warning health file failed" : "Debug health file recovered") &&
        messages[1].Contains($"attempts={expected} elapsedMs={10 * expected}") &&
        messages.All(m => m.Contains($"HRESULT=0x8007{code:X4} stage=replace") && !m.Contains("PRIVATE")) &&
        (File.ReadAllText(path) == "{}") == failed && !File.Exists(path + "." + Environment.ProcessId + ".tmp"),
        $"Windows {code}, {expected} attempts, failed={failed}");

    now += 90000;
    status.CheckAge();
    status.CheckAge();
    Check(messages.Count(m => m.StartsWith("Warning health file stale")) == 1, "one stale alert");
    now += 900000;
    File.WriteAllText(path, "{}");
    status.Write("caught-up", null);
    Check(messages.Any(m => m.StartsWith("Information health file fresh")) &&
        messages.Any(m => m.Contains($"summary operations=2 retries={expected - 1} " +
            $"recoveredOnRetry={(failed ? 0 : 1)} failed={(failed ? 1 : 0)} consecutiveFailures=0")),
        "publication recovery and cumulative counters");
}

using (var cancel = new CancellationTokenSource(10000))
{
    var store = new Store();
    var delays = new List<int>();
    int attempts = 0, active = 0, peak = 0, resets = 0;
    var pump = new LivePump(null, store, "example", 2, ct =>
    {
        if (++attempts <= 5) throw new IOException("offline");
        return Task.FromResult(Settings(store.Rows.Count));
    }, () => resets++, folder)
    {
        Open = settings =>
        {
            peak = Math.Max(peak, ++active);
            return new Reader(settings.ItemId, () => active--);
        },
        Next = (reader, ct) =>
        {
            var id = ++((Reader)reader).Id;
            if (id == 7) throw new IOException("disconnect after recovery");
            return new EventLogItem { Id = id, EndPosition = id * 100, FileName = "1.lgp" };
        },
        Wait = (seconds, ct) =>
        {
            if (active != 0) throw new Exception("leaked reader");
            delays.Add(seconds);
            if (delays.Count == 8) cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    await pump.Run(cancel.Token);
    Check(store.Rows.SequenceEqual(new long[] {1,2,3,4,5,6}) && store.Writes == 4,
        "failure before commit and lost response after commit, no gap or replay");
    Check(delays.SequenceEqual(new[] {5,10,20,40,60,60,60,5}), "capped retries and reset after INSERT");
    Check(peak == 1 && active == 0 && resets == 8 && store.PeakWrites == 1,
        "only one reader and one in-flight INSERT, reader disposed before retry");
}

Check(!LivePump.Behind(folder, "1.lgp", 600) && !LivePump.Behind(folder, "1.lgp", 592) &&
      LivePump.Behind(folder, "1.lgp", 591), "idle file and eight-byte tolerance");
var later = Path.Combine(folder, "2.lgp");
File.WriteAllBytes(later, new byte[70]);
Check(!LivePump.Behind(folder, "1.lgp", 600), "ignore new header alone");
File.AppendAllText(later, "x");
Check(LivePump.Behind(folder, "1.lgp", 600), "notice a new segment");
File.Delete(later);

// The reader does not return until the independent probe or the safety deadline cancels it.
bool realTime = args.Contains("--real-time");
using (var cancel = new CancellationTokenSource(realTime ? 210000 : 5000))
{
    var clock = System.Diagnostics.Stopwatch.StartNew();
    int resets = 0, readers = 0;
    var store = new Store();
    var pump = new LivePump(null, store, "probe", 1, _ => Task.FromResult(Settings(6)), () => resets++, folder)
    {
        Open = _ => new Reader(6, () => readers--),
        Next = (_, ct) =>
        {
            readers++;
            Thread.Sleep(180);
            if (ct.IsCancellationRequested) throw new Exception("restart while idle");
            File.AppendAllText(file, "more than eight bytes");
            ct.WaitHandle.WaitOne();
            ct.ThrowIfCancellationRequested();
            return null;
        },
        Wait = (_, _) =>
        {
            if (readers != 0) throw new Exception("concurrent recovery");
            cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    if (!realTime)
    {
        pump.ProbeInterval = TimeSpan.FromMilliseconds(20);
        pump.StallInterval = TimeSpan.FromMilliseconds(70);
    }
    await Task.Run(() => pump.Run(cancel.Token));
    if (realTime)
        Check(clock.Elapsed.TotalSeconds >= 150 && clock.Elapsed.TotalSeconds < 205,
            $"watchdog with production intervals after {clock.Elapsed.TotalSeconds:F1} seconds");
    var status = File.ReadAllText(Path.Combine(folder, "stream-probe.json"));
    Check(resets == 1 && readers == 0 && status.Contains("progress-TimeoutException"),
        "quiet source stays open, growth without progress cancels a blocked reader");
}

foreach (bool insert in new[] {false, true})
{
    using var cancel = new CancellationTokenSource(5000);
    int resets = 0;
    var store = new Store { Block = insert };
    var pump = new LivePump(null, store, "timeout", 1, async ct =>
    {
        if (!insert) await Task.Delay(Timeout.Infinite, ct);
        return Settings(6);
    }, () => resets++)
    {
        PositionTimeout = TimeSpan.FromMilliseconds(100),
        InsertTimeout = TimeSpan.FromMilliseconds(100),
        Open = _ => new Reader(6, () => {}),
        Next = (_, _) => new EventLogItem { FileName = "1.lgp", EndPosition = 700, Id = 7 },
        Wait = (_, _) => { cancel.Cancel(); return Task.CompletedTask; }
    };
    await pump.Run(cancel.Token);
    Check(resets == 1 && store.Rows.Count == 0, (insert ? "INSERT" : "checkpoint") + " deadline");
}

using (var cancel = new CancellationTokenSource())
{
    int resets = 0;
    var pump = new LivePump(null, new Store(), "cancel", 1, _ => throw new IOException(), () => resets++);
    var running = pump.Run(cancel.Token);
    cancel.Cancel();
    await running.WaitAsync(TimeSpan.FromSeconds(2));
    Check(resets == 1, "shutdown interrupts retry delay");
}

sealed class Reader(long id, Action release) : IDisposable
{
    internal long Id = id;
    public void Dispose() => release();
}

sealed class Store : IEventLogStorage
{
    internal readonly List<long> Rows = new();
    internal int Writes, PeakWrites;
    internal bool Block;
    private int _active;
    public Task<EventLogPosition> ReadEventLogPositionAsync(CancellationToken ct) => throw new NotSupportedException();
    public async Task WriteEventLogDataAsync(List<EventLogItem> batch, CancellationToken ct)
    {
        PeakWrites = Math.Max(PeakWrites, ++_active);
        try
        {
            if (Block) await Task.Delay(Timeout.Infinite, ct);
            await Task.Yield();
            if (++Writes == 1) throw new IOException("before commit");
            Rows.AddRange(batch.Select(item => item.Id));
            if (Writes == 2) throw new IOException("lost response");
        }
        finally { _active--; }
    }
    public void Dispose() { }
}

sealed class Sandbox(DirectoryInfo directory) : IDisposable
{
    internal string Folder => directory.FullName;
    public void Dispose() => directory.Delete(true);
}
