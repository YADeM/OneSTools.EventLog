using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

[assembly: InternalsVisibleTo("LiveRecovery")]
[assembly: InternalsVisibleTo("Rotation")]
[assembly: InternalsVisibleTo("EventLogExportersManager")]

namespace OneSTools.EventLog.Exporter.Core
{
    // One instance per live ClickHouse source. Do not retry the same INSERT:
    // the server may have committed it even when the response was lost.
    internal sealed class LivePump
    {
        private readonly ILogger _log;
        private readonly IEventLogStorage _store;
        private readonly string _name;
        private readonly int _portion;
        private readonly Func<CancellationToken, Task<EventLogReaderSettings>> _settings;
        private readonly Action _disconnect;
        private readonly LiveStatus _status;
        private EventLogPosition _confirmed;

        internal Func<EventLogReaderSettings, IDisposable> Open;
        internal Func<IDisposable, CancellationToken, EventLogItem> Next =
            (reader, ct) => ((EventLogReader)reader).ReadNextEventLogItem(ct);
        internal Func<int, CancellationToken, Task> Wait =
            (seconds, ct) => Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        internal TimeSpan ProbeInterval = TimeSpan.FromSeconds(30);
        internal TimeSpan StallInterval = TimeSpan.FromSeconds(120);
        internal TimeSpan PositionTimeout = TimeSpan.FromSeconds(60);
        internal TimeSpan InsertTimeout = TimeSpan.FromSeconds(90);

        internal LivePump(ILogger log, IEventLogStorage store, string name, int portion,
            Func<CancellationToken, Task<EventLogReaderSettings>> settings, Action disconnect,
            string healthFolder = null)
        {
            _log = log;
            _store = store;
            _name = name;
            _portion = Math.Max(1, portion);
            _settings = settings;
            _disconnect = disconnect;
            _status = new LiveStatus(healthFolder, name, (level, message) =>
                _log?.Log(level, "Live export {Database}: {State}", _name, message));
            // Keep late-write detection across reconnections, including a lost INSERT response.
            var closed = new Dictionary<string, long>();
            Open = s => new EventLogReader(s, closed, Report);
        }

        private void Report(string message)
        {
            try { _log?.LogWarning("Live export {Database}: {State}", _name, message); }
            catch (Exception) { /* Diagnostics must not stop recovery. */ }
        }

        internal static bool Behind(string folder, string file, long end)
        {
            if (!string.IsNullOrEmpty(file))
            {
                var length = new FileInfo(Path.Combine(folder, file)).Length;
                if (end > length + 1) throw new InvalidDataException("The current LGP was truncated.");
                if (length - end > 8) return true;
            }
            foreach (var path in Directory.EnumerateFiles(folder, "*.lgp"))
                if (string.CompareOrdinal(Path.GetFileName(path), file) > 0 && new FileInfo(path).Length > 70)
                    return true;
            return false;
        }

        private static int ComparePosition(string file, long end, string previousFile, long previousEnd)
        {
            int order = string.CompareOrdinal(file, previousFile);
            return order == 0 ? end.CompareTo(previousEnd) : order;
        }

        // The probe runs independently of the reader. A timeout requests cancellation,
        // but the next reader must wait for the previous read/INSERT to unwind.
        private async Task WatchAsync(string folder, EventLogReader reader, CancellationTokenSource cycle)
        {
            var stalled = new Stopwatch();
            var previous = Volatile.Read(ref _confirmed);
            var lastFiltered = reader?.Filtered ?? default;
            try
            {
                while (true)
                {
                    await Task.Delay(ProbeInterval, cycle.Token).ConfigureAwait(false);
                    var current = Volatile.Read(ref _confirmed);
                    var filtered = reader?.Filtered ?? default;
                    if (current != previous || filtered != lastFiltered) stalled.Reset();
                    previous = current;
                    lastFiltered = filtered;
                    // Skipped records are progress for this reader only. Never
                    // move the checkpoint or hide a batch awaiting its INSERT.
                    bool useFiltered = filtered.Id == current.Id && filtered.FileName != null &&
                        ComparePosition(filtered.FileName, filtered.EndPosition, current.FileName, current.EndPosition) > 0;
                    bool behind = useFiltered ? Behind(folder, filtered.FileName, filtered.EndPosition)
                                              : Behind(folder, current.FileName, current.EndPosition);
                    if (!behind || reader?.WaitingForRotation == true) stalled.Reset();
                    else if (!stalled.IsRunning) stalled.Start();
                    else if (stalled.Elapsed >= StallInterval)
                    {
                        Report("no confirmed progress while source is ahead, cancelling current attempt");
                        throw new TimeoutException("Source is ahead of the last confirmed write.");
                    }
                    _status.Write(behind ? "reading" : "caught-up", current);
                }
            }
            catch (OperationCanceledException) when (cycle.IsCancellationRequested) { }
            catch
            {
                cycle.Cancel();
                throw;
            }
        }

