using System.Text;
using Microsoft.Extensions.Logging;
using NodaTime;
using OneSTools.EventLog;
using OneSTools.EventLog.Exporter.Core;

const string first = "20250301000000.lgp";
const string second = "20250302000000.lgp";
const string third = "20250303000000.lgp";
const string header = "\uFEFF1CV8LOG(ver 2.0)\r\n00000000-0000-0000-0000-000000000000\r\n";

static string Record(string comment, string date = "20250301010000") =>
    "{" + date + ",N,\r\n{0,0},0,0,0,1,0,I,\"" + comment + "\",0,\r\n{\"U\"},\"\",0,0,0,1,0,\r\n{0}\r\n}";

static void Check(bool success, string description)
{
    if (!success) throw new Exception("FAIL " + description);
    Console.WriteLine("PASS " + description);
}

using var sandbox = new Sandbox();
string Source(string name) => Path.Combine(sandbox.Folder, name);
File.WriteAllText(Source("1Cv8.lgf"), "\uFEFF1CV8LOG(ver 2.0)\r\n{2,\"TEST\",1}");
EventLogReaderSettings Settings(bool live = true) => new()
{
    LogFolder = sandbox.Folder, LiveMode = live, ReadingTimeout = 100, TimeZone = DateTimeZone.Utc
};

async Task<EventLogReaderSettings> Resume(Store store, CancellationToken ct)
{
    var settings = Settings();
    var position = await store.ReadEventLogPositionAsync(ct);
    if (position != null)
    {
        settings.LgpFileName = position.FileName;
        settings.LgpStartPosition = position.EndPosition;
        settings.LgfStartPosition = position.LgfEndPosition;
        settings.ItemId = position.Id;
    }
    return settings;
}

foreach (bool reverse in new[] { false, true })
{
    var common = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    File.WriteAllText(Source(third), header + Record("C"));
    File.WriteAllText(Source(second), header + Record("B", "20250301000000"));
    File.WriteAllText(Source(first), header + Record("old", "20240201000000") + ",\r\n" + Record("A"));
    File.SetLastWriteTimeUtc(Source(first), reverse ? common.AddDays(2) : common);
    File.SetLastWriteTimeUtc(Source(second), reverse ? common.AddDays(1) : common);
    File.SetLastWriteTimeUtc(Source(third), common);
    var settings = Settings(false);
    settings.SkipEventsBeforeDate = new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    using var archive = new EventLogReader(settings);
    var comments = new List<string>();
    while (archive.ReadNextEventLogItem() is { } item && comments.Count < 4)
        comments.Add(item.Id + item.Comment);
    Check(comments.SequenceEqual(new[] { "1A", "2B", "3C" }),
        "archive filters event dates and reads consecutive names with " + (reverse ? "reversed" : "equal") + " mtimes");
}

static bool TimedOut(EventLogReader reader)
{
    try { reader.ReadNextEventLogItem(); }
    catch (EventLogReaderTimeoutException) { return true; }
    return false;
}

foreach (var name in new[] { first, second, third }) File.Delete(Source(name));
using (var empty = new EventLogReader(Settings(false)))
    Check(empty.ReadNextEventLogItem() == null && empty.LgpFileName == "", "empty archive");

using (var live = new EventLogReader(Settings()))
{
    Check(TimedOut(live) && live.LgpFileName == "", "wait for first live file");
    File.WriteAllText(Source(first), header + Record("1"));
    Check(live.ReadNextEventLogItem().Comment == "1", "discover file after empty start");
    File.WriteAllText(Source(second), header);
    Check(TimedOut(live), "new header waits for data");
    File.AppendAllText(Source(second), Record("2"));
    Check(live.ReadNextEventLogItem().Comment == "2", "read data appended after new header");
}

