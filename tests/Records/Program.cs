using System.Text;
using NodaTime;
using OneSTools.EventLog;

const string Header = "\ufeff1CV8LOG(ver 2.0)\r\n";
const string Prefix = Header + "00000000-0000-0000-0000-000000000000\r\n";
const string Fragment = "{20250301000000,N,1,2,3,4,5,6,7,";
const string FileName = "20250301000000.lgp";
var folder = Directory.CreateTempSubdirectory("lgp-records-");
string lgf = Path.Combine(folder.FullName, "1Cv8.lgf");
string lgp = Path.Combine(folder.FullName, FileName);

static void Check(bool success, string reason)
{
    if (!success) throw new Exception(reason);
}

static string Record(string comment, int eventId = 0) =>
    "{20250301123456,N,\r\n{0,0},0,0,0,1," + eventId + ",I,\"" + comment +
    "\",0,\r\n{\"U\"},\"\",0,0,0,1,0,\r\n{0}\r\n}";

EventLogReader Open(long position = 0, long lastId = 0, DateTime skipBefore = default) => new(new EventLogReaderSettings
{
    LogFolder = folder.FullName,
    LiveMode = false,
    ReadingTimeout = 1,
    LgpFileName = FileName,
    LgpStartPosition = position,
    ItemId = lastId,
    SkipEventsBeforeDate = skipBefore,
    TimeZone = DateTimeZone.Utc
});

void Dictionary()
{
    foreach (var (code, expected) in new[]
    {
        ("_$Job$_.Fail", "Фоновое задание.Ошибка выполнения"),
        ("_$Job$_.Succeed", "Фоновое задание.Успешное завершение"),
        ("_$PerformError$_", "Ошибка выполнения"),
        ("Custom.Event", "Custom.Event"),
        ("_$Job$_.Error", "Фоновое задание.Ошибка выполнения"),
        ("_$Job$_.Finish", "Фоновое задание.Успешное завершение"),
        ("_$InfoBase$_.DBConfigUpdateError", "Информационная база.Ошибка изменения конфигурации базы данных"),
        ("_$Licensing$_.ConfigUpdate", "Лицензирование.Обновление конфигурации")
    })
    {
        File.WriteAllText(lgf, Header + "{4,\"" + code + "\",1}");
        File.WriteAllText(lgp, Prefix + Record("event", 1) + "\r\n");
        using var reader = Open();
        Check(reader.ReadNextEventLogItem()?.Event == expected, "Event presentation for " + code);
    }
}

static long Bytes(string s) => Encoding.UTF8.GetByteCount(s);

static void Expect<T>(Action action, string reason) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception(reason);
}

