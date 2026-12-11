using Microsoft.Extensions.Time.Testing;

namespace DotnetOtelDashboard.Tests;

public class InMemoryTelemetryStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetTraceAsync_ReturnsSpansOfTraceOrderedByStartTime()
    {
        var store = CreateStore(new FakeTimeProvider(Start));
        await store.WriteSpansAsync(
        [
            Span("trace-a", "span-3", "span-1", "api", "GET /", Start.AddSeconds(2), TimeSpan.FromMilliseconds(5)),
            Span("trace-a", "span-1", null, "api", "GET /", Start, TimeSpan.FromMilliseconds(50)),
            Span("trace-b", "span-9", null, "api", "GET /", Start.AddSeconds(1), TimeSpan.FromMilliseconds(1)),
            Span("trace-a", "span-2", "span-1", "db", "SELECT", Start.AddSeconds(1), TimeSpan.FromMilliseconds(10)),
        ]);

        var trace = await store.GetTraceAsync("trace-a");

        Assert.Equal(["span-1", "span-2", "span-3"], trace.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task GetTraceAsync_UnknownTrace_ReturnsEmptyList()
    {
        var store = CreateStore(new FakeTimeProvider(Start));
        await store.WriteSpansAsync([Span("trace-a", "span-1", null, "api", "GET /", Start, TimeSpan.FromMilliseconds(5))]);

        var trace = await store.GetTraceAsync("trace-missing");

        Assert.Empty(trace);
    }

    [Fact]
    public async Task QuerySpansAsync_FiltersByServiceName()
    {
        var store = await SeedDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery(ServiceName: "checkout"));

        Assert.Equal(["b1", "a1"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_FiltersBySpanName()
    {
        var store = await SeedDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery(SpanName: "charge card"));

        Assert.Equal(["b2", "a2"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_MinDuration_IsInclusive()
    {
        var store = await SeedDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery(MinDuration: TimeSpan.FromMilliseconds(40)));

        Assert.Equal(["b2", "a2", "a1"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_ErrorsOnly_ReturnsOnlyErrorSpans()
    {
        var store = await SeedDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery(ErrorsOnly: true));

        Assert.Equal(["b2", "a2"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_From_IsInclusiveAndTo_IsExclusive()
    {
        var store = await SeedDatasetAsync();

        // From = Start+1s includes the span starting exactly at 1s; To = Start+3s excludes the span starting at 3s.
        var result = await store.QuerySpansAsync(new SpanQuery(From: Start.AddSeconds(1), To: Start.AddSeconds(3)));

        Assert.Equal(["b1", "a2"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_ReturnsNewestFirst()
    {
        var store = await SeedDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery());

        Assert.Equal(["c1", "b2", "b1", "a2", "a1"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_RespectsLimit()
    {
        var store = await SeedDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery(Limit: 2));

        Assert.Equal(["c1", "b2"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_AttributeKeyOnly_ReturnsSpansCarryingKeyWithAnyValue()
    {
        var store = await SeedAttributeDatasetAsync();

        var result = await store.QuerySpansAsync(new SpanQuery(AttributeKey: "tenant"));

        Assert.Equal(["a2", "a1"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_AttributeKeyAndValue_MatchesExactly()
    {
        var store = await SeedAttributeDatasetAsync();

        // "Acme" differs in case from "acme", so only a1 matches.
        var result = await store.QuerySpansAsync(new SpanQuery(AttributeKey: "tenant", AttributeValue: "acme"));

        Assert.Equal(["a1"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_AttributeValueMismatch_ReturnsNoSpans()
    {
        var store = await SeedAttributeDatasetAsync();

        var wrongValue = await store.QuerySpansAsync(new SpanQuery(AttributeKey: "tenant", AttributeValue: "globex"));
        var missingKey = await store.QuerySpansAsync(new SpanQuery(AttributeKey: "http.method", AttributeValue: "GET"));

        Assert.Empty(wrongValue);
        Assert.Empty(missingKey);
    }

    [Fact]
    public async Task QuerySpansAsync_AttributeFilter_CombinesWithServiceName()
    {
        var store = await SeedAttributeDatasetAsync();

        var checkoutRoutes = await store.QuerySpansAsync(new SpanQuery(ServiceName: "checkout", AttributeKey: "http.route"));
        var checkoutTenant = await store.QuerySpansAsync(new SpanQuery(ServiceName: "checkout", AttributeKey: "tenant", AttributeValue: "acme"));
        var paymentsRoutes = await store.QuerySpansAsync(new SpanQuery(ServiceName: "payments", AttributeKey: "http.route"));

        Assert.Equal(["b1", "a1"], checkoutRoutes.Select(span => span.SpanId).ToArray());
        Assert.Equal(["a1"], checkoutTenant.Select(span => span.SpanId).ToArray());
        Assert.Empty(paymentsRoutes);
    }

    [Fact]
    public async Task WriteSpansAsync_AboveMaxSpans_KeepsThreeNewest()
    {
        var store = CreateStore(new FakeTimeProvider(Start), new OtelDashboardOptions { MaxSpans = 3 });

        for (var i = 1; i <= 5; i++)
        {
            await store.WriteSpansAsync([Span("trace-a", $"span-{i}", null, "api", "GET /", Start.AddSeconds(i), TimeSpan.FromMilliseconds(1))]);
        }

        var result = await store.QuerySpansAsync(new SpanQuery());

        Assert.Equal(["span-5", "span-4", "span-3"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QuerySpansAsync_SpansOlderThanRetention_AreEvicted()
    {
        var time = new FakeTimeProvider(Start);
        var store = CreateStore(time, new OtelDashboardOptions { Retention = TimeSpan.FromMinutes(10) });
        await store.WriteSpansAsync([Span("trace-a", "span-1", null, "api", "GET /", Start, TimeSpan.FromMilliseconds(1))]);

        time.Advance(TimeSpan.FromMinutes(11));
        var result = await store.QuerySpansAsync(new SpanQuery());

        Assert.Empty(result);
    }

    [Fact]
    public async Task QuerySpansAsync_StaleSpanBehindFreshHead_IsNotReturned()
    {
        var time = new FakeTimeProvider(Start);
        var store = CreateStore(time, new OtelDashboardOptions { Retention = TimeSpan.FromMinutes(10) });
        // The fresh span arrives first and sits at the head; the older span arrives behind it.
        await store.WriteSpansAsync([Span("trace-a", "fresh", null, "api", "GET /", Start.AddMinutes(5), TimeSpan.FromMilliseconds(1))]);
        await store.WriteSpansAsync([Span("trace-a", "stale", null, "api", "GET /", Start, TimeSpan.FromMilliseconds(1))]);

        time.Advance(TimeSpan.FromMinutes(11));
        var result = await store.QuerySpansAsync(new SpanQuery());

        Assert.Equal(["fresh"], result.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task GetTraceAsync_StaleSpanBehindFreshHead_IsNotReturned()
    {
        var time = new FakeTimeProvider(Start);
        var store = CreateStore(time, new OtelDashboardOptions { Retention = TimeSpan.FromMinutes(10) });
        await store.WriteSpansAsync([Span("trace-a", "fresh", null, "api", "GET /", Start.AddMinutes(5), TimeSpan.FromMilliseconds(1))]);
        await store.WriteSpansAsync([Span("trace-a", "stale", null, "api", "GET /", Start, TimeSpan.FromMilliseconds(1))]);

        time.Advance(TimeSpan.FromMinutes(11));
        var trace = await store.GetTraceAsync("trace-a");

        Assert.Equal(["fresh"], trace.Select(span => span.SpanId).ToArray());
    }

    [Fact]
    public async Task QueryMetricsAsync_StalePointBehindFreshHead_IsNotReturned()
    {
        var time = new FakeTimeProvider(Start);
        var store = CreateStore(time, new OtelDashboardOptions { Retention = TimeSpan.FromMinutes(10) });
        await store.WriteMetricsAsync([Metric("api", "queue.depth", Start.AddMinutes(5), 2)]);
        await store.WriteMetricsAsync([Metric("api", "queue.depth", Start, 1)]);

        time.Advance(TimeSpan.FromMinutes(11));
        var result = await store.QueryMetricsAsync(new MetricQuery("queue.depth", null, Start, Start.AddHours(1)));

        Assert.Equal([2d], result.Select(point => point.Value).ToArray());
    }

    [Fact]
    public async Task QueryLogsAsync_StaleRecordBehindFreshHead_IsNotReturned()
    {
        var time = new FakeTimeProvider(Start);
        var store = CreateStore(time, new OtelDashboardOptions { Retention = TimeSpan.FromMinutes(10) });
        await store.WriteLogsAsync([Log("api", Start.AddMinutes(5), 9, "fresh")]);
        await store.WriteLogsAsync([Log("api", Start, 9, "stale")]);

        time.Advance(TimeSpan.FromMinutes(11));
        var result = await store.QueryLogsAsync(new LogQuery());

        Assert.Equal(["fresh"], result.Select(record => record.Body).ToArray());
    }

    [Fact]
    public async Task GetServiceNamesAsync_ServiceOnlyInStaleRecord_IsNotReturned()
    {
        var time = new FakeTimeProvider(Start);
        var store = CreateStore(time, new OtelDashboardOptions { Retention = TimeSpan.FromMinutes(10) });
        await store.WriteLogsAsync([Log("api", Start.AddMinutes(5), 9, "fresh")]);
        await store.WriteLogsAsync([Log("legacy", Start, 9, "old")]);

        time.Advance(TimeSpan.FromMinutes(11));
        var names = await store.GetServiceNamesAsync();

        Assert.Equal(["api"], names.ToArray());
    }

    // Seeds five spans across three traces, starting one second apart:
    //   a1 checkout  POST /pay      0s  120ms Ok
    //   a2 payments  charge card    1s  900ms Error (child of a1)
    //   b1 checkout  GET /cart      2s   15ms Unset
    //   b2 catalog   charge card    3s   40ms Error (child of b1)
    //   c1 catalog   GET /items     4s    5ms Ok
    private static async Task<InMemoryTelemetryStore> SeedDatasetAsync()
    {
        var store = CreateStore(new FakeTimeProvider(Start));
        await store.WriteSpansAsync(
        [
            Span("trace-1", "a1", null, "checkout", "POST /pay", Start, TimeSpan.FromMilliseconds(120), SpanStatusCode.Ok),
            Span("trace-1", "a2", "a1", "payments", "charge card", Start.AddSeconds(1), TimeSpan.FromMilliseconds(900), SpanStatusCode.Error),
            Span("trace-2", "b1", null, "checkout", "GET /cart", Start.AddSeconds(2), TimeSpan.FromMilliseconds(15)),
            Span("trace-2", "b2", "b1", "catalog", "charge card", Start.AddSeconds(3), TimeSpan.FromMilliseconds(40), SpanStatusCode.Error),
            Span("trace-3", "c1", null, "catalog", "GET /items", Start.AddSeconds(4), TimeSpan.FromMilliseconds(5), SpanStatusCode.Ok),
        ]);

        return store;
    }

    private static async Task<InMemoryTelemetryStore> SeedAttributeDatasetAsync()
    {
        var store = CreateStore(new FakeTimeProvider(Start));
        await store.WriteSpansAsync(
        [
            Span("trace-1", "a1", null, "checkout", "POST /pay", Start, TimeSpan.FromMilliseconds(120), attributes: new() { ["http.route"] = "/pay", ["tenant"] = "acme" }),
            Span("trace-1", "a2", "a1", "payments", "charge card", Start.AddSeconds(1), TimeSpan.FromMilliseconds(900), attributes: new() { ["tenant"] = "Acme" }),
            Span("trace-2", "b1", null, "checkout", "GET /cart", Start.AddSeconds(2), TimeSpan.FromMilliseconds(15), attributes: new() { ["http.route"] = "/cart" }),
            Span("trace-2", "b2", "b1", "catalog", "GET /items", Start.AddSeconds(3), TimeSpan.FromMilliseconds(5)),
        ]);

        return store;
    }

    private static InMemoryTelemetryStore CreateStore(TimeProvider timeProvider, OtelDashboardOptions? options = null)
    {
        return new InMemoryTelemetryStore(options ?? new OtelDashboardOptions(), timeProvider);
    }

    private static SpanRecord Span(
        string traceId,
        string spanId,
        string? parent,
        string service,
        string name,
        DateTimeOffset start,
        TimeSpan duration,
        SpanStatusCode status = SpanStatusCode.Unset,
        Dictionary<string, string>? attributes = null)
    {
        return new SpanRecord(
            traceId,
            spanId,
            parent,
            service,
            name,
            SpanKind.Internal,
            start,
            duration,
            status,
            attributes ?? new Dictionary<string, string>());
    }

    private static MetricPoint Metric(string service, string name, DateTimeOffset timestamp, double value)
    {
        return new MetricPoint(
            service,
            name,
            "1",
            MetricType.Gauge,
            timestamp,
            value,
            new Dictionary<string, string>(),
            null);
    }

    private static LogRecord Log(string service, DateTimeOffset timestamp, int severity, string body)
    {
        return new LogRecord(
            service,
            timestamp,
            severity,
            severity.ToString(),
            body,
            null,
            null,
            new Dictionary<string, string>());
    }
}
