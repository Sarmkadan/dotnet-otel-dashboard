using Microsoft.Extensions.Time.Testing;

namespace DotnetOtelDashboard.Tests;

public class InMemoryTelemetryStoreConcurrencyTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyDictionary<string, string> NoAttributes = new Dictionary<string, string>();

    private const int WriterCount = 4;
    private const int ReaderCount = 3;
    private const int ItemsPerWriter = 300;
    private const int ReadIterations = 200;
    private const int MaxSpans = 256;
    private const int MaxLogRecords = 128;

    [Fact]
    public async Task WritesAndReadsWithClear_NoExceptionsAndResultsStayOrderedAndLimited()
    {
        var store = CreateStore();

        var writers = Enumerable.Range(0, WriterCount)
            .Select(writer => Task.Run(() => WriteAsync(store, writer, tieHeavy: true)))
            .ToArray();
        var readers = Enumerable.Range(0, ReaderCount)
            .Select(reader => Task.Run(() => ReadAsync(store, reader, allowClear: true)))
            .ToArray();

        await Task.WhenAll(writers.Concat(readers));

        var spans = await store.QuerySpansAsync(new SpanQuery(Limit: int.MaxValue));
        Assert.True(spans.Count <= MaxSpans);
        AssertNewestFirst(spans);
    }

    [Fact]
    public async Task WritesAndReadsWithoutClear_LeaveExactlyTheMostRecentWindow()
    {
        var store = CreateStore();

        var writers = Enumerable.Range(0, WriterCount)
            .Select(writer => Task.Run(() => WriteAsync(store, writer, tieHeavy: false)))
            .ToArray();
        var readers = Enumerable.Range(0, ReaderCount)
            .Select(reader => Task.Run(() => ReadAsync(store, reader, allowClear: false)))
            .ToArray();

        await Task.WhenAll(writers.Concat(readers));

        var spans = await store.QuerySpansAsync(new SpanQuery(Limit: int.MaxValue));
        AssertNewestFirst(spans);
        AssertMostRecentWindow(spans.Select(span => span.SpanId), MaxSpans);
        foreach (var writer in Enumerable.Range(0, WriterCount))
        {
            var survivors = spans.Count(span => span.TraceId == TraceIdFor(writer));
            var trace = await store.GetTraceAsync(TraceIdFor(writer));
            Assert.Equal(survivors, trace.Count);
            AssertOldestFirst(trace);
        }

        var logs = await store.QueryLogsAsync(new LogQuery(Limit: int.MaxValue));
        AssertLogsNewestFirst(logs);
        AssertMostRecentWindow(logs.Select(record => record.Body), MaxLogRecords);
    }

    // Each writer appends its own items in program order, so writer-local order is always preserved in the buffer.
    private static async Task WriteAsync(InMemoryTelemetryStore store, int writer, bool tieHeavy)
    {
        for (var seq = 0; seq < ItemsPerWriter; seq++)
        {
            // tieHeavy forces many equal StartTimes so the SpanId tie-break is exercised during reads.
            var start = tieHeavy ? Start.AddMilliseconds(seq % 5) : Start.AddMilliseconds(seq);
            await store.WriteSpansAsync([SpanFor(writer, seq, start)]);
            await store.WriteLogsAsync([LogFor(writer, seq, start)]);
        }
    }

    private static async Task ReadAsync(InMemoryTelemetryStore store, int reader, bool allowClear)
    {
        for (var i = 0; i < ReadIterations; i++)
        {
            var limit = 1 + (i % 25);

            var spans = await store.QuerySpansAsync(new SpanQuery(Limit: limit));
            Assert.True(spans.Count <= limit);
            AssertNewestFirst(spans);

            var trace = await store.GetTraceAsync(TraceIdFor(i % WriterCount));
            AssertOldestFirst(trace);

            var logs = await store.QueryLogsAsync(new LogQuery(Limit: limit));
            Assert.True(logs.Count <= limit);
            AssertLogsNewestFirst(logs);

            var services = await store.GetServiceNamesAsync();
            Assert.Equal(services.Count, services.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(services.Order(StringComparer.Ordinal).ToArray(), services.ToArray());

            if (allowClear && reader == 0 && i % 20 == 0)
            {
                await store.ClearAsync();
            }
        }
    }

    // Survivors must be exactly min(total, capacity) distinct items. Because each writer's items are inserted in order,
    // a writer's survivors are a contiguous run ending at its last item whenever it has any survivor.
    private static void AssertMostRecentWindow(IEnumerable<string> ids, int capacity)
    {
        var survivors = ids.Select(ParseId).ToArray();

        Assert.Equal(Math.Min(WriterCount * ItemsPerWriter, capacity), survivors.Length);
        Assert.Equal(survivors.Length, survivors.Distinct().Count());

        foreach (var group in survivors.GroupBy(survivor => survivor.Writer))
        {
            var seqs = group.Select(survivor => survivor.Seq).Order().ToArray();
            Assert.Equal(Enumerable.Range(ItemsPerWriter - seqs.Length, seqs.Length), seqs);
        }
    }

    private static void AssertNewestFirst(IReadOnlyList<SpanRecord> spans)
    {
        for (var i = 1; i < spans.Count; i++)
        {
            var previous = spans[i - 1];
            var current = spans[i];
            var ordered = previous.StartTime > current.StartTime
                || (previous.StartTime == current.StartTime && string.CompareOrdinal(previous.SpanId, current.SpanId) < 0);
            Assert.True(ordered, $"Span {previous.SpanId} is out of order before {current.SpanId}.");
        }
    }

    private static void AssertOldestFirst(IReadOnlyList<SpanRecord> spans)
    {
        for (var i = 1; i < spans.Count; i++)
        {
            var previous = spans[i - 1];
            var current = spans[i];
            var ordered = previous.StartTime < current.StartTime
                || (previous.StartTime == current.StartTime && string.CompareOrdinal(previous.SpanId, current.SpanId) < 0);
            Assert.True(ordered, $"Span {previous.SpanId} is out of order before {current.SpanId}.");
        }
    }

    private static void AssertLogsNewestFirst(IReadOnlyList<LogRecord> records)
    {
        for (var i = 1; i < records.Count; i++)
        {
            Assert.True(records[i - 1].Timestamp >= records[i].Timestamp, $"Log {records[i - 1].Body} is out of order before {records[i].Body}.");
        }
    }

    private static (int Writer, int Seq) ParseId(string id)
    {
        var parts = id.Split('-');
        return (int.Parse(parts[0].AsSpan(1)), int.Parse(parts[1]));
    }

    private static InMemoryTelemetryStore CreateStore()
    {
        return new InMemoryTelemetryStore(new OtelDashboardOptions
        {
            // Retention is far longer than the fixed-clock span of the data, so eviction only comes from the size limits.
            Retention = TimeSpan.FromDays(1),
            MaxSpans = MaxSpans,
            MaxLogRecords = MaxLogRecords,
        }, new FakeTimeProvider(Start));
    }

    private static string IdFor(int writer, int seq) => $"w{writer:D2}-{seq:D6}";

    private static string TraceIdFor(int writer) => $"trace-{writer}";

    private static string ServiceFor(int writer) => $"svc-{writer % 2}";

    private static SpanRecord SpanFor(int writer, int seq, DateTimeOffset start)
    {
        return new SpanRecord(
            TraceIdFor(writer),
            IdFor(writer, seq),
            null,
            ServiceFor(writer),
            "GET /",
            SpanKind.Server,
            start,
            TimeSpan.FromMilliseconds(1),
            SpanStatusCode.Unset,
            NoAttributes);
    }

    private static LogRecord LogFor(int writer, int seq, DateTimeOffset timestamp)
    {
        return new LogRecord(
            ServiceFor(writer),
            timestamp,
            9,
            "Information",
            IdFor(writer, seq),
            null,
            null,
            NoAttributes);
    }
}
