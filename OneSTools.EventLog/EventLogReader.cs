using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

[assembly: InternalsVisibleTo("OneSTools.EventLog.Exporter.Core")]

namespace OneSTools.EventLog
{
    /// <summary>
    ///     Presents methods for reading 1C event log
    /// </summary>
    public class EventLogReader : IDisposable
    {
        private readonly EventLogReaderSettings _settings;
        private readonly IDictionary<string, long> _closed;
        private readonly Action<string> _report;
        private readonly Stopwatch _lastScan = new Stopwatch();
        private readonly object _progressLock = new object();
        private (string FileName, long EndPosition, long Id) _filtered;
        private volatile bool _waitingForRotation;
        private bool _disposedValue;
        private LgfReader _lgfReader;
        private LgpReader _lgpReader;

        public EventLogReader(EventLogReaderSettings settings)
            : this(settings, new Dictionary<string, long>(), Console.Error.WriteLine) { }

        internal EventLogReader(EventLogReaderSettings settings, IDictionary<string, long> closed,
            Action<string> report)
        {
            _settings = settings;
            _closed = closed;
            _report = report;

            _lgfReader = new LgfReader(Path.Combine(_settings.LogFolder, "1Cv8.lgf"));
            _lgfReader.SetPosition(settings.LgfStartPosition);

            if (settings.LgpFileName != string.Empty)
            {
                var file = Path.Combine(_settings.LogFolder, settings.LgpFileName);

                _lgpReader = OpenSegment(file);
                _lgpReader.SetPosition(settings.LgpStartPosition);
            }
        }

        /// <summary>
        ///     Current reader's "lgp" file name
        /// </summary>
        public string LgpFileName => _lgpReader?.LgpFileName ?? string.Empty;

        internal bool WaitingForRotation => _waitingForRotation;

        internal (string FileName, long EndPosition, long Id) Filtered
        {
            get { lock (_progressLock) return _filtered; }
        }

        private LgpReader OpenSegment(string path) =>
            new LgpReader(path, _settings.TimeZone, _lgfReader, _settings.SkipEventsBeforeDate)
            {
                Filtered = end =>
                {
                    lock (_progressLock) _filtered = (LgpFileName, end, _settings.ItemId);
                }
            };

        public void Dispose()
        {
            // Не изменяйте этот код. Разместите код очистки в методе "Dispose(bool disposing)".
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        ///     The behaviour of the method depends on the mode of the reader. In the "live" mode it'll be waiting for an appearing
        ///     of the new event item, otherwise It'll just return null
        /// </summary>
        /// <param name="cancellationToken">Token for interrupting of the reader</param>
        /// <returns></returns>
        public EventLogItem ReadNextEventLogItem(CancellationToken cancellationToken = default)
        {
            Stopwatch elapsed = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_disposedValue) throw new ObjectDisposedException(nameof(EventLogReader));

                EventLogItem item;
                try
                {
                    item = ReadAcrossSegments(cancellationToken);
                }
                catch (EventLogReaderTimeoutException)
                {
                    // A partial record belongs to this segment, even if a newer LGP already exists.
                    WaitForData(elapsed ??= Stopwatch.StartNew(), cancellationToken);
                    if (!_settings.LiveMode) throw;
                    continue;
                }

                if (item != null)
                {
                    item.Id = checked(++_settings.ItemId);
                    return item;
                }

                if (!_settings.LiveMode) return null;
                WaitForData(elapsed ??= Stopwatch.StartNew(), cancellationToken);
            }

            return null;
        }

        // Recheck the directory even if the filesystem drops a change notification.
        private void WaitForData(Stopwatch elapsed, CancellationToken token)
        {
            const int pollInterval = 1000;
            int timeout = _settings.ReadingTimeout;
            long remaining = timeout == Timeout.Infinite ? pollInterval : timeout - elapsed.ElapsedMilliseconds;
            if (remaining <= 0) throw new EventLogReaderTimeoutException();
            // The caller probes again after the wait, including at the deadline.
            token.WaitHandle.WaitOne((int)Math.Min(pollInterval, remaining));
        }

        private EventLogItem ReadAcrossSegments(CancellationToken token)
        {
            // Scan before the first read on reconnect. A damaged current LGP
            // may fail every attempt before the periodic scan gets a chance.
            if (_closed.Count > 0 && (!_lastScan.IsRunning || _lastScan.ElapsedMilliseconds >= 30000))
                FindNextFile();

            while (!token.IsCancellationRequested)
            {
                var item = _lgpReader?.ReadNextEventLogItem(token);
                if (item != null) return item;
                string next = FindNextFile();
                if (next == null) return null;

                if (_lgpReader != null)
                {
                    // Creation of the next LGP can precede the last append to the current
                    // one. Recheck both the candidate and EOF before retiring the old handle.
                    if (_settings.LiveMode)
                    {
                        _waitingForRotation = true;
                        try { if (token.WaitHandle.WaitOne(100)) return null; }
                        finally { _waitingForRotation = false; }
                    }
                    next = FindNextFile();
                    if (next == null) return null;
                    item = _lgpReader.ReadNextEventLogItem(token);
                    if (item != null) return item;
                    if (new FileInfo(_lgpReader.LgpPath).Length != _lgpReader.Position)
                        throw new IOException("LGP length changed at the segment boundary.");

                    _closed[LgpFileName] = _lgpReader.Position;
                    _lgpReader.Dispose();
                }

                _lgpReader = OpenSegment(next);
            }
            return null;
        }

        private string FindNextFile()
        {
            FileInfo next = null;
            string current = LgpFileName;
            foreach (var file in new DirectoryInfo(_settings.LogFolder).EnumerateFiles("*.lgp"))
            {
                int order = string.CompareOrdinal(file.Name, current);
                if (order > 0 && (next == null || string.CompareOrdinal(file.Name, next.Name) < 0))
                    next = file;

                if (order < 0 && _closed.TryGetValue(file.Name, out var end) && file.Length != end)
                {
                    _report($"Closed LGP {file.Name} changed from {end} to {file.Length} bytes. " +
                        "Check the affected range manually. The reader will not rewind.");
                    _closed[file.Name] = file.Length;
                }
            }
            _lastScan.Restart();
            return next?.FullName;
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                _lgfReader?.Dispose();
                _lgfReader = null;
                _lgpReader?.Dispose();
                _lgpReader = null;

                _disposedValue = true;
            }
        }

        ~EventLogReader()
        {
            Dispose(false);
        }
    }
}
