using System.Text;
using NodaTime;
using OneSTools.EventLog;
using OneSTools.EventLog.Exporter.Core;
using OneSTools.EventLog.Exporter.Core.ClickHouse;

const string first = "20250301000000.lgp";
const string second = "20250302000000.lgp";
const string header = "\uFEFF1CV8LOG(ver 2.0)\r\n";
const string prefix = header + "00000000-0000-0000-0000-000000000000\r\n";

static string Record(string comment) =>
    "{20250301120000,N,\r\n{0,0},0,0,0,1,1,I,\"" + comment + "\",0,\r\n{\"U\"},\"\",0,0,0,1,0,\r\n{0}\r\n}";

static void Check(bool success, string reason)
{
    if (!success) throw new Exception(reason);
}

var folder = Directory.CreateTempSubdirectory("live-integration-");
string Source(string file) => Path.Combine(folder.FullName, file);
var table = new Table();

async Task ExportUntil(CheckpointMode mode, string lastComment)
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var settings = new EventLogExporterSettings
    {
        LogFolder = folder.FullName,
        TimeZone = DateTimeZone.Utc,
        CheckpointMode = mode,
        Portion = 100
    };
    using var exporter = new EventLogExporter(settings, new Storage(table, lastComment, stop));
    await exporter.StartAsync(stop.Token);
    Check(table.Rows.LastOrDefault()?.Comment == lastComment, "Missing event " + lastComment);
}

try
{
    var before = prefix + Record("начало") + ",\r\n";
    var damaged = before + "{20250301000000,N,\"omitted\"}";
    var rotated = prefix + Record("rotated");
    File.WriteAllText(Source("1Cv8.lgf"), header + "{4,\"_$Job$_.Finish\",1}");
    File.WriteAllText(Source(first), damaged);
    File.WriteAllText(Source(second), rotated);
    var timestamp = new DateTime(2025, 3, 2, 0, 0, 0, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(Source(first), timestamp);
    File.SetLastWriteTimeUtc(Source(second), timestamp);

    await ExportUntil(CheckpointMode.Validate, "rotated");
    Check(table.Rows.Count == 3 && table.Rows[0].Comment == "начало", "Expected one diagnostic between events");
    var marker = table.Rows[1];
    long start = Encoding.UTF8.GetByteCount(before);
    long end = Encoding.UTF8.GetByteCount(damaged);
    Check(marker.Event == "EventLogExporter.ReadError" && marker.Severity == "Ошибка" &&
        marker.Comment == $"code=InvalidRecord start={start} end={end}" &&
        marker.FileName == first && marker.EndPosition == end, "Unsafe or misplaced diagnostic");
    Check(table.Rows[2].FileName == second && table.Rows[2].EndPosition == Encoding.UTF8.GetByteCount(rotated),
        "Missing rotated file checkpoint");

    File.AppendAllText(Source(second), ",\r\n" + Record("restart"));
    await ExportUntil(CheckpointMode.Require, "restart");
    Check(table.Checkpoints.SequenceEqual(new long[] { 0, 2, 3 }), "Expected checkpoint reload after loss and restart");
    Check(table.Inserts.SequenceEqual(new[] { 2, 1, 1 }), "Expected separate inserts at rotation and restart");
    Check(table.Rows.Select(row => row.Id).SequenceEqual(new long[] { 1, 2, 3, 4 }) &&
        table.Rows[3].Event == "Фоновое задание.Успешное завершение" &&
        table.Rows[3].EndPosition == new FileInfo(Source(second)).Length, "Incorrect restart at saved LGF/LGP position");
    Console.WriteLine("PASS live export, lost INSERT reply, diagnostic, rotation and strict restart");
}
finally
{
    folder.Delete(true);
}

sealed class Table
{
    public readonly List<EventLogItem> Rows = new();
    public readonly List<int> Inserts = new();
    public readonly List<long> Checkpoints = new();
}

// Use the public live ClickHouse path with an in-memory implementation of both storage operations.
sealed class Storage(Table table, string lastComment, CancellationTokenSource stop)
    : ClickHouseStorage("Database=demo;"), IEventLogStorage
{
    Task<EventLogPosition> IEventLogStorage.ReadEventLogPositionAsync(CancellationToken token)
    {
        var row = table.Rows.LastOrDefault();
        table.Checkpoints.Add(row?.Id ?? 0);
        return Task.FromResult(row == null ? null :
            new EventLogPosition(row.FileName, row.EndPosition, row.LgfEndPosition, row.Id));
    }

    Task IEventLogStorage.WriteEventLogDataAsync(List<EventLogItem> batch, CancellationToken token)
    {
        table.Rows.AddRange(batch);
        table.Inserts.Add(batch.Count);
        if (table.Inserts.Count == 1) throw new IOException("Reply lost after commit");
        if (batch.Last().Comment == lastComment) stop.Cancel();
        return Task.CompletedTask;
    }
}
