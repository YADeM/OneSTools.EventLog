using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OneSTools.EventLog.Exporter.Manager
{
    public class ClstWatcher : IDisposable
    {
        public delegate void InfoBaseAddedHandler(object sender, ClstEventArgs args);
        public delegate void InfoBaseDeletedHandler(object sender, ClstEventArgs args);

        private readonly ClusterList _list;
        private readonly CancellationTokenSource _stop = new();

        public ClstWatcher(string folder, List<TemplateItem> templates)
        {
            _list = new ClusterList(folder, templates);
            _list.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            _ = WatchAsync(_stop.Token);
        }

        public ReadOnlyDictionary<string, (string Name, string DataBaseName)> InfoBases => _list.InfoBases;

        public event InfoBaseAddedHandler InfoBasesAdded;
        public event InfoBaseDeletedHandler InfoBasesDeleted;

        private async Task WatchAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(ClusterList.PollMilliseconds, token).ConfigureAwait(false);
                    var previous = InfoBases;
                    if (!await _list.RefreshAsync(token).ConfigureAwait(false)) continue;
                    lock (_stop)
                    {
                        if (token.IsCancellationRequested) return;
                        var current = InfoBases;
                        if (ReferenceEquals(previous, current)) continue;
                        foreach (var (key, (name, database)) in previous.Except(current))
                        {
                            if (token.IsCancellationRequested) return;
                            InfoBasesDeleted?.Invoke(this, new ClstEventArgs(key, name, database));
                        }
                        foreach (var (key, (name, database)) in current.Except(previous))
                        {
                            if (token.IsCancellationRequested) return;
                            InfoBasesAdded?.Invoke(this, new ClstEventArgs(key, name, database));
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }

        public void Dispose()
        {
            lock (_stop)
            {
                if (_stop.IsCancellationRequested) return;
                _stop.Cancel();
                _stop.Dispose();
            }
            GC.SuppressFinalize(this);
        }
    }
}
