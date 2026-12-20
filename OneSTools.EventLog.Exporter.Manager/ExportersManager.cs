using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NodaTime;
using OneSTools.EventLog.Exporter.Core;
using OneSTools.EventLog.Exporter.Core.ClickHouse;
using OneSTools.EventLog.Exporter.Core.ElasticSearch;

namespace OneSTools.EventLog.Exporter.Manager
{
    public class ExportersManager : BackgroundService
    {
        private readonly List<ClstFolder> _clstFolders;

        private readonly int _collectedFactor;

        // ClickHouse
        private readonly string _connectionString;
        private readonly bool _loadArchive;
        private readonly CheckpointMode _checkpointMode;
        private readonly string _healthFolder;
        private readonly ILogger<ExportersManager> _logger;
        private readonly int _maximumRetries;

        private readonly TimeSpan _maxRetryTimeout;

        // ElasticSearch
        private readonly List<ElasticSearchNode> _nodes;
        private readonly int _portion;
        private readonly int _readingTimeout;
        private readonly Dictionary<string, (CancellationTokenSource Stop, Task Completion, string Target)>
            _runExporters = new(ClusterList.PathComparer);
        private readonly HashSet<string> _deferred = new(ClusterList.PathComparer);
        private readonly string _separation;

        private readonly IServiceProvider _serviceProvider;

        // Common settings
        private readonly StorageType _storageType;
        private readonly DateTimeZone _timeZone = DateTimeZoneProviders.Tzdb.GetSystemDefault();
        private readonly int _writingMaxDop;
        private readonly DateTime _skipEventsBeforeDate;

        public ExportersManager(ILogger<ExportersManager> logger, IServiceProvider serviceProvider,
            IConfiguration configuration)
        {
            _logger = logger;
            _serviceProvider = serviceProvider;

            _clstFolders = configuration.GetSection("Manager:ClstFolders").Get<List<ClstFolder>>();
            _storageType = configuration.GetValue("Exporter:StorageType", StorageType.None);
            _portion = configuration.GetValue("Exporter:Portion", 10000);
            _writingMaxDop = configuration.GetValue("Exporter:WritingMaxDegreeOfParallelism", 1);
            _collectedFactor = configuration.GetValue("Exporter:CollectedFactor", 2);
            _loadArchive = configuration.GetValue("Exporter:LoadArchive", false);
            _checkpointMode = configuration.GetValue("Exporter:CheckpointMode",
                _storageType == StorageType.ClickHouse ? CheckpointMode.Require : CheckpointMode.Legacy);
            _healthFolder = configuration["Exporter:HealthFolder"];
            _readingTimeout = configuration.GetValue("Exporter:ReadingTimeout", 1);
            _skipEventsBeforeDate = configuration.GetValue("Exporter:SkipEventsBeforeDate", DateTime.MinValue);

            var timeZone = configuration.GetValue("Exporter:TimeZone", "");

            if (!string.IsNullOrWhiteSpace(timeZone))
                _timeZone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZone) ??
                            throw new Exception($"\"{timeZone}\" is unknown time zone");

            CheckSettings();

            switch (_storageType)
            {
                case StorageType.ClickHouse:
                    {
                        _connectionString = configuration.GetValue("ClickHouse:ConnectionString", "");
                        if (_connectionString == string.Empty)
                            throw new Exception("Connection string is not specified");
                        break;
                    }
                case StorageType.ElasticSearch:
                    {
                        _nodes = configuration.GetSection("ElasticSearch:Nodes").Get<List<ElasticSearchNode>>();
                        if (_nodes == null)
                            throw new Exception("ElasticSearch nodes are not specified");

                        _separation = configuration.GetValue("ElasticSearch:Separation", "H");
                        _maximumRetries = configuration.GetValue("ElasticSearch:MaximumRetries",
                            ElasticSearchStorage.DefaultMaximumRetries);
                        _maxRetryTimeout = TimeSpan.FromSeconds(configuration.GetValue("ElasticSearch:MaxRetryTimeout",
                            ElasticSearchStorage.DefaultMaxRetryTimeoutSec));
                        break;
                    }
            }
        }

