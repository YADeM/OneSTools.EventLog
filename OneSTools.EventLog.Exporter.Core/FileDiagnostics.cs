using System;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace OneSTools.EventLog.Exporter.Core
{
    // One writer per source. Count logical operations separately from extra attempts.
    internal sealed class FileDiagnostics
    {
        private readonly string _name;
        private readonly Action<LogLevel, string> _report;
        private readonly Func<long> _clock;
        private long _summaryAt;
        private long _operations, _retries, _recovered, _failed, _consecutive;
        private long _outageStart;
        private long? _lastGood;
        private string _lastFailure;
        private bool _changed;

        internal bool Failing => _consecutive > 0;

        internal FileDiagnostics(string name, Action<LogLevel, string> report, Func<long> clock = null)
        {
            _name = name;
            _report = report;
            _clock = clock ?? Now;
            _summaryAt = _clock();
        }

        internal static long Now() => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency));

        // Never log exception messages. They may include paths, templates or registry data.
        internal static string Describe(string stage, Exception error) =>
            $"{error.GetType().Name} HRESULT=0x{error.HResult:X8} stage={stage}";

        internal void Log(LogLevel level, string text)
        {
            try { _report?.Invoke(level, $"{_name} {text}"); }
            catch (Exception) { /* A logging failure must never affect file or INSERT retries. */ }
        }

        internal void Finish(long start, int attempts, string problem, bool success,
            string context = "", bool warnEveryFailure = false)
        {
            var now = _clock();
            _operations++;
            _retries += attempts - 1;
            if (problem != null || Failing)
            {
                _changed = true;
                if (!Failing) _outageStart = start;
                var age = _lastGood.HasValue ? (now - _lastGood.Value).ToString() : "none";
                var elapsed = now - start;
                var details = $"{context}attempts={attempts} elapsedMs={elapsed} lastGoodAgeMs={age} " +
                    $"episodeMs={now - _outageStart}";
                if (!success)
                {
                    _failed++;
                    _consecutive++;
                    if (warnEveryFailure || _lastFailure != problem)
                        Log(LogLevel.Warning, $"failed {details} failedPolls={_consecutive} {problem}");
                    _lastFailure = problem;
                }
                else
                {
                    if (attempts > 1) _recovered++;
                    Log(_consecutive == 0 ? LogLevel.Debug : LogLevel.Information,
                        $"recovered {details} failedPolls={_consecutive} {problem ?? _lastFailure}");
                }
            }

            if (success)
            {
                _lastGood = now;
                _consecutive = 0;
                _lastFailure = null;
            }

            if (now - _summaryAt >= TimeSpan.FromMinutes(15).TotalMilliseconds)
            {
                if (_changed)
                    Log(LogLevel.Information, $"summary operations={_operations} retries={_retries} " +
                        $"recoveredOnRetry={_recovered} failed={_failed} consecutiveFailures={_consecutive}");
                _changed = false;
                _summaryAt = now;
            }
        }
    }
}
