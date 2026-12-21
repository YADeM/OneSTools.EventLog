using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text;
using OneSTools.EventLog;
using OneSTools.EventLog.Exporter.Core;
using OneSTools.EventLog.Exporter.Manager;

await RetryAndDiagnostics();
await Task.WhenAll(MissingAndLocked(), ReplaceAndRecover(), ManagerLifecycle(), LockedStartAndTargetCollision(),
    DisposeDuringNotification(), MissingScalars());
Console.WriteLine("PASS cluster retry, diagnostics, lock, snapshot recovery, five workers, target handoff, disposal, missing fields");

static async Task RetryAndDiagnostics()
{
    using var cluster = new Cluster();
    var original = Cluster.List("One", "Two", "Three", "Four", "Five");
    cluster.Replace(original);
    var messages = new List<string>();
    var opens = 0;
    Func<string, Stream> open = File.OpenRead;
    var list = new ClusterList(cluster.Folder, cluster.Templates,
        (level, text) => messages.Add($"{level} {text}"), path => { opens++; return open(path); });
    Task<bool> Poll() => list.RefreshAsync(CancellationToken.None);
    Check(await Poll() && list.InfoBases.Count == 5, "Start with five sources");
    var stable = list.InfoBases;
    File.Delete(cluster.FilePath);
    open = path =>
    {
        try { return File.OpenRead(path); }
        catch (FileNotFoundException)
        {
            cluster.Replace(Cluster.List("Other"));
            throw;
        }
    };
    Check(await Poll() && opens == 3 && messages.First().Contains("stage=open-missing") &&
        messages.Last().Contains("recovered attempts=2") &&
        messages.All(m => m.StartsWith("Debug")) && list.InfoBases == stable,
        "Fresh handle must not count as two confirmations");
    open = File.OpenRead;
    File.WriteAllBytes(cluster.FilePath, new byte[] { 0xff, 0xfe, 0xff });
    Check(!await Poll() && messages.Last().Contains("stage=decode") && list.InfoBases == stable,
        "Invalid UTF-8 keeps last good snapshot");
    cluster.Replace(Cluster.List("Other"));
    Check(await Poll() && list.InfoBases == stable && messages.Last().Contains("failedPolls=1"),
        "Invalid read reset pending confirmation");
    cluster.Replace(original);
    Check(await Poll(), "Original sources");

    foreach (var (data, stage) in new[] {
        ("{0,0,{0}", "parse"), ("{0,0,{1,{..,0,0,0,0,\"PRIVATE\"}}}", "validate")
    })
    {
        cluster.Replace(data);
        Check(!await Poll() && messages.Last().Contains("stage=" + stage) && list.InfoBases == stable,
            "Malformed snapshot " + stage);
    }

    cluster.Replace(original);
    open = _ => throw new UnauthorizedAccessException("PRIVATE");
    int before = opens;
    Check(!await Poll() && !await Poll() && opens == before + 2 && list.InfoBases == stable &&
        messages.Count(m => m.Contains("stage=open-denied")) == 1 &&
        messages.Last().StartsWith("Warning") && messages.Last().Contains("lastGoodAgeMs="),
        "Persistent denial warns once without a fast retry");
    open = File.OpenRead;
    Check(await Poll() && messages.Last().StartsWith("Information") && messages.Last().Contains("failedPolls=4"),
        "Recovery accounts for all failed polls");

    before = opens;
    open = path => opens == before + 1 ? new GrowingStream(Encoding.UTF8.GetBytes(original)) : File.OpenRead(path);
    Check(await Poll() && opens == before + 2 && messages.Last().Contains("stage=changed-length"),
        "Changed size retries with a fresh handle");
    open = _ => throw new IOException("PRIVATE", unchecked((int)0x80070020));
    before = opens;
    Check(!await Poll() && opens == before + 2 && messages.Last().Contains("stage=open-locked") &&
        messages.Last().Contains("attempts=2") && messages.All(m => !m.Contains("PRIVATE")) &&
        list.InfoBases == stable, "Locked registry and redacted diagnostics");
    Check(!await Poll() && opens == before + 3, "No repeated fast retry during continuing outage");
    open = File.OpenRead;
    Check(await Poll(), "Lock released");
    using var cancel = new CancellationTokenSource();
    open = _ => { cancel.Cancel(); throw new FileNotFoundException(); };
    try { await list.RefreshAsync(cancel.Token); throw new Exception("Retry ignored cancellation"); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    open = File.OpenRead;
    cluster.Replace(Cluster.List("Other"));
    Check(await Poll() && list.InfoBases == stable && await Poll() && list.InfoBases.Count == 1,
        "Two valid checks required after recovery");
}

static async Task MissingScalars()
{
    using var cluster = new Cluster();
    cluster.Replace(Cluster.List("One", "Two"));
    using var watcher = new ClstWatcher(cluster.Folder, cluster.Templates);
    Check(watcher.InfoBases.Count == 2, "Initial list for missing field checks");
    foreach (var broken in new[] { "{,,{0}}", "{0,0,{0},}", "{0,0,{1,{id0,0,0,0,  ,\"Other\"}}}" })
    {
        cluster.Replace(broken);
        await Task.Delay(2500);
        Check(watcher.InfoBases.Values.Select(v => v.Name).Order().SequenceEqual(new[] { "One", "Two" }),
            "Missing field replaced active sources");
    }

    cluster.Replace("{0,0,{1,{id0,\"\",{},0,0,\"Other\"}},\"\",{} }");
    await WaitUntil(() => watcher.InfoBases.Count == 1 && watcher.InfoBases.Values.Single().Name == "Other",
        "Quoted empty fields and empty lists must remain valid");
}

static async Task MissingAndLocked()
{
    using var cluster = new Cluster();
    using var watcher = new ClstWatcher(cluster.Folder, cluster.Templates);
    var added = new ConcurrentQueue<string>();
    watcher.InfoBasesAdded += (_, e) => added.Enqueue(e.DataBaseName);
    Check(watcher.InfoBases.Count == 0, "No snapshot before the list exists");

    using (var locked = new FileStream(cluster.FilePath, FileMode.Create, FileAccess.Write, FileShare.None))
    {
        using var writer = new StreamWriter(locked);
        writer.Write(Cluster.List("One", "Two", "Three", "Four", "Five"));
        writer.Flush();
        using var blocked = new ClstWatcher(cluster.Folder, cluster.Templates);
        await Task.Delay(1200);
        Check(blocked.InfoBases.Count == 0 && watcher.InfoBases.Count == 0, "Locked file was published");
    }

    await WaitUntil(() => watcher.InfoBases.Count == 5 && added.Count == 5, "Unlock without a new write");
    Check(added.Order().SequenceEqual(new[] { "dst_Five", "dst_Four", "dst_One", "dst_Three", "dst_Two" }),
        "Each database must be added once using the first matching template");
}

static async Task DisposeDuringNotification()
{
    using var cluster = new Cluster();
    using var watcher = new ClstWatcher(cluster.Folder, cluster.Templates);
    var events = new ConcurrentQueue<string>();
    watcher.InfoBasesAdded += (_, e) =>
    {
        events.Enqueue(e.Name);
        watcher.Dispose();
    };
    cluster.Replace(Cluster.List("First", "Second"));
    await WaitUntil(() => !events.IsEmpty, "First notification");
    await Task.Delay(150);
    Check(events.Count == 1, "The disposed watcher sent additional notifications");
}

static async Task ReplaceAndRecover()
{
    using var cluster = new Cluster();
    File.WriteAllText(cluster.FilePath, Cluster.List("One", "Two"));
    using var watcher = new ClstWatcher(cluster.Folder, cluster.Templates);
    var events = new ConcurrentQueue<string>();
    watcher.InfoBasesAdded += (_, e) => events.Enqueue("+" + e.Name);
    watcher.InfoBasesDeleted += (_, e) => events.Enqueue("-" + e.Name);
    var original = watcher.InfoBases;
    Check(original.Count == 2, "Initial list");

    foreach (var broken in new[]
    {
        "{0,0,{\"0, 23020}01\" ,,00}}", "{0,0,{,0\"0},0 0\"}}", "{0,0,{0}",
        "{0,0,{0,{id0,0,0,0,0,\"One\"}}}", "{0,0,{-1}}",
        "{0,0,{1,{id0,0,0}}}", "{0,0,{1,{id0,0,0,0,0,\"unterminated}}}",
        "{0,0,{2,{id0,0,0,0,0,\"One\"},{id0,0,0,0,0,\"Duplicate\"}}}", ""
    })
    {
        File.WriteAllText(cluster.FilePath, broken);
        await Task.Delay(2200);
        Check(watcher.InfoBases.Count == 2 && events.IsEmpty, "Invalid snapshot changed the active set");
    }

    File.Delete(cluster.FilePath);
    await Task.Delay(1300);
    Check(watcher.InfoBases.Count == 2 && events.IsEmpty, "Missing list removed active sources");
    var replacement = "\uFEFF{0,0,{2,{id0,0,{0},0,0,\"Renamed\",\"}\"\"{\"},\n"
        + "{id1,0,0,0,0,\"Two\"}}, {\"примечание\"}}";
    cluster.Replace(replacement);
    await WaitUntil(() => events.Count >= 2, "Rename after an atomic replacement");
    cluster.Replace(replacement);
    await Task.Delay(2300);
    Check(events.SequenceEqual(new[] { "-One", "+Renamed" }), "Rename and repeated snapshot");
    Check(original.Values.Any(v => v.Name == "One"), "Previous snapshot was mutated");

    cluster.Replace(Cluster.List());
    await WaitUntil(() => watcher.InfoBases.Count == 0 && events.Count == 4, "Valid empty list");
    watcher.Dispose();
    cluster.Replace(replacement);
    await Task.Delay(1300);
    Check(events.Count == 4, "Notifications after disposal");
}

static async Task ManagerLifecycle()
{
    using var cluster = new Cluster();
    using var services = new ServiceCollection().BuildServiceProvider();
    using var manager = new LocalManager(cluster.Folder, services);
    await manager.StartAsync(CancellationToken.None);
    var list = Cluster.List("One", "Two", "Three", "Four", "Five");
    cluster.Replace(list);
    await Task.Delay(1500);
    Check(manager.Events.IsEmpty, "A worker started before its LGF existed");
    cluster.CreateJournals(5);
    await WaitUntil(() => manager.Events.Count >= 5, "Start five workers when the LGFs arrive");
    Check(manager.Events.Order().SequenceEqual(new[] { "+Five", "+Four", "+One", "+Three", "+Two" }),
        "Each worker must be started once");

    using (var locked = new FileStream(cluster.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        await Task.Delay(1300);
    File.WriteAllText(cluster.FilePath, "{0,0,{0}");
    await Task.Delay(2300);
    File.Delete(cluster.FilePath);
    await Task.Delay(1300);
    Check(manager.Events.Count == 5, "Last good workers were interrupted");
    cluster.Replace(Cluster.List("Renamed", "Two", "Three", "Four", "Five"));
    await WaitUntil(() => manager.Events.Count >= 7, "Rename should replace the worker");
    Check(manager.Events.Skip(5).SequenceEqual(new[] { "-One", "+Renamed" }),
        "Replacement started before the previous worker stopped");
    cluster.Replace(Cluster.List("Renamed", "Two", "Three", "Four", "Five"));
    await Task.Delay(2300);
    Check(manager.Events.Count == 7, "Repeated update restarted a worker");
    File.Delete(cluster.FilePath);
    using var timeout = new CancellationTokenSource(3000);
    await manager.StopAsync(timeout.Token);
    Check(manager.Events.Count == 12 && !timeout.IsCancellationRequested, "Shutdown must drain all workers");
}

static async Task LockedStartAndTargetCollision()
{
    using var cluster = new Cluster();
    cluster.CreateJournals(6);
    cluster.Replace(Cluster.List("A-B", "Two", "Three", "Four", "Five", "A_B"));
    using var services = new ServiceCollection().BuildServiceProvider();
    using var manager = new LocalManager(cluster.Folder, services);
    using (var locked = new FileStream(cluster.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        await manager.StartAsync(CancellationToken.None);
        await Task.Delay(1300);
        Check(manager.Events.IsEmpty, "A locked cluster list started workers");
    }
    await WaitUntil(() => manager.Events.Count >= 5, "Start after unlock without another write");
    await Task.Delay(1200);
    Check(manager.Events.Count == 5 && manager.Events.Contains("+A-B"), "Normalized target collision");
    // The previously blocked path may take the target only after its old owner exits.
    cluster.Replace(Cluster.ListStartingAt(1, "Two", "Three", "Four", "Five", "A_B"));
    await WaitUntil(() => manager.Events.Count >= 7, "Previously blocked target was never started");
    Check(manager.Events.Skip(5).SequenceEqual(new[] { "-A-B", "+A_B" }), "Target workers overlapped");
    using var timeout = new CancellationTokenSource(3000);
    await manager.StopAsync(timeout.Token);
    Check(manager.Events.Count == 12 && !timeout.IsCancellationRequested, "Shutdown after target handoff");
}

static async Task WaitUntil(Func<bool> ready, string message)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    while (!ready())
    {
        Check(!timeout.IsCancellationRequested, message);
        await Task.Delay(25);
    }
}

static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
}

sealed class GrowingStream(byte[] content) : MemoryStream(content)
{
    private int _checks;
    public override long Length => base.Length + _checks++;
}

sealed class Cluster : IDisposable
{
    public string Folder { get; } = Directory.CreateTempSubdirectory().FullName;
    public string FilePath => Path.Combine(Folder, "1CV8Clst.lst");
    public List<TemplateItem> Templates { get; } = new()
    {
        new() { Mask = ".*", Template = "dst_[IBNAME]" },
        new() { Mask = ".*", Template = "other" }
    };

    public static string List(params string[] names) => ListStartingAt(0, names);

    public static string ListStartingAt(int firstId, params string[] names)
    {
        var records = names.Select((name, i) => $",{{id{firstId + i},0,0,0,0,\"{name}\"}}");
        return "{0,0,{" + names.Length + string.Concat(records) + "}}";
    }

    public void CreateJournals(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Folder, "id" + i, "1Cv8Log"));
            File.WriteAllText(Path.Combine(folder.FullName, "1Cv8.lgf"), "");
        }
    }

    public void Replace(string text)
    {
        var next = FilePath + ".next";
        File.WriteAllText(next, text);
        File.Move(next, FilePath, overwrite: true);
    }

    public void Dispose() => Directory.Delete(Folder, true);
}

sealed class LocalManager : ExportersManager
{
    public readonly ConcurrentQueue<string> Events = new();

    public LocalManager(string folder, IServiceProvider services)
        : base(null, services, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Manager:ClstFolders:0:Folder"] = folder,
            ["Manager:ClstFolders:0:Templates:0:Mask"] = ".*",
            ["Manager:ClstFolders:0:Templates:0:Template"] = "[IBNAME]",
            ["Exporter:StorageType"] = "ClickHouse",
            ["ClickHouse:ConnectionString"] = "unused"
        }).Build()) { }

    protected override IEventLogStorage GetStorage(string database) => new Storage(database, Events);

    sealed class Storage(string database, ConcurrentQueue<string> events) : IEventLogStorage
    {
        public async Task<EventLogPosition> ReadEventLogPositionAsync(CancellationToken token)
        {
            events.Enqueue("+" + database);
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException();
            }
            finally
            {
                await Task.Delay(150);
                events.Enqueue("-" + database);
            }
        }

        public Task WriteEventLogDataAsync(List<EventLogItem> items, CancellationToken token) =>
            throw new InvalidOperationException();

        public void Dispose() { }
    }
}
