using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace OneSTools.EventLog.Exporter.Core
{
    // One small file per database. Never write connection strings or event contents.
    internal sealed class LiveStatus
    {
        private const int MaxAttempts = 6;
        private readonly Action<string> _report;
        private readonly string _folder;
        private readonly string _database;
        private readonly int _pid;
        private readonly object _gate = new object();

        internal LiveStatus(string folder, string database, Action<string> report)
        {
            _folder = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(AppContext.BaseDirectory, folder);
            _database = database;
            _report = report;
            using var process = Process.GetCurrentProcess();
            _pid = process.Id;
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

                for (int attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(_folder);
                        File.WriteAllText(next, json);
                        if (File.Exists(path)) File.Replace(next, path, null);
                        else File.Move(next, path);
                        return;
                    }
                    catch (Exception ex) when (IsFileError(ex))
                    {
                        // A Windows reader may briefly prevent replacement. Never retry
                        // an INSERT or delete the last published report to work around it.
                        bool retry = attempt < MaxAttempts && (ex is IOException || ex is UnauthorizedAccessException);
                        if (attempt == 1 || !retry)
                            _report($"health file {(retry ? "retry" : "failed")} PID={_pid} state={state} " +
                                $"attempt={attempt} {ex.GetType().Name} HRESULT=0x{ex.HResult:X8}");
                        if (!retry)
                        {
                            try { File.Delete(next); }
                            catch (Exception cleanup) when (IsFileError(cleanup)) { }
                            return;
                        }
                        Thread.Sleep(25 << (attempt - 1)); // 25 + 50 + 100 + 200 + 400 ms
                    }
                }
            }
        }

        private static bool IsFileError(Exception ex) =>
            ex is IOException || ex is UnauthorizedAccessException ||
            ex is ArgumentException || ex is NotSupportedException;
    }
}
