using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using NodaTime;
using OneSTools.BracketsFile;

namespace OneSTools.EventLog
{
    internal class LgpReader : IDisposable
    {
        private readonly DateTimeZone _timeZone;
        private LgpRecordReader _records;
        private bool _disposedValue;
        private FileStream _fileStream;
        private readonly LgfReader _lgfReader;
        private readonly DateTime _skipEventsBeforeDate;

        public LgpReader(string lgpPath, DateTimeZone timeZone, LgfReader lgfReader, DateTime skipEventsBeforeDate)
        {
            LgpPath = lgpPath;
            LgpFileName = Path.GetFileName(lgpPath);
            _timeZone = timeZone;
            _lgfReader = lgfReader;
            _skipEventsBeforeDate = skipEventsBeforeDate;
        }

        public string LgpPath { get; }
        internal long Position => _records.Position;
        public string LgpFileName { get; }
        internal Action<long> Filtered { get; set; }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        public EventLogItem ReadNextEventLogItem(CancellationToken cancellationToken = default)
        {
            if (_disposedValue)
                throw new ObjectDisposedException(nameof(LgpReader));

            if (_records == null) SetPosition(0);

            while (_records.Read(cancellationToken))
            {
                var item = ReadRecord(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (item != null) item.LgfEndPosition = _lgfReader.GetPosition();
                _records.Advance();
                if (item != null) return item;
                Filtered?.Invoke(Position);
            }
            return null;
        }

        public void SetPosition(long position)
        {
            if (_disposedValue) throw new ObjectDisposedException(nameof(LgpReader));
            _fileStream ??= new FileStream(LgpPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            _records = new LgpRecordReader(_fileStream, position);
        }

        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime LatestDate = Epoch.AddSeconds(uint.MaxValue);

        private DateTime? StoredTime(DateTime local)
        {
            // DateTime('UTC') stores unsigned seconds since 1970.
            if (local.Year < 1969 || local.Year > 2106) return null;
            var utc = _timeZone.ToUtc(local);
            return utc >= Epoch && utc <= LatestDate ? utc : (DateTime?)null;
        }

        private DateTime? EventTime(string timestamp) =>
            DateTime.TryParseExact(timestamp, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime local) ? StoredTime(local) : null;

        private EventLogItem Error(string reason, DateTime? utc, CancellationToken token)
        {
            _records.ConfirmBoundary(token);
            string replacement = "";
            if (utc == null)
            {
                utc = EventTime(Path.GetFileNameWithoutExtension(LgpFileName));
                replacement = utc.HasValue ? " date=FileName" : " date=UnixEpoch";
            }
            return new EventLogItem
            {
                DateTime = utc ?? Epoch,
                TransactionDateTime = Epoch,
                FileName = LgpFileName,
                EndPosition = Position,
                Event = "EventLogExporter.ReadError",
                Severity = "Ошибка",
                Comment = $"code={reason} start={_records.Start} end={Position}{replacement}"
            };
        }

        private EventLogItem ReadRecord(CancellationToken token)
        {
            var utc = EventTime(_records.Timestamp);
            if (utc < _skipEventsBeforeDate)
            {
                _records.ConfirmBoundary(token);
                return null;
            }
            if (_records.Error != null) return Error(_records.Error, utc, token);
            EventLogItem item;
            BracketsNode data;
            try
            {
                if (!utc.HasValue) return Error("InvalidRecord", null, token);
                data = new LgpRecordParser(_records.Content(token), token).Parse();
                item = ParseFields(data, utc.Value);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException ||
                                       ex is ArgumentOutOfRangeException || ex is DecoderFallbackException)
            {
                return Error("InvalidRecord", utc, token);
            }

            // LGF failures must be retried, never converted into a skipped LGP row.
            ResolveReferences(item, data, token);
            return item;
        }

        private static string Value(BracketsNode node, int index)
        {
            if (index >= node.Count || !node[index].IsValueNode) throw new FormatException();
            return node[index].Text;
        }

        private static long Hex(string value)
        {
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value.Substring(2);
            return long.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        private EventLogItem ParseFields(BracketsNode data, DateTime utc)
        {
            if (data.Count < LgpRecordReader.RequiredFields || data[2].IsValueNode || data[11].IsValueNode) throw new FormatException();
            var transaction = data[2];
            long time = Hex(Value(transaction, 0));
            if (time < 0) throw new FormatException();
            var local = DateTime.MinValue.AddSeconds(time / 10000);
            var transactionUtc = local == DateTime.MinValue ? local : StoredTime(local) ?? throw new FormatException();
            var result = new EventLogItem
            {
                DateTime = utc,
                FileName = LgpFileName,
                EndPosition = Position,
                TransactionStatus = GetTransactionPresentation(Value(data, 1)),
                TransactionNumber = Hex(Value(transaction, 1)),
                TransactionDateTime = transactionUtc,
                Connection = long.Parse(Value(data, 6), CultureInfo.InvariantCulture),
                Severity = GetSeverityPresentation(Value(data, 8)),
                Comment = Value(data, 9),
                DataPresentation = Value(data, 12),
                Session = long.Parse(Value(data, 16), CultureInfo.InvariantCulture)
            };
            var text = new StringBuilder();
            AppendData(text, data[11]);
            result.Data = text.ToString().Trim();
            foreach (int i in ReferenceFields)
                if (!int.TryParse(Value(data, i), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id < 0)
                    throw new FormatException();
            return result;
        }

        private static readonly int[] ReferenceFields = { 3, 4, 5, 7, 10, 13, 14, 15 };

        private void ResolveReferences(EventLogItem item, BracketsNode data, CancellationToken token)
        {
            string Lookup(ObjectType type, int index)
            {
                var value = _lgfReader.GetObjectValue(type, data[index], token);
                token.ThrowIfCancellationRequested();
                return value ?? throw new InvalidDataException("Missing LGF reference.");
            }
            (string, string) Referenced(ObjectType type, int index)
            {
                var pair = _lgfReader.GetReferencedObjectValue(type, data[index], token);
                token.ThrowIfCancellationRequested();
                if (pair.Value == null) throw new InvalidDataException("Missing LGF reference.");
                return pair;
            }

            (item.User, item.UserUuid) = Referenced(ObjectType.Users, 3);
            item.Computer = Lookup(ObjectType.Computers, 4);
            item.Application = GetApplicationPresentation(Lookup(ObjectType.Applications, 5));
            item.Event = GetEventPresentation(Lookup(ObjectType.Events, 7));
            (item.Metadata, item.MetadataUuid) = Referenced(ObjectType.Metadata, 10);
            item.Server = Lookup(ObjectType.Servers, 13);
            var main = Lookup(ObjectType.MainPorts, 14);
            var add = Lookup(ObjectType.AddPorts, 15);
            if (main != "") item.MainPort = int.Parse(main, CultureInfo.InvariantCulture);
            if (add != "") item.AddPort = int.Parse(add, CultureInfo.InvariantCulture);
        }

        private static void AppendData(StringBuilder text, BracketsNode node)
        {
            switch (Value(node, 0))
            {
                case "R":
                case "S":
                    text.Append(Value(node, 1));
                    break;
                case "B":
                    text.Append(Value(node, 1) switch
                    {
                        "0" => "false",
                        "1" => "true",
                        _ => throw new FormatException()
                    });
                    break;
                case "P":
                    var items = node[1];
                    if (items.IsValueNode) throw new FormatException();
                    for (int i = 1; i < items.Count; i++)
                    {
                        int start = text.Length;
                        text.Append($"Item {i}: ");
                        int prefix = text.Length;
                        AppendData(text, items[i]);
                        if (text.Length == prefix) text.Length = start;
                        else text.AppendLine();
                    }
                    break;
            }
        }

        private static string GetTransactionPresentation(string str)
        {
            return str switch
            {
                "U" => "Зафиксирована",
                "C" => "Отменена",
                "R" => "Не завершена",
                "N" => "Нет транзакции",
                _ => ""
            };
        }

        private static string GetSeverityPresentation(string str)
        {
            return str switch
            {
                "I" => "Информация",
                "E" => "Ошибка",
                "W" => "Предупреждение",
                "N" => "Примечание",
                _ => ""
            };
        }

        private static string GetApplicationPresentation(string str)
        {
            return str switch
            {
                "1CV8" => "Толстый клиент",
                "1CV8C" => "Тонкий клиент",
                "WebClient" => "Веб-клиент",
                "Designer" => "Конфигуратор",
                "COMConnection" => "Внешнее соединение (COM, обычное)",
                "WSConnection" => "Сессия web-сервиса",
                "BackgroundJob" => "Фоновое задание",
                "SystemBackgroundJob" => "Системное фоновое задание",
                "SrvrConsole" => "Консоль кластера",
                "COMConsole" => "Внешнее соединение (COM, административное)",
                "JobScheduler" => "Планировщик заданий",
                "Debugger" => "Отладчик",
                "RAS" => "Сервер администрирования",
                _ => str
            };
        }

        private static string GetEventPresentation(string str)
        {
            return str switch
            {
                "_$Access$_.Access" => "Доступ.Доступ",
                "_$Access$_.AccessDenied" => "Доступ.Отказ в доступе",
                "_$Data$_.Delete" => "Данные.Удаление",
                "_$Data$_.DeletePredefinedData" => " Данные.Удаление предопределенных данных",
                "_$Data$_.DeleteVersions" => "Данные.Удаление версий",
                "_$Data$_.New" => "Данные.Добавление",
                "_$Data$_.NewPredefinedData" => "Данные.Добавление предопределенных данных",
                "_$Data$_.NewVersion" => "Данные.Добавление версии",
                "_$Data$_.Pos" => "Данные.Проведение",
                "_$Data$_.PredefinedDataInitialization" => "Данные.Инициализация предопределенных данных",
                "_$Data$_.PredefinedDataInitializationDataNotFound" =>
                    "Данные.Инициализация предопределенных данных.Данные не найдены",
                "_$Data$_.SetPredefinedDataInitialization" => "Данные.Установка инициализации предопределенных данных",
                "_$Data$_.SetStandardODataInterfaceContent" => "Данные.Изменение состава стандартного интерфейса OData",
                "_$Data$_.TotalsMaxPeriodUpdate" => "Данные.Изменение максимального периода рассчитанных итогов",
                "_$Data$_.TotalsMinPeriodUpdate" => "Данные.Изменение минимального периода рассчитанных итогов",
                "_$Data$_.Post" => "Данные.Проведение",
                "_$Data$_.Unpost" => "Данные.Отмена проведения",
                "_$Data$_.Update" => "Данные.Изменение",
                "_$Data$_.UpdatePredefinedData" => "Данные.Изменение предопределенных данных",
                "_$Data$_.VersionCommentUpdate" => "Данные.Изменение комментария версии",
                "_$InfoBase$_.ConfigExtensionUpdate" => "Информационная база.Изменение расширения конфигурации",
                "_$InfoBase$_.ConfigUpdate" => "Информационная база.Изменение конфигурации",
                "_$InfoBase$_.DBConfigBackgroundUpdateCancel" => "Информационная база.Отмена фонового обновления",
                "_$InfoBase$_.DBConfigBackgroundUpdateFinish" => "Информационная база.Завершение фонового обновления",
                "_$InfoBase$_.DBConfigBackgroundUpdateResume" =>
                    "Информационная база.Продолжение (после приостановки) процесса фонового обновления",
                "_$InfoBase$_.DBConfigBackgroundUpdateStart" => "Информационная база.Запуск фонового обновления",
                "_$InfoBase$_.DBConfigBackgroundUpdateSuspend" =>
                    "Информационная база.Приостановка (пауза) процесса фонового обновления",
                "_$InfoBase$_.DBConfigExtensionUpdate" => "Информационная база.Изменение расширения конфигурации",
                "_$InfoBase$_.DBConfigExtensionUpdateError" =>
                    "Информационная база.Ошибка изменения расширения конфигурации",
                "_$InfoBase$_.DBConfigUpdate" => "Информационная база.Изменение конфигурации базы данных",
                "_$InfoBase$_.DBConfigUpdateError" => "Информационная база.Ошибка изменения конфигурации базы данных",
                "_$InfoBase$_.DBConfigUpdateStart" => "Информационная база.Запуск обновления конфигурации базы данных",
                "_$InfoBase$_.DumpError" => "Информационная база.Ошибка выгрузки в файл",
                "_$InfoBase$_.DumpFinish" => "Информационная база.Окончание выгрузки в файл",
                "_$InfoBase$_.DumpStart" => "Информационная база.Начало выгрузки в файл",
                "_$InfoBase$_.EraseData" => " Информационная база.Удаление данных информационной баз",
                "_$InfoBase$_.EventLogReduce" => "Информационная база.Сокращение журнала регистрации",
                "_$InfoBase$_.EventLogReduceError" => "Информационная база.Ошибка сокращения журнала регистрации",
                "_$InfoBase$_.EventLogSettingsUpdate" => "Информационная база.Изменение параметров журнала регистрации",
                "_$InfoBase$_.EventLogSettingsUpdateError" =>
                    "Информационная база.Ошибка при изменение настроек журнала регистрации",
                "_$InfoBase$_.InfoBaseAdmParamsUpdate" =>
                    "Информационная база.Изменение параметров информационной базы",
                "_$InfoBase$_.InfoBaseAdmParamsUpdateError" =>
                    "Информационная база.Ошибка изменения параметров информационной базы",
                "_$InfoBase$_.IntegrationServiceActiveUpdate" =>
                    "Информационная база.Изменение активности сервиса интеграции",
                "_$InfoBase$_.IntegrationServiceSettingsUpdate" =>
                    "Информационная база.Изменение настроек сервиса интеграции",
                "_$InfoBase$_.MasterNodeUpdate" => "Информационная база.Изменение главного узла",
                "_$InfoBase$_.PredefinedDataUpdate" => "Информационная база.Обновление предопределенных данных",
                "_$InfoBase$_.RegionalSettingsUpdate" => "Информационная база.Изменение региональных установок",
                "_$InfoBase$_.RestoreError" => "Информационная база.Ошибка загрузки из файла",
                "_$InfoBase$_.RestoreFinish" => "Информационная база.Окончание загрузки из файла",
                "_$InfoBase$_.RestoreStart" => "Информационная база.Начало загрузки из файла",
                "_$InfoBase$_.SecondFactorAuthTemplateDelete" =>
                    "Информационная база.Удаление шаблона вторго фактора аутентификации",
                "_$InfoBase$_.SecondFactorAuthTemplateNew" =>
                    "Информационная база.Добавление шаблона вторго фактора аутентификации",
                "_$InfoBase$_.SecondFactorAuthTemplateUpdate" =>
                    "Информационная база.Изменение шаблона вторго фактора аутентификации",
                "_$InfoBase$_.SetPredefinedDataUpdate" =>
                    "Информационная база.Установить обновление предопределенных данных",
                "_$InfoBase$_.TARImportant" => "Тестирование и исправление.Ошибка",
                "_$InfoBase$_.TARInfo" => "Тестирование и исправление.Сообщение",
                "_$InfoBase$_.TARMess" => "Тестирование и исправление.Предупреждение",
                "_$Job$_.Cancel" => "Фоновое задание.Отмена",
                "_$Job$_.Error" => "Фоновое задание.Ошибка выполнения",
                "_$Job$_.Fail" => "Фоновое задание.Ошибка выполнения",
                "_$Job$_.Finish" => "Фоновое задание.Успешное завершение",
                "_$Job$_.Start" => "Фоновое задание.Запуск",
                "_$Job$_.Succeed" => "Фоновое задание.Успешное завершение",
                "_$Job$_.Terminate" => "Фоновое задание.Принудительное завершение",
                "_$Licensing$_.ConfigUpdate" => "Лицензирование.Обновление конфигурации",
                "_$OpenIDProvider$_.NegativeAssertion" => "Провайдер OpenID.Отклонено",
                "_$OpenIDProvider$_.PositiveAssertion" => "Провайдер OpenID.Подтверждено",
                "_$PerformError$_" => "Ошибка выполнения",
                "_$Session$_.Authentication" => "Сеанс.Аутентификация",
                "_$Session$_.AuthenticationError" => "Сеанс.Ошибка аутентификации",
                "_$Session$_.AuthenticationFirstFactor" => "Сеанс.Аутентификация первый фактор",
                "_$Session$_.ConfigExtensionApplyError" => "Сеанс.Ошибка применения расширения конфигурации",
                "_$Session$_.Finish" => "Сеанс.Завершение",
                "_$Session$_.Start" => "Сеанс.Начало",
                "_$Transaction$_.Begin" => "Транзакция.Начало",
                "_$Transaction$_.Commit" => "Транзакция.Фиксация",
                "_$Transaction$_.Rollback" => "Транзакция.Отмена",
                "_$User$_.AuthenticationLock" => "Пользователи.Блокировка аутентификации",
                "_$User$_.AuthenticationUnlock" => "Пользователи.Разблокировка аутентификации",
                "_$User$_.AuthenticationUnlockError " => "Пользователи.Ошибка разблокировки аутентификации",
                "_$User$_.Delete" => "Пользователи.Удаление",
                "_$User$_.DeleteError" => "Пользователи.Ошибка удаления",
                "_$User$_.New" => "Пользователи.Добавление",
                "_$User$_.NewError" => "Пользователи.Ошибка добавления",
                "_$User$_.Update" => "Пользователи.Изменение",
                "_$User$_.UpdateError" => "Пользователи. Ошибка изменения",
                _ => str
            };
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposedValue) return;

            _fileStream?.Dispose();
            _fileStream = null;
            _records = null;
            _disposedValue = true;
        }

        ~LgpReader()
        {
            Dispose(false);
        }
    }
}
