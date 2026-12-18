using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace OneSTools.EventLog.Exporter.Core
{
    // One small file per database. Never write connection strings or event contents.
    internal sealed class LiveStatus
    {
        private readonly string _folder;
        private readonly string _database;
        private readonly int _pid;
        private readonly object _gate = new object();

        internal LiveStatus(string folder, string database)
        {
            _folder = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(AppContext.BaseDirectory, folder);
            _database = database;
            using var process = Process.GetCurrentProcess();
            _pid = process.Id;
        }

        internal void Write(string state, EventLogPosition position)
        {
            if (string.IsNullOrWhiteSpace(_folder)) return;
            try
            {
                lock (_gate)
                {
                    Directory.CreateDirectory(_folder);
                    string path = Path.Combine(_folder, "stream-" + _database + ".json");
                    string next = path + "." + _pid + ".tmp";
                    var data = new
                    {
                        Database = _database, State = state, CheckedUtc = DateTime.UtcNow, Pid = _pid,
                        FileName = position?.FileName, Offset = position?.EndPosition, Id = position?.Id
                    };
                    File.WriteAllText(next, JsonSerializer.Serialize(data));
                    if (File.Exists(path)) File.Replace(next, path, null);
                    else File.Move(next, path);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is NotSupportedException)
            {
                // A read-only folder must not suspend an otherwise healthy export.
                Console.Error.WriteLine("Cannot write health file for " + _database);
            }
        }
    }
}