File.WriteAllText(Source(first), header + Record("1") + ",\r\n" + Record("2"));
File.WriteAllText(Source(second), header + "{20240101010000,N}");
File.WriteAllText(Source(third), header + Record("4", "20240101010000"));
using (var cancel = new CancellationTokenSource(5000))
{
    var writes = new List<string>();
    var store = new Store();
    store.Inserted = batch =>
    {
        writes.Add(string.Join(",", batch.Select(item => item.FileName == second ? item.Event : item.Comment)));
        if (batch.Any(item => item.FileName == third)) cancel.Cancel();
        if (batch.Any(item => item.FileName == second)) throw new IOException("lost response after commit");
    };
    int retries = 0;
    var pump = new LivePump(null, store, "example", 100, ct => Resume(store, ct), () => retries++)
    {
        Wait = (_, _) =>
        {
            if (retries > 1) cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    await pump.Run(cancel.Token);
    Check(writes.SequenceEqual(new[] { "1,2", "EventLogExporter.ReadError", "4" }) && retries == 1 && store.PeakWrites == 1
        && store.Rows.Select(item => item.Id).SequenceEqual(new long[] { 1, 2, 3, 4 }),
        "resume once after a lost response on an error marker with reversed event time");
}

foreach (var stale in new[] { first, second, "" })
{
    using var cancel = new CancellationTokenSource(5000);
    var store = new Store();
    store.Inserted = _ =>
    {
        if (store.Rows.Count > 1) cancel.Cancel();
    };
    int opened = 0, retries = 0;
    var pump = new LivePump(null, store, "example", 1, _ =>
    {
        var settings = Settings();
        settings.LgpFileName = retries == 0 ? second : stale;
        settings.LgpStartPosition = 0;
        return Task.FromResult(settings);
    }, () => retries++)
    {
        Open = settings =>
        {
            opened++;
            return new EventLogReader(settings);
        },
        Next = (reader, ct) =>
        {
            if (store.Rows.Count == 1 && retries == 0) throw new IOException("lost connection");
            return ((EventLogReader)reader).ReadNextEventLogItem(ct);
        },
        Wait = (_, _) =>
        {
            if (retries == 2) cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    await pump.Run(cancel.Token);
    Check(retries == 2 && opened == 1 && store.Rows.Count == 1 && store.Rows[0].FileName == second,
        "refuse to rewind confirmed progress on recovery from " + (stale == "" ? "missing position" : stale));
}

foreach (bool live in new[] { true, false })
{
    string previous = header + Record("previous");
    string pending = Record("pending");
    File.WriteAllText(Source(first), previous + ",\r\n" + pending[..^1]);
    var settings = Settings(live);
    settings.ItemId = 12;
    settings.LgpFileName = first;
    settings.LgpStartPosition = Encoding.UTF8.GetByteCount(previous) + 1;
    using var reader = new EventLogReader(settings);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Check(TimedOut(reader) && reader.LgpFileName == first && watch.ElapsedMilliseconds >= 50,
        "wait on partial record before switching segments, live=" + live);
    File.AppendAllText(Source(first), "}");
    var item = reader.ReadNextEventLogItem();
    Check(item.Id == 13 && item.Comment == "pending" && reader.ReadNextEventLogItem().FileName == second,
        "finish partial record once after legacy offset, live=" + live);
}

File.WriteAllText(Source(first), header + Record("1"));
using (var cancel = new CancellationTokenSource(5000))
{
    var store = new Store();
    var log = new Log();
    long original = new FileInfo(Source(first)).Length;
    store.Inserted = batch =>
    {
        if (batch.Single().FileName == second) File.AppendAllText(Source(first), ",\r\n" + Record("late-payload"));
        if (batch.Single().FileName == third) cancel.Cancel();
    };
    var pump = new LivePump(log, store, "example", 1, _ => Task.FromResult(Settings()), () => cancel.Cancel());
    await pump.Run(cancel.Token);
    Check(store.Rows.Select(item => item.FileName).SequenceEqual(new[] { first, second, third })
        && log.Warnings.Count == 1 && log.Warnings[0].Contains(first) && log.Warnings[0].Contains(original.ToString())
        && log.Warnings[0].Contains(new FileInfo(Source(first)).Length.ToString())
        && !log.Warnings[0].Contains("late-payload"), "diagnose late growth without disclosing data or rewinding");
}

File.WriteAllText(Source(first), header + Record("1"));
using (var reader = new EventLogReader(Settings()))
{
    var initial = reader.ReadNextEventLogItem();
    File.WriteAllText(Source(first), header);
    bool rejected = false;
    try { reader.ReadNextEventLogItem(); }
    catch (IOException) { rejected = true; }
    Check(initial.Id == 1 && rejected && reader.LgpFileName == first,
        "refuse to switch at a truncated boundary");
}

File.WriteAllText(Source(first), header + Record("1"));
File.WriteAllText(Source(second), header + "unknown boundary\r\n");
using (var cancel = new CancellationTokenSource(5000))
{
    var store = new Store { Inserted = _ => { } };
    var pump = new LivePump(null, store, "example", 100, _ => Task.FromResult(Settings()), () => cancel.Cancel());
    await pump.Run(cancel.Token);
    Check(store.Rows.Count == 1 && store.Rows[0].FileName == first,
        "flush a complete segment even if the next one cannot be read");
}

foreach (var invalid in new[]
{
    new EventLogItem { FileName = first, EndPosition = 200, Id = 3 },
    new EventLogItem { FileName = second, EndPosition = 100, Id = 3 },
    new EventLogItem { FileName = third, EndPosition = 70, Id = 2 }
})
{
    using var cancel = new CancellationTokenSource(5000);
    var store = new Store { Inserted = _ => cancel.Cancel() };
    var pump = new LivePump(null, store, "example", 1, _ =>
    {
        var settings = Settings();
        settings.LgpFileName = second;
        settings.LgpStartPosition = 100;
        settings.ItemId = 2;
        return Task.FromResult(settings);
    }, () => cancel.Cancel())
    {
        Open = _ => store,
        Next = (_, _) => invalid
    };
    await pump.Run(cancel.Token);
    Check(store.PeakWrites == 0, "reject a repeated coordinate or Id before INSERT for " + invalid.FileName);
}

foreach (var name in new[] { first, second, third }) File.Delete(Source(name));
using (var cancel = new CancellationTokenSource(5000))
{
    var settings = Settings();
    settings.ReadingTimeout = 500;
    using var reader = new EventLogReader(settings);
    var create = Task.Run(async () =>
    {
        await Task.Delay(25);
        File.WriteAllText(Source(first), header + Record("arrived"));
    });
    var arrived = reader.ReadNextEventLogItem(cancel.Token);
    await create;
    Check(arrived?.Comment == "arrived", "notice the first file during a pending read before reporting timeout");
}

File.WriteAllText(Source(first), header + Record("one"));
File.WriteAllText(Source(second), header + Record("two") + "bad boundary\r\n");
using (var cancel = new CancellationTokenSource(5000))
{
    var log = new Log();
    int retries = 0;
    var store = new Store
    {
        Inserted = rows =>
        {
            if (rows.Single().FileName != second) return;
            File.AppendAllText(Source(first), ",\r\n" + Record("late"));
            throw new IOException("lost response after commit");
        }
    };
    var pump = new LivePump(log, store, "example", 1, ct => Resume(store, ct), () => retries++)
    {
        Wait = (_, _) =>
        {
            if (retries == 5) cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    await pump.Run(cancel.Token);
    Check(retries == 5 && store.Rows.Select(i => i.Comment).SequenceEqual(new[] { "one", "two" }) &&
        log.Warnings.Count(message => message.Contains("Closed LGP " + first)) == 1,
        "report late growth once even if reading fails immediately on every reconnect");
}

foreach (bool rotate in new[] { false, true })
{
    File.WriteAllText(Source(first), header + Record("old", "20240202000000"));
    if (rotate) File.WriteAllText(Source(second), header + Record("now"));
    else File.Delete(Source(second));
    using var cancel = new CancellationTokenSource(5000);
    int retries = 0;
    var store = new Store { Inserted = _ => cancel.Cancel() };
    var pump = new LivePump(null, store, "example", 1, async ct =>
    {
        var settings = await Resume(store, ct);
        settings.ReadingTimeout = 10;
        settings.SkipEventsBeforeDate = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return settings;
    }, () => retries++)
    {
        ProbeInterval = TimeSpan.FromMilliseconds(10),
        StallInterval = TimeSpan.FromMilliseconds(40),
        Wait = (_, _) =>
        {
            if (retries == 5) cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    var append = rotate ? Task.CompletedTask : Task.Run(async () =>
    {
        await Task.Delay(200);
        File.AppendAllText(Source(first), ",\r\n" + Record("now"));
    });
    await pump.Run(cancel.Token);
    await append;
    Check(retries == 0 && store.Rows.Count == 1 && store.Rows[0].Comment == "now" && store.Rows[0].Id == 1 &&
        store.Rows[0].FileName == (rotate ? second : first), "date filter followed by " + (rotate ? "rotation" : "append"));
}

File.Delete(Source(second));
using (var cancel = new CancellationTokenSource(5000))
{
    var parts = Record("SPLIT").Split("SPLIT");
    long end;
    using (var file = File.Create(Source(first)))
    {
        file.Write(Encoding.UTF8.GetBytes(header + parts[0]));
        var chunk = Encoding.UTF8.GetBytes(new string('я', 32768));
        for (int i = 0; i < 256; i++) file.Write(chunk);
        file.Write(Encoding.UTF8.GetBytes("{20250301000000,N,1,2,3,4,5,6,7,\"\"}}}" + parts[1]));
        end = file.Position;
        file.Write(Encoding.UTF8.GetBytes(",\r\n" + Record("last")));
    }
    int retries = 0;
    var store = new Store
    {
        Inserted = rows =>
        {
            if (rows.Single().Event == "EventLogExporter.ReadError") throw new IOException("lost response after commit");
            cancel.Cancel();
        }
    };
    var pump = new LivePump(null, store, "example", 1, ct => Resume(store, ct), () => retries++)
    {
        Wait = (_, _) =>
        {
            if (retries > 1) cancel.Cancel();
            return Task.CompletedTask;
        }
    };
    await pump.Run(cancel.Token);
    Check(retries == 1 && store.Rows.Count == 2 && store.Rows[0].Id == 1 &&
        store.Rows[0].FileName == first && store.Rows[0].EndPosition == end &&
        store.Rows[0].Comment == $"code=RecordTooLarge start={Encoding.UTF8.GetByteCount(header)} end={end}" &&
        store.Rows[1] is { Id: 2, Comment: "last" },
        "one committed marker and recovery after an oversized quoted fragment");
}

sealed class Sandbox : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rotation-");
    public string Folder => _directory.FullName;
    public void Dispose() => _directory.Delete(true);
}

sealed class Store : IEventLogStorage
{
    public readonly List<EventLogItem> Rows = new();
    public Action<List<EventLogItem>> Inserted;
    public int PeakWrites;
    private int _active;

    public Task<EventLogPosition> ReadEventLogPositionAsync(CancellationToken ct)
    {
        var last = Rows.LastOrDefault();
        return Task.FromResult(last == null ? null :
            new EventLogPosition(last.FileName, last.EndPosition, last.LgfEndPosition, last.Id));
    }

    public async Task WriteEventLogDataAsync(List<EventLogItem> batch, CancellationToken ct)
    {
        PeakWrites = Math.Max(PeakWrites, ++_active);
        try
        {
            await Task.Yield();
            Rows.AddRange(batch);
            Inserted(batch);
        }
        finally { _active--; }
    }

    public void Dispose() { }
}

sealed class Log : ILogger
{
    internal readonly List<string> Warnings = new();
    public bool IsEnabled(LogLevel level) => true;
    public IDisposable BeginScope<TState>(TState state) => throw new NotSupportedException();
    void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception error,
        Func<TState, Exception, string> format)
    {
        if (level == LogLevel.Warning) Warnings.Add(format(state, error));
    }
}
