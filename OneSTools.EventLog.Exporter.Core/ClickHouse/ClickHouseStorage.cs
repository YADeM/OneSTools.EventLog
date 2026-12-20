using System;
using System.Collections.Generic;
using System.Linq;
using System.Data.Common;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ClickHouse.Client.ADO;
using ClickHouse.Client.Copy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OneSTools.EventLog.Exporter.Core.ClickHouse
{
    public class ClickHouseStorage : IEventLogStorage
    {
        private const string TableName = "EventLogItems";
        private readonly ILogger<ClickHouseStorage> _logger;
        private ClickHouseConnection _connection;
        private string _connectionString;
        private string _databaseName;

        public ClickHouseStorage(string connectionsString, ILogger<ClickHouseStorage> logger = null)
        {
            _logger = logger;
            _connectionString = connectionsString;

            Init();
        }

        public ClickHouseStorage(ILogger<ClickHouseStorage> logger, IConfiguration configuration)
        {
            _logger = logger;
            _connectionString = configuration.GetValue("ClickHouse:ConnectionString", "");

            Init();
        }

        public async Task<EventLogPosition> ReadEventLogPositionAsync(CancellationToken cancellationToken = default)
        {
            await CreateConnectionAsync(cancellationToken);

            // File order and byte offset define progress. Old imports may have assigned
            // higher IDs to earlier files. Read only the four checkpoint columns in one
            // aggregate pass and return no row at all for a new table.
            var commandText = $@"
                SELECT CAST(tupleElement(pos, 1) AS String) AS FileName,
                       tupleElement(pos, 2) AS EndPosition,
                       tupleElement(pos, 4) AS LgfEndPosition,
                       lastId AS Id
                FROM
                (
                    SELECT max(tuple(FileName, EndPosition, Id, LgfEndPosition)) AS pos,
                           max(Id) AS lastId
                    FROM {TableName}
                    HAVING count() > 0
                )";

            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = commandText;

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

            if (await reader.ReadAsync(cancellationToken))
                return new EventLogPosition(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3));
            return null;
        }

        public async Task WriteEventLogDataAsync(List<EventLogItem> entities,
            CancellationToken cancellationToken = default)
        {
            await CreateConnectionAsync(cancellationToken);

            using var copy = new ClickHouseBulkCopy(_connection)
            {
                DestinationTableName = TableName,
                BatchSize = entities.Count
            };

            var data = entities.Select(item => new object[]
            {
                item.FileName ?? "",
                item.EndPosition,
                item.LgfEndPosition,
                item.Id,
                item.DateTime,
                item.TransactionStatus ?? "",
                item.TransactionDateTime == DateTime.MinValue ? new DateTime(1970, 1, 1) : item.TransactionDateTime,
                item.TransactionNumber,
                item.UserUuid ?? "",
                item.User ?? "",
                item.Computer ?? "",
                item.Application ?? "",
                item.Connection,
                item.Event ?? "",
                item.Severity ?? "",
                item.Comment ?? "",
                item.MetadataUuid ?? "",
                item.Metadata ?? "",
                item.Data ?? "",
                item.DataPresentation ?? "",
                item.Server ?? "",
                item.MainPort,
                item.AddPort,
                item.Session
            }).AsEnumerable();

            try
            {
                await copy.WriteToServerAsync(data, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogError("Write to {Database} failed ({ErrorType})", _databaseName, ex.GetType().Name);
                throw;
            }

            _logger?.LogDebug($"{entities.Count} items were being written to {_databaseName}");
        }

        internal string DatabaseName => _databaseName;

        internal void Disconnect()
        {
            var connection = _connection;
            _connection = null;
            connection?.Dispose();
        }

        public void Dispose() => Disconnect();

        private void Init()
        {
            if (_connectionString == string.Empty)
                throw new Exception("Connection string is not specified");

            var builder = new DbConnectionStringBuilder { ConnectionString = _connectionString };
            if (!builder.TryGetValue("Database", out var database) || string.IsNullOrWhiteSpace(database.ToString()))
                throw new Exception("Database name is not specified");
            _databaseName = NormalizeDatabaseName(database.ToString());
            builder.Remove("Database");
            _connectionString = builder.ConnectionString;
        }

        internal static string NormalizeDatabaseName(string name)
            => Regex.Replace(name, @"(?:\W|-)", "_", RegexOptions.Compiled);

        private async Task CreateConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (_connection is null)
            {
                _connection = new ClickHouseConnection(_connectionString);
                await _connection.OpenAsync(cancellationToken);

                await CreateEventLogItemsDatabaseAsync(cancellationToken);
            }
        }

        private async Task CreateEventLogItemsDatabaseAsync(CancellationToken cancellationToken = default)
        {
            var commandDbText = $@"CREATE DATABASE IF NOT EXISTS {_databaseName}";

            await using var cmdDb = _connection.CreateCommand();
            cmdDb.CommandText = commandDbText;
            await cmdDb.ExecuteNonQueryAsync(cancellationToken);

            await _connection.ChangeDatabaseAsync(_databaseName, cancellationToken);

            var commandText =
                $@"CREATE TABLE IF NOT EXISTS {TableName}
                (
                    FileName LowCardinality(String),
                    EndPosition Int64 Codec(DoubleDelta, LZ4),
                    LgfEndPosition Int64 Codec(DoubleDelta, LZ4),
                    Id Int64 Codec(DoubleDelta, LZ4),
                    DateTime DateTime('UTC') Codec(Delta, LZ4),
                    TransactionStatus LowCardinality(String),
                    TransactionDate DateTime('UTC') Codec(Delta, LZ4),
                    TransactionNumber Int64 Codec(DoubleDelta, LZ4),
                    UserUuid LowCardinality(String),
                    User LowCardinality(String),
                    Computer LowCardinality(String),
                    Application LowCardinality(String),
                    Connection Int64 Codec(DoubleDelta, LZ4),
                    Event LowCardinality(String),
                    Severity LowCardinality(String),
                    Comment String Codec(ZSTD),
                    MetadataUuid String Codec(ZSTD),
                    Metadata LowCardinality(String),
                    Data String Codec(ZSTD),
                    DataPresentation String Codec(ZSTD),
                    Server LowCardinality(String),
                    MainPort Int32 Codec(DoubleDelta, LZ4),
                    AddPort Int32 Codec(DoubleDelta, LZ4),
                    Session Int64 Codec(DoubleDelta, LZ4)
                )
                engine = MergeTree()
                PARTITION BY (toYYYYMM(DateTime))
                ORDER BY (DateTime, EndPosition)
                SETTINGS index_granularity = 8192;";

            await using var cmd = _connection.CreateCommand();
            cmd.CommandText = commandText;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}