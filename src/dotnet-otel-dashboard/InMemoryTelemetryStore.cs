namespace DotnetOtelDashboard;

/// <summary>
/// Default <see cref="ITelemetryStore"/>: bounded in-memory ring buffers per signal, evicting by count and by
/// <see cref="OtelDashboardOptions.Retention"/>.
/// </summary>
public sealed class InMemoryTelemetryStore : ITelemetryStore
{
    private readonly OtelDashboardOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly RingBuffer<SpanRecord> _spans;
    private readonly RingBuffer<MetricPoint> _metrics;
    private readonly RingBuffer<LogRecord> _logs;

    /// <summary>
    /// Creates a store bounded by <paramref name="options"/>.
    /// </summary>
    /// <param name="options">Limits and retention.</param>
    /// <param name="timeProvider">Clock used for retention eviction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="OtelDashboardOptions.Retention"/> or a size limit is not greater than zero.</exception>
    /// <exception cref="ArgumentException"><see cref="OtelDashboardOptions.ReceiverBasePath"/> or <see cref="OtelDashboardOptions.AuthorizationPolicy"/> is invalid.</exception>
    public InMemoryTelemetryStore(OtelDashboardOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _spans = new RingBuffer<SpanRecord>(_options.MaxSpans);
        _metrics = new RingBuffer<MetricPoint>(_options.MaxMetricPoints);
        _logs = new RingBuffer<LogRecord>(_options.MaxLogRecords);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="spans"/> is <see langword="null"/>.</exception>
    public ValueTask WriteSpansAsync(IReadOnlyList<SpanRecord> spans, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spans);
        EvictExpired(RetentionCutoff());
        _spans.AddRange(spans);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="points"/> is <see langword="null"/>.</exception>
    public ValueTask WriteMetricsAsync(IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(points);
        EvictExpired(RetentionCutoff());
        _metrics.AddRange(points);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="records"/> is <see langword="null"/>.</exception>
    public ValueTask WriteLogsAsync(IReadOnlyList<LogRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        EvictExpired(RetentionCutoff());
        _logs.AddRange(records);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public ValueTask<IReadOnlyList<SpanRecord>> QuerySpansAsync(SpanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var cutoff = RetentionCutoff();
        EvictExpired(cutoff);

        IReadOnlyList<SpanRecord> matches = _spans.Snapshot()
            .Where(span => span.StartTime >= cutoff)
            .Where(span => query.ServiceName is null || string.Equals(span.ServiceName, query.ServiceName, StringComparison.Ordinal))
            .Where(span => query.SpanName is null || string.Equals(span.Name, query.SpanName, StringComparison.Ordinal))
            .Where(span => query.MinDuration is null || span.Duration >= query.MinDuration.Value)
            .Where(span => !query.ErrorsOnly || span.StatusCode == SpanStatusCode.Error)
            .Where(span => query.AttributeKey is null || MatchesAttribute(span, query.AttributeKey, query.AttributeValue))
            .Where(span => query.From is null || span.StartTime >= query.From.Value)
            .Where(span => query.To is null || span.StartTime < query.To.Value)
            .OrderByDescending(span => span.StartTime)
            .ThenBy(span => span.SpanId, StringComparer.Ordinal)
            .Take(query.Limit)
            .ToArray();

        return ValueTask.FromResult(matches);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="traceId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="traceId"/> is empty or whitespace.</exception>
    public ValueTask<IReadOnlyList<SpanRecord>> GetTraceAsync(string traceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(traceId);
        var cutoff = RetentionCutoff();
        EvictExpired(cutoff);
        IReadOnlyList<SpanRecord> trace = _spans.Snapshot()
            .Where(span => span.StartTime >= cutoff)
            .Where(span => string.Equals(span.TraceId, traceId, StringComparison.Ordinal))
            .OrderBy(span => span.StartTime)
            .ThenBy(span => span.SpanId, StringComparer.Ordinal)
            .ToArray();

        return ValueTask.FromResult(trace);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public ValueTask<IReadOnlyList<MetricPoint>> QueryMetricsAsync(MetricQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var cutoff = RetentionCutoff();
        EvictExpired(cutoff);

        IReadOnlyList<MetricPoint> matches = _metrics.Snapshot()
            .Where(point => point.Timestamp >= cutoff)
            .Where(point => string.Equals(point.MetricName, query.MetricName, StringComparison.Ordinal))
            .Where(point => query.ServiceName is null || string.Equals(point.ServiceName, query.ServiceName, StringComparison.Ordinal))
            .Where(point => point.Timestamp >= query.From && point.Timestamp < query.To)
            .OrderBy(point => point.Timestamp)
            .ToArray();

        return ValueTask.FromResult(matches);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is <see langword="null"/>.</exception>
    public ValueTask<IReadOnlyList<LogRecord>> QueryLogsAsync(LogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var cutoff = RetentionCutoff();
        EvictExpired(cutoff);

        IReadOnlyList<LogRecord> matches = _logs.Snapshot()
            .Where(record => record.Timestamp >= cutoff)
            .Where(record => query.ServiceName is null || string.Equals(record.ServiceName, query.ServiceName, StringComparison.Ordinal))
            .Where(record => query.MinSeverity is null || record.Severity >= query.MinSeverity.Value)
            .Where(record => query.TraceId is null || string.Equals(record.TraceId, query.TraceId, StringComparison.Ordinal))
            .Where(record => query.Search is null || record.Body.Contains(query.Search, StringComparison.OrdinalIgnoreCase))
            .Where(record => query.From is null || record.Timestamp >= query.From.Value)
            .Where(record => query.To is null || record.Timestamp < query.To.Value)
            .OrderByDescending(record => record.Timestamp)
            .Take(query.Limit)
            .ToArray();

        return ValueTask.FromResult(matches);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string>> GetServiceNamesAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = RetentionCutoff();
        EvictExpired(cutoff);

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var span in _spans.Snapshot())
        {
            if (span.StartTime >= cutoff)
            {
                names.Add(span.ServiceName);
            }
        }

        foreach (var point in _metrics.Snapshot())
        {
            if (point.Timestamp >= cutoff)
            {
                names.Add(point.ServiceName);
            }
        }

        foreach (var record in _logs.Snapshot())
        {
            if (record.Timestamp >= cutoff)
            {
                names.Add(record.ServiceName);
            }
        }

        IReadOnlyList<string> sorted = names.Order(StringComparer.Ordinal).ToArray();
        return ValueTask.FromResult(sorted);
    }

    /// <inheritdoc />
    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        _spans.Clear();
        _metrics.Clear();
        _logs.Clear();
        return ValueTask.CompletedTask;
    }

    // Key-only filters test presence; a value additionally requires an ordinal, case-sensitive match.
    private static bool MatchesAttribute(SpanRecord span, string key, string? value)
    {
        if (!span.Attributes.TryGetValue(key, out var actual))
        {
            return false;
        }

        return value is null || string.Equals(actual, value, StringComparison.Ordinal);
    }

    // Start of the retention window. Read once per call so eviction and the per-record filters agree on the same instant.
    private DateTimeOffset RetentionCutoff() => _timeProvider.GetUtcNow() - _options.Retention;

    // Cheap head-only pass that frees memory. It stops at the first fresh record, so it can leave stale records
    // behind a fresh head (exporter timestamps are not ordered). Reads therefore also filter by the cutoff.
    private void EvictExpired(DateTimeOffset cutoff)
    {
        _spans.RemoveWhile(span => span.StartTime < cutoff);
        _metrics.RemoveWhile(point => point.Timestamp < cutoff);
        _logs.RemoveWhile(record => record.Timestamp < cutoff);
    }
}