        private void CheckSettings()
        {
            if (_clstFolders == null || _clstFolders.Count == 0)
                throw new Exception("\"ClstFolders\" is not specified");

            if (_clstFolders.Any(folder => string.IsNullOrWhiteSpace(folder.Folder)))
                throw new Exception("Clst folder is not specified");

            if (_writingMaxDop <= 0)
                throw new Exception("WritingMaxDegreeOfParallelism cannot be equal to or less than 0");

            if (_collectedFactor <= 0)
                throw new Exception("CollectedFactor cannot be equal to or less than 0");
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var lists = _clstFolders.Select(f => new ClusterList(Path.GetFullPath(f.Folder), f.Templates)).ToArray();
            var unavailable = new HashSet<int>();
            try
            {
                // One owner for all paths and targets. Polling also recovers a missed rename,
                // an unlock without a write, and a journal created after the cluster entry.
                while (!stoppingToken.IsCancellationRequested)
                {
                    var desired = new Dictionary<string, (string Name, string Database, string Target)>(
                        ClusterList.PathComparer);
                    for (var i = 0; i < lists.Length; i++)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        var list = lists[i];
                        if (!list.Refresh())
                        {
                            if (unavailable.Add(i))
                                _logger?.LogWarning("Cluster list {Index} unavailable or incomplete, retrying", i);
                        }
                        else if (unavailable.Remove(i))
                            _logger?.LogInformation("Cluster list {Index} available again", i);

                        foreach (var (path, (name, database)) in list.InfoBases)
                        {
                            var target = _storageType == StorageType.ClickHouse
                                ? ClickHouseStorage.NormalizeDatabaseName(database) : database;
                            desired.TryAdd(path, (name, database, target));
                        }
                    }

                    await ReconcileAsync(desired, stoppingToken);
                    await Task.Delay(ClusterList.PollMilliseconds, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            finally
            {
                await StopExportersAsync(_runExporters.Keys.ToArray());
            }
        }

        private async Task ReconcileAsync(
            Dictionary<string, (string Name, string Database, string Target)> desired, CancellationToken token)
        {
            // Retire changed paths before starting replacements, including target swaps.
            var removed = _runExporters.Keys.Where(path =>
                !desired.TryGetValue(path, out var next) || next.Target != _runExporters[path].Target).ToArray();
            await StopExportersAsync(removed);
            _deferred.RemoveWhere(path => !desired.ContainsKey(path));
            var targets = new HashSet<string>(_runExporters.Values.Select(worker => worker.Target));
            foreach (var (path, (name, database, target)) in desired)
            {
                token.ThrowIfCancellationRequested();
                if (_runExporters.ContainsKey(path)) continue;

                var logFolder = Path.Combine(path, "1Cv8Log");
                if (!File.Exists(Path.Combine(logFolder, "1Cv8.lgf")))
                {
                    if (_deferred.Add(path)) _logger?.LogInformation("Waiting for LGF journal for {Source}", name);
                    continue;
                }

                if (_storageType == StorageType.ClickHouse && !targets.Add(target))
                {
                    if (_deferred.Add(path)) _logger?.LogError("Refusing a second exporter for {Database}", target);
                    continue;
                }

                _deferred.Remove(path);
                var settings = new EventLogExporterSettings
                {
                    LogFolder = logFolder, CollectedFactor = _collectedFactor,
                    LoadArchive = _loadArchive, CheckpointMode = _checkpointMode,
                    HealthFolder = _healthFolder, Portion = _portion,
                    ReadingTimeout = _readingTimeout, TimeZone = _timeZone,
                    WritingMaxDop = _writingMaxDop, SkipEventsBeforeDate = _skipEventsBeforeDate
                };
                var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var completion = Task.Run(() => RunExporterAsync(settings, database, stop.Token));
                _runExporters.Add(path, (stop, completion, target));
                _logger?.LogInformation("Starting export of {Source} to {Database}", name, database);
            }
        }

        private async Task StopExportersAsync(string[] paths)
        {
            if (paths.Length == 0) return;
            foreach (var path in paths) _runExporters[path].Stop.Cancel();
            try
            {
                await Task.WhenAll(paths.Select(path => _runExporters[path].Completion));
            }
            finally
            {
                foreach (var path in paths)
                {
                    _runExporters[path].Stop.Dispose();
                    _runExporters.Remove(path);
                }
            }
        }

        private async Task RunExporterAsync(EventLogExporterSettings settings, string database, CancellationToken ct)
        {
            var logger = _serviceProvider.GetService<ILogger<EventLogExporter>>();
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var storage = GetStorage(database);
                    using var exporter = new EventLogExporter(settings, storage, logger);
                    await exporter.StartAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _logger?.LogError("Failed to start {Database} ({ErrorType})", database, ex.GetType().Name);
                }
                try { await Task.Delay(5000, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            }
        }

        protected virtual IEventLogStorage GetStorage(string dataBaseName)
        {
            switch (_storageType)
            {
                case StorageType.ClickHouse:
                    {
                        var logger =
                            (ILogger<ClickHouseStorage>)_serviceProvider.GetService(typeof(ILogger<ClickHouseStorage>));
                        var connectionString = $"{_connectionString.TrimEnd().TrimEnd(';')};Database={ClickHouseStorage.NormalizeDatabaseName(dataBaseName)};";

                        return new ClickHouseStorage(connectionString, logger);
                    }
                case StorageType.ElasticSearch:
                    {
                        var logger =
                            (ILogger<ElasticSearchStorage>)_serviceProvider.GetService(
                                typeof(ILogger<ElasticSearchStorage>));

                        var settings = new ElasticSearchStorageSettings
                        {
                            Index = dataBaseName,
                            Separation = _separation,
                            MaximumRetries = _maximumRetries,
                            MaxRetryTimeout = _maxRetryTimeout
                        };
                        settings.Nodes.AddRange(_nodes);

                        return new ElasticSearchStorage(settings, logger);
                    }
                case StorageType.None:
                    throw new Exception("StorageType parameter is not specified");
                default:
                    throw new Exception("Try to get a storage for unknown StorageType value");
            }
        }
    }
}