void Boundaries()
{
    foreach (var padding in new[] { new string(' ', 50), new string('\t', 70000) })
    {
        var indented = Prefix + Record("indented").Insert(1, padding).Insert(15 + padding.Length, padding);
        File.WriteAllText(lgp, indented);
        using var reader = Open();
        var item = reader.ReadNextEventLogItem();
        Check(item?.Comment == "indented" && item.EndPosition == Bytes(indented) &&
            item.DateTime == new DateTime(2025, 3, 1, 12, 34, 56, DateTimeKind.Utc),
            "The original timestamp must survive whitespace around the first field");
    }

    const string text = "проверка 🚀 \"\"},\r\n{\"\" }";
    string first = Prefix + Record(text);
    string second = Record("дописано");
    string all = first + ",\r\n" + second;
    File.WriteAllText(lgp, all);
    using (var reader = Open())
    {
        var item = reader.ReadNextEventLogItem();
        Check(item?.EndPosition == Bytes(first) && item.Comment == text && item.Id == 1, "First UTF-8 byte position");
        var next = reader.ReadNextEventLogItem();
        Check(next?.EndPosition == Bytes(all) && next.Comment == "дописано" && next.Id == 2, "Second UTF-8 byte position");
        Check(reader.ReadNextEventLogItem() == null, "EOF after second record");
    }

    // Older checkpoints could point into the CRLF separator or one byte past EOF.
    foreach (var offset in new[] { 0, 1, 2, 3 })
    {
        using var reader = Open(Bytes(first) + offset, 1);
        Check(reader.ReadNextEventLogItem()?.Comment == "дописано", "Legacy separator " + offset);
    }
    File.WriteAllText(lgp, first);
    using (var reader = Open(Bytes(first) + 1, 1))
    {
        Check(reader.ReadNextEventLogItem() == null, "Legacy EOF+1");
        File.AppendAllText(lgp, second);
        Check(reader.ReadNextEventLogItem()?.Comment == "дописано", "Append after legacy EOF+1");
    }

    var bytes = Encoding.UTF8.GetBytes(first);
    int split = Array.IndexOf(bytes, (byte)0xf0) + 1;
    File.WriteAllBytes(lgp, bytes[..split]);
    using (var reader = Open())
    {
        for (int retry = 0; retry < 2; retry++)
            Expect<EventLogReaderTimeoutException>(() => reader.ReadNextEventLogItem(), "Incomplete tail advanced");
        using (var append = File.Open(lgp, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            append.Write(bytes.AsSpan(split));
        var item = reader.ReadNextEventLogItem();
        Check(item?.Comment == text && item.Id == 1 && item.EndPosition == bytes.Length, "Resume inside UTF-8 code point");
        Check(reader.ReadNextEventLogItem() == null, "Tail returned only once");
    }
}

static void CheckError(EventLogItem item, string reason, long start, long end, long id, bool validDate = true)
{
    Check(item?.Event == "EventLogExporter.ReadError" && item.Severity == "Ошибка", "Explicit error row");
    Check(item.FileName == FileName && item.EndPosition == end && item.Id == id, "Error coordinates");
    Check(item.Comment == $"code={reason} start={start} end={end}" + (validDate ? "" : " date=FileName"),
        "Only diagnostic code and coordinates");
    var expected = validDate ? new DateTime(2025, 3, 1, 12, 34, 56, DateTimeKind.Utc) : new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    Check(item.DateTime == expected && item.DateTime.Kind == DateTimeKind.Utc, "UTC event date");
    Check(item.Data == "" && item.DataPresentation == "" && item.User == "", "No raw data in diagnostics");
}

void CorruptRecords()
{
    foreach (string comment in new[] { "{20250301000000,N,", "},{20250301000000,N,", "{20250301000000,N,{1,1}," })
    {
        var damaged = Record(comment).Replace("{0,0}", "wrong");
        File.WriteAllText(lgp, Prefix + damaged);
        using var reader = Open();
        CheckError(reader.ReadNextEventLogItem(), "InvalidRecord", Bytes(Prefix), Bytes(Prefix + damaged), 1);
        Check(reader.ReadNextEventLogItem() == null, "A date literal in a comment must not delay an error row");
    }

    string first = Prefix + Record("первое") + ",\r\n";
    var invalidUtf8 = Encoding.UTF8.GetBytes(Record("BAD"));
    invalidUtf8[Array.IndexOf(invalidUtf8, (byte)'A')] = 0xff;
    foreach (var (bad, validDate) in new[]
    {
        (Encoding.UTF8.GetBytes("{20250301123456,N,\"private\"}"), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("{0,0}", "wrong")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("{0,0}", "{10000,1}")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace(",N,", ",N\"mid\",")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace(",N,", ",\"value\"tail,")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("{0,0}", "{0,not-hex}")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace(",1,0,I,", ",bad,0,I,")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("{\"U\"}", "{\"B\",2}")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("{\"U\"}", "{\"P\",{1,{\"B\",wrong}}}")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("{\"U\"}", "{\"P\",{1,{\"R\"}}}")), true),
        (Encoding.UTF8.GetBytes(Record("private").Replace("20250301123456", "\"\"\"20250301123456\"\"\"")), false),
        (Encoding.UTF8.GetBytes(Record("private").Replace("20250301123456", "bad-date")), false),
        (Encoding.UTF8.GetBytes(Record("private").Replace("20250301123456", "\"20250301,123456\"")), false),
        (Encoding.UTF8.GetBytes(Record("private").Replace("20250301123456", "25000101000000")), false),
        (invalidUtf8, true)
    })
    {
        long end = Bytes(first) + bad.Length;
        File.WriteAllBytes(lgp, [.. Encoding.UTF8.GetBytes(first), .. bad, .. Encoding.UTF8.GetBytes(Record("last"))]);
        using (var reader = Open())
        {
            Check(reader.ReadNextEventLogItem()?.Comment == "первое", "Normal event before malformed record");
            CheckError(reader.ReadNextEventLogItem(), "InvalidRecord", Bytes(first), end, 2, validDate);
            var next = reader.ReadNextEventLogItem();
            Check(next?.Id == 3 && next.Comment == "last", "Normal event after malformed record");
        }
        using var resumed = Open(end, 2);
        Check(resumed.ReadNextEventLogItem()?.Comment == "last" && resumed.ReadNextEventLogItem() == null,
            "Do not repeat error after restart");
    }
}

void Limits()
{
    const int limit = 16 * 1024 * 1024;
    using (var file = File.Create(lgp))
    {
        var spaces = Encoding.ASCII.GetBytes(new string(' ', 65536));
        file.WriteByte((byte)'{');
        for (int i = 0; i < limit / spaces.Length; i++) file.Write(spaces);
        file.Write(Encoding.UTF8.GetBytes(Record("too large")[1..]));
    }
    using (var reader = Open())
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        CheckError(reader.ReadNextEventLogItem(), "RecordTooLarge", 0, limit + Bytes(Record("too large")), 1);
        Check(GC.GetAllocatedBytesForCurrentThread() - before < 2 * 1024 * 1024, "Unbounded timestamp whitespace");
    }
    string first = Prefix + Record("before") + ",\r\n";
    var halves = Record("SPLIT").Split("SPLIT");
    byte[] chunk = Encoding.UTF8.GetBytes(new string('я', 32768));
    byte[] suffix = Encoding.UTF8.GetBytes(Fragment + "\"\"}}{продолжение" + halves[1]);

    void Write(int size)
    {
        using var file = File.Create(lgp);
        file.Write(Encoding.UTF8.GetBytes(first + halves[0]));
        int remaining = size - (int)Bytes(halves[0]) - suffix.Length;
        if (remaining % 2 != 0) { file.WriteByte((byte)'!'); remaining--; }
        while (remaining > 0)
        {
            int length = Math.Min(remaining, chunk.Length);
            file.Write(chunk, 0, length);
            remaining -= length;
        }
    }

    Write(limit + 1);
    long start = Bytes(first);
    long end = start + limit + 1;
    using (var reader = Open())
    {
        Check(reader.ReadNextEventLogItem()?.Comment == "before", "Normal event before oversized record");
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var stop = new CancellationTokenSource(1))
        {
            try { Check(reader.ReadNextEventLogItem(stop.Token) == null && stop.IsCancellationRequested, "Cancellation"); }
            catch (OperationCanceledException) { Check(stop.IsCancellationRequested, "Unexpected cancellation"); }
        }
        Expect<EventLogReaderTimeoutException>(() => reader.ReadNextEventLogItem(), "Oversized tail must wait");
        File.AppendAllText(lgp, Encoding.UTF8.GetString(suffix) + ",\r\n" + Record("after"));
        CheckError(reader.ReadNextEventLogItem(), "RecordTooLarge", start, end, 2);
        Check(GC.GetAllocatedBytesForCurrentThread() - before < 2 * 1024 * 1024, "Oversized record allocated a payload");
        Check(reader.ReadNextEventLogItem()?.Comment == "after", "Normal event after oversized record");
    }

    using (var reader = Open(end, 2))
        Check(reader.ReadNextEventLogItem()?.Id == 3 && reader.ReadNextEventLogItem() == null, "Restart after oversized record");

    Write(limit);
    File.AppendAllText(lgp, Encoding.UTF8.GetString(suffix));
    using (var reader = Open(start, 1))
    {
        var item = reader.ReadNextEventLogItem();
        Check(item?.EndPosition == start + limit && item.Comment.EndsWith("продолжение"), "Exactly 16 MiB is valid");
    }

    foreach (var (bad, reason) in new[]
    {
        ("{20250301123456," + new string('{', 10000) + "0" + new string('}', 10001), "NestingTooDeep"),
        ("{20250301123456," + string.Concat(Enumerable.Repeat("0,", 65536)) + "0}", "TooManyFields")
    })
    {
        File.WriteAllText(lgp, bad + Record("after"));
        using var reader = Open();
        CheckError(reader.ReadNextEventLogItem(), reason, 0, Bytes(bad), 1);
        Check(reader.ReadNextEventLogItem()?.Comment == "after", "Normal event after " + reason);
    }
}

