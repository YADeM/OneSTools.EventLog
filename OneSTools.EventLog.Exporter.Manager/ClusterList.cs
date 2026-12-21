using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OneSTools.EventLog.Exporter.Core;

[assembly: InternalsVisibleTo("Cluster")]

namespace OneSTools.EventLog.Exporter.Manager
{
    internal sealed class ClusterList
    {
        internal const int PollMilliseconds = 1000;
        internal const int RetryMilliseconds = 35;
        internal static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly string _folder;
        private readonly string _path;
        private readonly List<TemplateItem> _templates;
        private readonly FileDiagnostics _diagnostics;
        private readonly Func<string, Stream> _open;
        private Dictionary<string, (string Name, string DataBaseName)> _pending;
        private volatile ReadOnlyDictionary<string, (string Name, string DataBaseName)> _infoBases =
            new(new Dictionary<string, (string, string)>(PathComparer));

        internal ClusterList(string folder, List<TemplateItem> templates,
            Action<LogLevel, string> report = null, Func<string, Stream> open = null)
        {
            _folder = folder;
            _templates = templates;
            _path = Path.Combine(_folder, "1CV8Clst.lst");
            _diagnostics = new FileDiagnostics("Cluster list", report);
            _open = open ?? (path => new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete));
        }

        internal ReadOnlyDictionary<string, (string Name, string DataBaseName)> InfoBases => _infoBases;

        internal async Task<bool> RefreshAsync(CancellationToken token)
        {
            var start = FileDiagnostics.Now();
            string first = null;
            for (int attempt = 1; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var stage = "open";
                try
                {
                    var current = ReadInfoBases(ref stage);
                    Confirm(current);
                    _diagnostics.Finish(start, attempt, first, true);
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                    ex is InvalidDataException || ex is ArgumentException || ex is RegexMatchTimeoutException)
                {
                    _pending = null;
                    if (ex is DecoderFallbackException) stage = "decode";
                    else if (ex is UnauthorizedAccessException) stage += "-denied";
                    else if (ex is FileNotFoundException || ex is DirectoryNotFoundException) stage += "-missing";
                    else if (ex is IOException && (ex.HResult & 0xffff) is 32 or 33) stage += "-locked";
                    var problem = FileDiagnostics.Describe(stage, ex);
                    // Bound the extra wait to the first poll of each incident.
                    bool transient = ex is IOException and not PathTooLongException || stage == "changed-length";
                    if (attempt > 1 || _diagnostics.Failing || !transient)
                    {
                        _diagnostics.Finish(start, attempt, problem, false);
                        return false;
                    }
                    first = problem;
                    _diagnostics.Log(LogLevel.Debug, $"retry attempt=1 {problem}");
                    await Task.Delay(RetryMilliseconds, token).ConfigureAwait(false);
                }
            }
        }

        private void Confirm(Dictionary<string, (string Name, string DataBaseName)> current)
        {
            // A retry can supply one valid snapshot, never both confirmations.
            if (SameSources(current, _infoBases))
            {
                _pending = null;
                return;
            }
            if (_infoBases.Count > 0 && !SameSources(current, _pending))
            {
                _pending = current;
                return;
            }
            _pending = null;
            _infoBases = new ReadOnlyDictionary<string, (string, string)>(current);
        }

        private static bool SameSources(Dictionary<string, (string, string)> current,
            IReadOnlyDictionary<string, (string, string)> other) =>
            other != null && current.Count == other.Count &&
            current.All(pair => other.TryGetValue(pair.Key, out var previous) && previous == pair.Value);

        private Dictionary<string, (string Name, string DataBaseName)> ReadInfoBases(ref string stage)
        {
            string fileData;
            using (var stream = _open(_path))
            using (var reader = new StreamReader(stream, new UTF8Encoding(true, true), false))
            {
                stage = "read";
                var length = stream.Length;
                fileData = reader.ReadToEnd().Trim();
                if (stream.Position != length || stream.Length != length)
                {
                    stage = "changed-length";
                    throw new InvalidDataException();
                }
            }

            var paths = new HashSet<string>(PathComparer);
            var items = new Dictionary<string, (string, string)>(PathComparer);
            stage = "parse";
            foreach (var (id, name) in new ClusterListReader(fileData).Read())
            {
                stage = "validate";
                if (string.IsNullOrWhiteSpace(id) || id == "." || id == ".." ||
                    id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !paths.Add(id) ||
                    string.IsNullOrWhiteSpace(name))
                    throw new InvalidDataException();

                stage = "template";
                foreach (var template in _templates)
                {
                    if (!Regex.IsMatch(name, template.Mask, RegexOptions.None, TimeSpan.FromSeconds(1))) continue;
                    if (string.IsNullOrWhiteSpace(template.Template)) throw new InvalidDataException();
                    var target = template.Template.Replace("[IBNAME]", name);
                    if (string.IsNullOrWhiteSpace(target)) throw new InvalidDataException();
                    items.Add(Path.Combine(_folder, id), (name, target));
                    break;
                }
            }

            return items;
        }
    }
}
