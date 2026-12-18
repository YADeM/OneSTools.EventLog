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
        private readonly List<ClstWatcher> _clstWatchers = new();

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
            _runExporters = new();
        private bool _shuttingDown;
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

            foreach (var clstFolder in _clstFolders.Where(clstFolder => !Directory.Exists(clstFolder.Folder)))
                throw new Exception($"Clst folder ({clstFolder.Folder}) doesn't exist");

            if (_writingMaxDop <= 0)
                throw new Exception("WritingMaxDegreeOfParallelism cannot be equal to or less than 0");

            if (_collectedFactor <= 0)
                throw new Exception("CollectedFactor cannot be equal to or less than 0");
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                foreach (var clstFolder in _clstFolders)
                {
                    var watcher = new ClstWatcher(clstFolder.Folder, clstFolder.Templates);
                    _clstWatchers.Add(watcher);
                    foreach (var (key, (name, dataBaseName)) in watcher.InfoBases)
                        StartExporter(key, name, dataBaseName);

                    watcher.InfoBasesAdded += ClstWatcher_InfoBasesAdded;
                    watcher.InfoBasesDeleted += ClstWatcher_InfoBasesDeleted;
                }
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            finally
            {
                lock (_runExporters) _shuttingDown = true;
                var workers = _runExporters.Values.ToArray();
                foreach (var worker in workers) worker.Stop.Cancel();
                try { await Task.WhenAll(workers.Select(w => w.Completion)); }
                finally
                {
                    foreach (var worker in workers) worker.Stop.Dispose();
                }
            }
        }

        private void ClstWatcher_InfoBasesDeleted(object sender, ClstEventArgs args)
        {
            StopExporter(args.Path, args.Name);
        }

        private void ClstWatcher_InfoBasesAdded(object sender, ClstEventArgs args)
        {
            StartExporter(args.Path, args.Name, args.DataBaseName);
        }

        private void StartExporter(string path, string name, string dataBaseName)
        {
            var logFolder = Path.Combine(path, "1Cv8Log");

            if (!File.Exists(Path.Combine(logFolder, "1Cv8.lgf")))
            {
                _logger?.LogInformation("No LGF journal for {Source}", name);
                return;
            }

            lock (_runExporters)
            {
                if (_shuttingDown) return;
                _runExporters.TryGetValue(path, out var previous);
                if (previous.Stop != null && !previous.Stop.IsCancellationRequested) return;

                // The driver normalizes the database name. Two mappings must not
                // write to the same table even if the configured names differ.
                var target = _storageType == StorageType.ClickHouse
                    ? ClickHouseStorage.NormalizeDatabaseName(dataBaseName) : null;
                if (target != null && _runExporters.Values.Any(w =>
                    w.Target == target && !w.Stop.IsCancellationRequested))
                {
                    _logger?.LogError("Refusing a second exporter for {Database}", target);
                    return;
                }
                var pending = _runExporters.Values
                    .Where(w => w.Stop.IsCancellationRequested && w.Target == target)
                    .Select(w => w.Completion).ToList();
                if (previous.Completion != null) pending.Add(previous.Completion);

                var settings = new EventLogExporterSettings
                {
                    LogFolder = logFolder, CollectedFactor = _collectedFactor,
                    LoadArchive = _loadArchive, CheckpointMode = _checkpointMode,
                    HealthFolder = _healthFolder, Portion = _portion,
                    ReadingTimeout = _readingTimeout, TimeZone = _timeZone,
                    WritingMaxDop = _writingMaxDop, SkipEventsBeforeDate = _skipEventsBeforeDate
                };
                var stop = new CancellationTokenSource();
                var completion = Task.Run(async () =>
                {
                    await Task.WhenAll(pending);
                    previous.Stop?.Dispose();
                    await RunExporterAsync(settings, dataBaseName, stop.Token);
                });
                _runExporters[path] = (stop, completion, target);
                _logger?.LogInformation("Starting export of {Source} to {Database}", name, dataBaseName);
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

        private void StopExporter(string id, string name)
        {
            lock (_runExporters)
            {
                if (!_shuttingDown && _runExporters.TryGetValue(id, out var worker))
                {
                    worker.Stop.Cancel();
                    _logger?.LogInformation($"Event log exporter for \"{name}\" information base is stopped");
                }
            }
        }

        private IEventLogStorage GetStorage(string dataBaseName)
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

        public override void Dispose()
        {
            base.Dispose();

            foreach (var clstWatcher in _clstWatchers)
                clstWatcher?.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}