void FilterQuotedFragments()
{
    var old = Record("old", 1).Replace("20250301123456", "20240201120000");
    var latest = Record("new", 1).Replace(",N,", ",\"N\",").Replace("20250301123456", "20250303120000");
    foreach (var status in new[] { "N", "\"N\"" })
    {
        var record = Record(Fragment, 1).Replace(",N,\r\n", "," + status + ",\r\n");
        var text = Prefix + old + ",\r\n" + record + ",\r\n" + latest;
        File.WriteAllText(lgp, text);
        foreach (var day in new[] { 2, 1 })
        {
            using var reader = Open(skipBefore: new DateTime(2025, 3, day, 0, 0, 0, DateTimeKind.Utc));
            if (day == 1)
                Check(reader.ReadNextEventLogItem() is { Id: 1, Comment: Fragment }, "Preserve a literal event fragment");
            var item = reader.ReadNextEventLogItem();
            Check(item?.Comment == "new" && item.Id == (day == 1 ? 2 : 1) && item.EndPosition == Bytes(text),
                "Filter a quoted fragment by the outer timestamp");
            Check(reader.ReadNextEventLogItem() == null, "EOF after date filter");
        }
    }
}

void QuotedFragments()
{
    foreach (var comment in new[] { Fragment, "},{", "},{\"\"x\"\"" + Fragment,
        "},{20250301000000,N,{0,0},0,0,0,1,0,I," })
    foreach (var status in new[] { "N", "\"N\"" })
    {
        var record = Record(comment, 1).Replace(",N,\r\n", "," + status + ",\r\n");
        var bad = record.Replace("\r\n{0,0}", "\r\nwrong");
        var first = Prefix + bad;
        foreach (var suffix in new[] { "", ",\r\n" + bad + ",\r\n" + Record("last", 1) })
        {
            File.WriteAllText(lgp, first + suffix);
            using var reader = Open();
            CheckError(reader.ReadNextEventLogItem(), "InvalidRecord", Bytes(Prefix), Bytes(first), 1);
            if (suffix != "")
            {
                var start = Bytes(first + ",\r\n");
                CheckError(reader.ReadNextEventLogItem(), "InvalidRecord", start, start + Bytes(bad), 2);
                Check(reader.ReadNextEventLogItem() is { Id: 3, Comment: "last" }, "Resume after quoted fragments");
            }
            Check(reader.ReadNextEventLogItem() == null, "One marker per bounded record");
        }
    }
}

