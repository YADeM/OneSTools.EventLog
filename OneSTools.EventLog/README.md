# OneSTools.EventLog
[![Nuget](https://img.shields.io/nuget/v/OneSTools.EventLog)](https://www.nuget.org/packages/OneSTools.EventLog)<br>
Библиотека для чтения и парсинга данных журнала регистрации 1С

Начиная с версии форка 2.0.0 файлы LGP читаются по возрастанию имён. Позиция `EndPosition` указывает на байт за закрывающей скобкой события. Неполная запись задерживает переход к следующему файлу. При повреждении записи с подтверждёнными границами возвращается `EventLogItem` с именем события `EventLogExporter.ReadError`. [Описание ограничений и кодов ошибок](../ci/windows/README.md#повреждённые-записи).

Чтение журнала регистрации осуществляется с помощью класса **EventLogReader**. Конструктор класса принимает в качестве аргумента экземпляр класса **EventLogReaderSettings**, содержащий свойства:  
1. *LogFolder* - путь к каталогу журнала регистрации 1С.  
2. *LiveMode* - если свойство выставлено в true, то при достижении конца файла метод **ReadNextEventLogItem** не будет возвращать null, а будет ожидать появления в файле новой порции данных. Если false - то при достижении конца файла, вместо экземпляра класса **EventLogItem** будет возвращено null.
3. *ReadingTimeout* - Количество миллисекунд, сколько класс будет ожидать появления новых данных при достижении конца файла. В режиме **LiveMode** при истечении времени ожидания возникает **EventLogReaderTimeoutException**. При незавершённой записи это исключение возможно и в архивном режиме.
4. *LgpFileName* - наименование **lgp** файла, с которого требуется начать чтение журнала.  
5. *LgpStartPosition* - позиция (в байтах) **lgp** файла, с которой требуется начать чтение журнала.  
6. *LgfStartPosition* - позиция (в байтах) **lgf** файла, с которой требуется начать чтение журнала.  
7. *ItemId* - последний выданный номер. Следующее событие получит **Id** на единицу больше.
8. *TimeZone* - часовой пояс (в формате IANA Time Zone Database), в котором записан журнал регистрации. По умолчанию - часовой пояс системы.  

*Параметры 4-7 нужны, если предполагается использование библиотеки в качестве ядра службы, работа которой может быть приостановлена и возобновлена в любое время. Предполагается что служба может возобновить состояние ридера с последующим продолжением чтения данных с последней сохраненной (во внешней системе) позиции.*  

Пример использования библиотеки:  
```csharp
var eventLogReaderSettings = new EventLogReaderSettings
{
    LogFolder = "C:\\LogFolder",
    LiveMode = true,
    ReadingTimeout = 2 * 1000
};

using var eventLogReader = new EventLogReader(eventLogReaderSettings);

while (true)
{
    try
    {
        var item = eventLogReader.ReadNextEventLogItem();
        if (item is null) break;
        Console.WriteLine($"{item.Id} {item.Event} {item.FileName} {item.EndPosition}");
    }
    catch (EventLogReaderTimeoutException) when (eventLogReaderSettings.LiveMode)
    {
        // Wait for the next event or completion of the current one.
        continue;
    }
}
```
