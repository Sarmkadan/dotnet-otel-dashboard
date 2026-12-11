namespace DotnetOtelDashboard;

/// <summary>
/// One time bucket of an aggregated metric series.
/// </summary>
/// <param name="Start">Inclusive start of the bucket in UTC. The bucket covers <c>[Start, Start + step)</c>.</param>
/// <param name="Value">
/// Aggregated value, or <see langword="null"/> when the bucket holds no points. Gauges report the last point by
/// timestamp, sums report the maximum point value (cumulative sums), histograms report the sum of point values.
/// </param>
/// <param name="HistogramBuckets">
/// Histogram bucket counts keyed by upper bound, summed across the points of the bucket. <see langword="null"/>
/// for non-histogram series and for buckets where no point carried bucket counts.
/// </param>
public sealed record MetricBucket(DateTimeOffset Start, double? Value, IReadOnlyDictionary<double, long>? HistogramBuckets);

/// <summary>
/// Aggregates metric points of one series into fixed-width time buckets for charting.
/// </summary>
public static class MetricAggregator
{
    /// <summary>Largest number of buckets one call may produce.</summary>
    private const int MaxBucketCount = 10_000;

    /// <summary>
    /// Buckets metric points of one series over a time range.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The range is split into consecutive buckets of <paramref name="step"/> starting at <paramref name="from"/>.
    /// The number of buckets is <c>ceil((to - from) / step)</c>; the last bucket may extend past <paramref name="to"/>.
    /// Bucket boundaries are start-inclusive: a point exactly at <c>from + n * step</c> belongs to bucket <c>n</c>.
    /// Points before <paramref name="from"/> or at or after <paramref name="to"/> are ignored, matching the
    /// <see cref="MetricQuery"/> bounds.
    /// </para>
    /// <para>
    /// All points must belong to one series: the same <see cref="MetricPoint.ServiceName"/>,
    /// <see cref="MetricPoint.MetricName"/>, <see cref="MetricPoint.Unit"/>, <see cref="MetricPoint.Type"/> and
    /// attribute set. Filter the input (for example with <see cref="MetricQuery.ServiceName"/> and attribute
    /// checks) before calling; mixed series are rejected rather than merged.
    /// </para>
    /// <para>
    /// Sums are assumed to be cumulative, because <see cref="MetricPoint"/> carries no temporality. The bucket
    /// value is the maximum point value, which is the latest cumulative total. Delta-temporality sums would be
    /// under-reported by this rule.
    /// </para>
    /// <para>
    /// Empty buckets have a <see langword="null"/> <see cref="MetricBucket.Value"/> and
    /// <see cref="MetricBucket.HistogramBuckets"/>, so charts can show gaps.
    /// </para>
    /// </remarks>
    /// <param name="points">Points of a single series, in any order.</param>
    /// <param name="from">Inclusive start of the range.</param>
    /// <param name="to">Exclusive end of the range. Must be later than <paramref name="from"/>.</param>
    /// <param name="step">Width of each bucket. Must be greater than zero.</param>
    /// <returns>Buckets in chronological order, one for every <c>step</c> in the range, including empty ones.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="points"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="step"/> is zero or negative.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="to"/> is not later than <paramref name="from"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The range and step would produce more than 10,000 buckets.</exception>
    /// <exception cref="ArgumentException"><paramref name="points"/> contains points from more than one series.</exception>
    public static IReadOnlyList<MetricBucket> Aggregate(
        IReadOnlyList<MetricPoint> points,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan step)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (step <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(step), step, "Step must be greater than zero.");
        }

        if (to <= from)
        {
            throw new ArgumentOutOfRangeException(nameof(to), to, "To must be later than From.");
        }

        var span = to - from;
        var count = span.Ticks / step.Ticks;
        if (span.Ticks % step.Ticks != 0)
        {
            count++;
        }

        if (count > MaxBucketCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(step),
                step,
                $"The range and step produce {count} buckets; the maximum is {MaxBucketCount}.");
        }

        var bucketCount = (int)count;
        if (points.Count > 0)
        {
            var reference = points[0];
            foreach (var point in points)
            {
                if (!IsSameSeries(reference, point))
                {
                    throw new ArgumentException(
                        "All points must belong to one series (service, metric, unit, type and attributes).",
                        nameof(points));
                }
            }
        }

        var values = new double?[bucketCount];
        var histograms = new Dictionary<double, long>?[bucketCount];

        // Stable sort by timestamp, so the gauge's last point is the latest one, and ties keep input order.
        foreach (var point in points.OrderBy(p => p.Timestamp))
        {
            if (point.Timestamp < from || point.Timestamp >= to)
            {
                continue;
            }

            var index = (int)((point.Timestamp - from).Ticks / step.Ticks);
            switch (point.Type)
            {
                case MetricType.Gauge:
                    values[index] = point.Value;
                    break;
                case MetricType.Sum:
                    values[index] = values[index] is { } max ? Math.Max(max, point.Value) : point.Value;
                    break;
                case MetricType.Histogram:
                    values[index] = (values[index] ?? 0d) + point.Value;
                    if (point.HistogramBuckets is { } counts)
                    {
                        var merged = histograms[index] ??= new Dictionary<double, long>();
                        foreach (var (bound, bucketCountValue) in counts)
                        {
                            merged[bound] = (merged.TryGetValue(bound, out var existing) ? existing : 0L) + bucketCountValue;
                        }
                    }

                    break;
            }
        }

        var result = new MetricBucket[bucketCount];
        for (var i = 0; i < bucketCount; i++)
        {
            result[i] = new MetricBucket(from + TimeSpan.FromTicks(step.Ticks * i), values[i], histograms[i]);
        }

        return result;
    }

    /// <summary>Returns whether two points belong to the same series.</summary>
    /// <param name="a">First point.</param>
    /// <param name="b">Second point.</param>
    private static bool IsSameSeries(MetricPoint a, MetricPoint b)
    {
        if (a.Type != b.Type
            || !string.Equals(a.ServiceName, b.ServiceName, StringComparison.Ordinal)
            || !string.Equals(a.MetricName, b.MetricName, StringComparison.Ordinal)
            || !string.Equals(a.Unit, b.Unit, StringComparison.Ordinal)
            || a.Attributes.Count != b.Attributes.Count)
        {
            return false;
        }

        foreach (var (key, value) in a.Attributes)
        {
            if (!b.Attributes.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