void QuotedFieldIsolation()
{
    var record = Prefix + Record(Fragment, 1);
    foreach (var bad in new[]
    {
        record.Replace(",N,\r\n", ",N\"mid\",\r\n"),
        record.Replace(",N,\r\n", ",\"value\"tail,\r\n"),
        record.Replace("{\"U\"},\"\"", "{\"U\"},\"value\"tail")
    })
    {
        File.WriteAllText(lgp, bad);
        using var reader = Open();
        CheckError(reader.ReadNextEventLogItem(), "InvalidRecord", Bytes(Prefix), Bytes(bad), 1);
    }
}

void UnclosedBeforeSeparators()
{
    var next = Record(",0,0,0,0,0,0,0,0,0,0,0,0,0,0,0},{", 1);
    foreach (var broken in new[] { "{20250301123456,N,\"", Record("SPLIT", 1).Split("SPLIT")[0] })
    {
        File.WriteAllText(lgp, Prefix + broken + "not closed },\r\n" + next);
        using var reader = Open();
        Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(),
            "A broken record cannot be completed by separators in the following comment");
    }
}

void UnclosedBeforeQuotedStatus()
{
    const string broken = Prefix + "{20250301123456,N,\"not closed },\r\n";
    var next = Record("},{", 1).Replace(",N,", ",\"N\",");
    foreach (var tail in new[] { next[..^1], next + ",\r\n" + Record("last", 1) })
    {
        File.WriteAllText(lgp, broken + tail);
        foreach (var skip in new[] { default(DateTime), new DateTime(2025, 3, 2, 0, 0, 0, DateTimeKind.Utc) })
        {
            using var reader = Open(skipBefore: skip);
            for (int attempt = 0; attempt < 2; attempt++)
                Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(),
                    "A quoted status must not hide a false end inside the next comment");
        }
    }
}

