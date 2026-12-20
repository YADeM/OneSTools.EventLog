using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OneSTools.EventLog.Exporter.Manager
{
    internal sealed class ClusterList
    {
        internal const int PollMilliseconds = 1000;
        internal static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly string _folder;
        private readonly string _path;
        private readonly List<TemplateItem> _templates;
        private Dictionary<string, (string Name, string DataBaseName)> _pending;
        private volatile ReadOnlyDictionary<string, (string Name, string DataBaseName)> _infoBases =
            new(new Dictionary<string, (string, string)>(PathComparer));

        internal ClusterList(string folder, List<TemplateItem> templates)
        {
            _folder = folder;
            _templates = templates;
            _path = Path.Combine(_folder, "1CV8Clst.lst");
        }

        internal ReadOnlyDictionary<string, (string Name, string DataBaseName)> InfoBases => _infoBases;

        internal bool Refresh()
        {
            try
            {
                var current = ReadInfoBases();
                // Confirm a changed list on a fresh handle before retiring any live workers.
                if (SameSources(current, _infoBases))
                {
                    _pending = null;
                    return true;
                }
                if (_infoBases.Count > 0 && !SameSources(current, _pending))
                {
                    _pending = current;
                    return true;
                }

                _pending = null;
                _infoBases = new ReadOnlyDictionary<string, (string, string)>(current);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is InvalidDataException || ex is ArgumentException || ex is RegexMatchTimeoutException)
            {
                _pending = null;
                return false;
            }
        }

        private static bool SameSources(Dictionary<string, (string, string)> current,
            IReadOnlyDictionary<string, (string, string)> other) =>
            other != null && current.Count == other.Count &&
            current.All(pair => other.TryGetValue(pair.Key, out var previous) && previous == pair.Value);

        private Dictionary<string, (string Name, string DataBaseName)> ReadInfoBases()
        {
            string fileData;
            using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, new UTF8Encoding(true, true), false))
            {
                var length = stream.Length;
                fileData = reader.ReadToEnd().Trim();
                if (stream.Position != length || stream.Length != length)
                    throw new InvalidDataException();
            }

            var paths = new HashSet<string>(PathComparer);
            var items = new Dictionary<string, (string, string)>(PathComparer);
            foreach (var (id, name) in new ClusterListReader(fileData).Read())
            {
                if (string.IsNullOrWhiteSpace(id) || id == "." || id == ".." ||
                    id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !paths.Add(id) ||
                    string.IsNullOrWhiteSpace(name))
                    throw new InvalidDataException();

                foreach (var template in _templates)
                {
                    if (!Regex.IsMatch(name, template.Mask, RegexOptions.None, TimeSpan.FromSeconds(1))) continue;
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
