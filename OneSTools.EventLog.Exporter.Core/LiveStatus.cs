using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace OneSTools.EventLog.Exporter.Core
{
    // One small file per database. Never write connection strings or event contents.
    internal sealed class LiveStatus
    {
        private const int MaxAttempts = 6;
        private readonly FileDiagnostics _diagnostics;
        private readonly Func<long> _clock;
        private readonly Action<string, string> _replace;
        private long _lastPublished;
        private bool _stale;
        private readonly object _ageGate = new object();
        private readonly string _folder;
        private readonly string _database;
        private readonly int _pid;
        private readonly object _gate = new object();

        internal LiveStatus(string folder, string database, Action<LogLevel, string> report,
            Action<string, string> replace = null, Func<long> clock = null)
        {
            _folder = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(AppContext.BaseDirectory, folder);
            _database = database;
            _clock = clock ?? FileDiagnostics.Now;
            _diagnostics = new FileDiagnostics("health file", report, _clock);
            _replace = replace ?? ((next, path) => File.Replace(next, path, null));
            _lastPublished = _clock();
            using var process = Process.GetCurrentProcess();
            _pid = process.Id;
        }

        // An independent timer still runs if the publisher is blocked inside a file call.
        internal IDisposable Monitor() => string.IsNullOrWhiteSpace(_folder) ? null :
            new Timer(_ => CheckAge(), null, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30));

        internal void CheckAge()
        {
            lock (_ageGate)
            {
                var age = _clock() - _lastPublished;
                if (_stale || age < TimeSpan.FromSeconds(90).TotalMilliseconds) return;
                _stale = true;
                _diagnostics.Log(LogLevel.Warning, $"stale PID={_pid} ageMs={age}");
            }
        }

        internal void Write(string state, EventLogPosition position)
        {
            if (string.IsNullOrWhiteSpace(_folder)) return;
            // Keep the entire retry sequence ordered with probe and progress reports.
            lock (_gate)
            {
                string path = Path.Combine(_folder, "stream-" + _database + ".json");
                string next = path + "." + _pid + ".tmp";
                string json = JsonSerializer.Serialize(new
                {
                    Database = _database, State = state, CheckedUtc = DateTime.UtcNow, Pid = _pid,
                    FileName = position?.FileName, Offset = position?.EndPosition, Id = position?.Id
                });

                var start = _clock();
                string first = null;
                string context = $"PID={_pid} state={state} ";
                for (int attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    var stage = "directory";
                    try
                    {
                        Directory.CreateDirectory(_folder);
                        stage = "write-temp";
                        File.WriteAllText(next, json);
                        if (File.Exists(path))
                        {
                            stage = "replace";
                            _replace(next, path);
                        }
                        else
                        {
                            stage = "move";
                            File.Move(next, path);
                        }
                    }
                    catch (Exception ex) when (IsFileError(ex))
                    {
                        // A Windows reader may briefly prevent replacement. Never retry
                        // an INSERT or delete the last published report to work around it.
                        bool retry = attempt < MaxAttempts && (ex is IOException || ex is UnauthorizedAccessException);
                        var problem = FileDiagnostics.Describe(stage, ex);
                        first ??= problem;
                        if (attempt == 1 && retry)
                            _diagnostics.Log(LogLevel.Debug, $"retry {context}attempt=1 {problem}");
                        if (!retry)
                        {
                            _diagnostics.Finish(start, attempt, problem, false, context, warnEveryFailure: true);
                            try { File.Delete(next); }
                            catch (Exception cleanup) when (IsFileError(cleanup)) { }
                            return;
                        }
                        Thread.Sleep(25 << (attempt - 1)); // 25 + 50 + 100 + 200 + 400 ms
                        continue;
                    }
                    lock (_ageGate)
                    {
                        _lastPublished = _clock();
                        if (_stale) _diagnostics.Log(LogLevel.Information, $"fresh PID={_pid}");
                        _stale = false;
                    }
                    _diagnostics.Finish(start, attempt, first, true, context);
                    return;
                }
            }
        }

        private static bool IsFileError(Exception ex) =>
            ex is IOException || ex is UnauthorizedAccessException ||
            ex is ArgumentException || ex is NotSupportedException;
    }
}