void Recovery()
{
    File.WriteAllText(lgf, Header + "{4,\"Custom.Event\",1}");
    var missing = Record("needs LGF", 2);
    File.WriteAllText(lgp, Prefix + missing + ",\r\n" + Record("last"));
    using (var reader = Open())
    {
        for (int attempt = 0; attempt < 2; attempt++)
            Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(), "Missing LGF reference advanced");
    }
    File.AppendAllText(lgf, ",\r\n{4,\"_$Job$_.Error\",2}");
    using (var reader = Open())
    {
        var item = reader.ReadNextEventLogItem();
        Check(item?.Event == "Фоновое задание.Ошибка выполнения" && item.LgfEndPosition >= new FileInfo(lgf).Length,
            "Reference after LGF recovery");
    }

    string unclosed = Prefix + "{20250301123456,N,\"not closed }";
    File.WriteAllText(lgp, unclosed + Record("hidden"));
    using (var reader = Open())
    {
        for (int attempt = 0; attempt < 2; attempt++)
            Expect<EventLogReaderTimeoutException>(() => reader.ReadNextEventLogItem(), "Unclosed quote advanced");
    }

    string untilComment = unclosed + Record("SPLIT").Split("SPLIT")[0];
    File.WriteAllText(lgp, unclosed + Record("},{20250303000000,N,},{"));
    using (var reader = Open(skipBefore: new DateTime(2025, 3, 2, 0, 0, 0, DateTimeKind.Utc)))
    {
        for (int attempt = 0; attempt < 2; attempt++)
            Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(), "Date filter crossed a false boundary");
    }

    int padding = 64 * 1024 - (int)Bytes(untilComment) - 1;
    File.WriteAllText(lgp, unclosed + Record("},{").Replace("20250301123456", "\"20250301123456\""));
    using (var reader = Open())
        Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(), "A quoted timestamp hid the next record");
    foreach (string comment in new[] { "}", "hidden } inside", "},\r\n", new string('x', padding) + "}",
        "},{", "},{20250301000000,N,", new string('x', padding) + "},\r\n{" })
    {
        File.WriteAllText(lgp, unclosed + Record(comment));
        using var reader = Open();
        for (int attempt = 0; attempt < 2; attempt++)
            Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(), "False end inside the next comment");
    }

    File.WriteAllText(lgp, untilComment + "}");
    using (var reader = Open())
    {
        Expect<EventLogReaderTimeoutException>(() => reader.ReadNextEventLogItem(), "False end at a partial comment");
        File.AppendAllText(lgp, Record("SPLIT").Split("SPLIT")[1]);
        Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(), "False end after appending the comment");
    }

    File.WriteAllText(lgp, Record("ok") + "broken" + Record("ambiguous"));
    using (var reader = Open())
    {
        Check(reader.ReadNextEventLogItem()?.Comment == "ok", "No header");
        for (int attempt = 0; attempt < 2; attempt++)
            Expect<InvalidDataException>(() => reader.ReadNextEventLogItem(), "Ambiguous boundary advanced");
    }

    File.WriteAllText(lgp, "1CV8LOGT(ver 2.0)\r\n" + Record("ok").Replace("{0,0}", "{0x244f3cdff65b0,ff}").Replace("{\"U\"}",
        "{\"P\",{1,{\"S\",\"nested }\"},{\"B\",1}}}") + ",\r\n" + Record("bad").Replace("{0,0}", "{0,-ff}"));
    using (var reader = Open())
    {
        var item = reader.ReadNextEventLogItem();
        Check(item?.TransactionDateTime == new DateTime(2025, 3, 1, 1, 2, 3, DateTimeKind.Utc) &&
            item.TransactionNumber == 255, "Hexadecimal transaction timestamp and number");
        Check(item?.Data == "Item 1: nested }" + Environment.NewLine + "Item 2: true", "Complex data");
        Check(reader.ReadNextEventLogItem()?.Event == "EventLogExporter.ReadError", "Invalid signed hex");
    }

    File.WriteAllText(lgp, Prefix + "{20250301123456,incorrect},{invalid}");
    using (var reader = new EventLogReader(new EventLogReaderSettings
    {
        LogFolder = folder.FullName,
        LiveMode = false,
        LgpFileName = FileName,
        TimeZone = DateTimeZone.ForOffset(Offset.FromHours(3))
    }))
    {
        Check(reader.ReadNextEventLogItem()?.DateTime == new DateTime(2025, 3, 1, 9, 34, 56, DateTimeKind.Utc),
            "Event time converted to UTC");
        Check(reader.ReadNextEventLogItem()?.DateTime == new DateTime(2025, 2, 28, 21, 0, 0, DateTimeKind.Utc),
            "Fallback file time converted to UTC");
    }
    File.Move(lgp, Path.Combine(folder.FullName, "legacy.lgp"));
    using (var reader = new EventLogReader(new EventLogReaderSettings
    {
        LogFolder = folder.FullName,
        LiveMode = false,
        LgpFileName = "legacy.lgp"
    }))
    {
        reader.ReadNextEventLogItem();
        var item = reader.ReadNextEventLogItem();
        Check(item?.DateTime == DateTime.UnixEpoch && item.Comment.EndsWith(" date=UnixEpoch"), "Final UTC fallback");
    }
}

try
{
    Dictionary();
    Boundaries();
    CorruptRecords();
    Limits();
    FilterQuotedFragments();
    QuotedFragments();
    UnclosedBeforeSeparators();
    QuotedFieldIsolation();
    UnclosedBeforeQuotedStatus();
    Recovery();
    Console.WriteLine("OK Records");
}
finally
{
    folder.Delete(true);
}