        internal async Task Run(CancellationToken ct)
        {
            using var monitor = _status.Monitor();
            int delay = 5;
            bool failed = false;
            while (!ct.IsCancellationRequested)
            {
                string phase = "checkpoint";
                try
                {
                    EventLogReaderSettings settings;
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        deadline.CancelAfter(PositionTimeout);
                        settings = await _settings(deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                    var prior = Volatile.Read(ref _confirmed);
                    if (prior != null && (settings.ItemId < prior.Id ||
                        ComparePosition(settings.LgpFileName, settings.LgpStartPosition,
                            prior.FileName, prior.EndPosition) < 0))
                        throw new InvalidDataException("Checkpoint moved behind a confirmed INSERT.");

                    settings.ReadingTimeout = settings.ReadingTimeout <= 0
                        ? 1000 : Math.Min(5000, settings.ReadingTimeout);
                    phase = "reader";
                    using var reader = Open(settings);
                    using var cycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Volatile.Write(ref _confirmed, new EventLogPosition(settings.LgpFileName,
                        settings.LgpStartPosition, settings.LgfStartPosition, settings.ItemId));
                    _status.Write("reading", _confirmed);
                    var watcher = WatchAsync(settings.LogFolder, reader as EventLogReader, cycle);
                    try
                    {
                        var batch = new List<EventLogItem>(Math.Min(_portion, 50000));
                        var flush = Stopwatch.StartNew();
                        var lastStatus = new Stopwatch();
                        async Task FlushAsync()
                        {
                            phase = "insert";
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cycle.Token);
                            deadline.CancelAfter(InsertTimeout);
                            await _store.WriteEventLogDataAsync(batch, deadline.Token).ConfigureAwait(false);
                            var last = batch[batch.Count - 1];
                            var position = new EventLogPosition(last.FileName, last.EndPosition, last.LgfEndPosition, last.Id);
                            Volatile.Write(ref _confirmed, position);
                            if (!lastStatus.IsRunning || lastStatus.Elapsed >= TimeSpan.FromSeconds(10))
                            {
                                _status.Write("writing", position);
                                lastStatus.Restart();
                            }
                            batch.Clear();
                            flush.Restart();
                            delay = 5;
                            if (failed)
                            {
                                Report("resumed after confirmed INSERT");
                                failed = false;
                            }
                        }

                        while (!cycle.IsCancellationRequested)
                        {
                            phase = "reader";
                            EventLogItem item = null;
                            try
                            {
                                item = Next(reader, cycle.Token);
                                if (item == null) throw new IOException("Live reader lost its segment.");
                                var previous = batch.Count == 0 ? null : batch[batch.Count - 1];
                                if (item.Id <= (previous?.Id ?? _confirmed.Id) ||
                                    ComparePosition(item.FileName, item.EndPosition, previous?.FileName ??
                                        _confirmed.FileName, previous?.EndPosition ?? _confirmed.EndPosition) <= 0)
                                    throw new InvalidDataException("Repeated or out-of-order LGP item.");
                            }
                            catch (EventLogReaderTimeoutException) { }
                            catch (Exception) when (batch.Count > 0 && !cycle.IsCancellationRequested)
                            {
                                // A bad next segment must not prevent confirmation of complete records.
                                await FlushAsync().ConfigureAwait(false);
                                phase = "reader";
                                throw;
                            }
                            cycle.Token.ThrowIfCancellationRequested();
                            if (item != null)
                            {
                                if (batch.Count > 0 && batch[0].FileName != item.FileName)
                                    await FlushAsync().ConfigureAwait(false);
                                batch.Add(item);
                            }
                            if (batch.Count > 0 && (item == null || batch.Count >= _portion ||
                                flush.ElapsedMilliseconds >= 3000))
                                await FlushAsync().ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        cycle.Cancel();
                        try { await watcher.ConfigureAwait(false); }
                        catch { phase = "progress"; throw; }
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    failed = true;
                    try { _disconnect(); } catch (Exception) { }
                    string state = phase + "-" + ex.GetType().Name;
                    _status.Write(state, _confirmed);
                    Report(state + ", retry in " + delay + "s");
                    try { await Wait(delay, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    delay = Math.Min(60, delay * 2);
                }
            }
        }
    }
}
