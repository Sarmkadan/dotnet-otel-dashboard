namespace DotnetOtelDashboard.Tests;

public class MetricAggregatorTests
{
    private static readonly DateTimeOffset From = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static MetricPoint Point(
        double value,
        MetricType type,
        TimeSpan offset,
        IReadOnlyDictionary<double, long>? buckets = null,
        IReadOnlyDictionary<string, string>? attributes = null) =>
        new("api", "http.server.duration", "ms", type, From + offset, value,
            attributes ?? new Dictionary<string, string>(), buckets);

    [Fact]
    public void Aggregate_NullPoints_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => MetricAggregator.Aggregate(null!, From, From.Add(Minute), Minute));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Aggregate_NonPositiveStep_Throws(long stepTicks)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MetricAggregator.Aggregate([], From, From.Add(Minute), TimeSpan.FromTicks(stepTicks)));
    }

    [Fact]
    public void Aggregate_ToNotLaterThanFrom_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MetricAggregator.Aggregate([], From, From, Minute));
        Assert.Throws<ArgumentOutOfRangeException>(() => MetricAggregator.Aggregate([], From, From.AddMinutes(-1), Minute));
    }

    [Fact]
    public void Aggregate_MoreThanMaxBuckets_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MetricAggregator.Aggregate([], From, From.AddMinutes(10_001), Minute));
    }

    [Fact]
    public void Aggregate_ExactlyMaxBuckets_Succeeds()
    {
        var buckets = MetricAggregator.Aggregate([], From, From.AddMinutes(10_000), Minute);

        Assert.Equal(10_000, buckets.Count);
    }

    [Fact]
    public void Aggregate_PartialLastStep_RoundsBucketCountUp()
    {
        var buckets = MetricAggregator.Aggregate([], From, From.Add(TimeSpan.FromSeconds(150)), Minute);

        Assert.Equal(3, buckets.Count);
        Assert.Equal([From, From.Add(Minute), From.AddMinutes(2)], buckets.Select(b => b.Start).ToArray());
    }

    [Fact]
    public void Aggregate_Gauge_TakesLastValueByTimestamp()
    {
        // Input is out of order: the point at 30s is the latest in the first bucket even though it is listed first.
        var points = new[]
        {
            Point(5, MetricType.Gauge, TimeSpan.FromSeconds(30)),
            Point(3, MetricType.Gauge, TimeSpan.FromSeconds(10)),
            Point(4, MetricType.Gauge, TimeSpan.FromSeconds(20)),
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute);

        Assert.Single(buckets);
        Assert.Equal(5d, buckets[0].Value);
        Assert.Null(buckets[0].HistogramBuckets);
    }

    [Fact]
    public void Aggregate_Sum_TakesMaxValueInBucket()
    {
        var points = new[]
        {
            Point(4, MetricType.Sum, TimeSpan.FromSeconds(5)),
            Point(9, MetricType.Sum, TimeSpan.FromSeconds(15)),
            Point(7, MetricType.Sum, TimeSpan.FromSeconds(25)),
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute);

        Assert.Equal(9d, buckets[0].Value);
        Assert.Null(buckets[0].HistogramBuckets);
    }

    [Fact]
    public void Aggregate_Histogram_MergesBucketsByBoundAndSumsValue()
    {
        var points = new[]
        {
            Point(3, MetricType.Histogram, TimeSpan.FromSeconds(1), new Dictionary<double, long> { [1] = 1, [5] = 2 }),
            Point(7, MetricType.Histogram, TimeSpan.FromSeconds(2), new Dictionary<double, long> { [1] = 4, [10] = 1 }),
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute);

        var bucket = buckets[0];
        Assert.Equal(10d, bucket.Value);
        Assert.NotNull(bucket.HistogramBuckets);
        Assert.Equal(3, bucket.HistogramBuckets.Count);
        Assert.Equal(5L, bucket.HistogramBuckets[1]);
        Assert.Equal(2L, bucket.HistogramBuckets[5]);
        Assert.Equal(1L, bucket.HistogramBuckets[10]);
    }

    [Fact]
    public void Aggregate_Histogram_WithoutBucketCounts_HasNullHistogramBuckets()
    {
        var points = new[] { Point(3, MetricType.Histogram, TimeSpan.FromSeconds(1)) };

        var buckets = MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute);

        Assert.Equal(3d, buckets[0].Value);
        Assert.Null(buckets[0].HistogramBuckets);
    }

    [Fact]
    public void Aggregate_EmptyBuckets_HaveNullValueAndHistogramBuckets()
    {
        var points = new[]
        {
            Point(2, MetricType.Histogram, TimeSpan.FromSeconds(70), new Dictionary<double, long> { [1] = 1 }),
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.AddMinutes(3), Minute);

        Assert.Equal(3, buckets.Count);
        Assert.Null(buckets[0].Value);
        Assert.Null(buckets[0].HistogramBuckets);
        Assert.Equal(2d, buckets[1].Value);
        Assert.Null(buckets[2].Value);
        Assert.Null(buckets[2].HistogramBuckets);
    }

    [Fact]
    public void Aggregate_NoPoints_ReturnsAllEmptyBuckets()
    {
        var buckets = MetricAggregator.Aggregate([], From, From.AddMinutes(2), Minute);

        Assert.Equal(2, buckets.Count);
        Assert.All(buckets, bucket => Assert.Null(bucket.Value));
    }

    [Fact]
    public void Aggregate_PointOnBoundary_BelongsToBucketStartingAtIt()
    {
        var points = new[]
        {
            Point(1, MetricType.Gauge, TimeSpan.Zero),                // exactly From: first bucket
            Point(2, MetricType.Gauge, Minute),                       // exactly From + step: second bucket
            Point(3, MetricType.Gauge, Minute.Subtract(TimeSpan.FromTicks(1))), // just before the boundary
            Point(4, MetricType.Gauge, Minute * 2),                   // exactly To: excluded
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.AddMinutes(2), Minute);

        Assert.Equal(2, buckets.Count);
        Assert.Equal(3d, buckets[0].Value);
        Assert.Equal(2d, buckets[1].Value);
        Assert.Equal(From.Add(Minute), buckets[1].Start);
    }

    [Fact]
    public void Aggregate_PointsOutsideRange_AreIgnored()
    {
        var points = new[]
        {
            Point(1, MetricType.Gauge, TimeSpan.FromSeconds(-1)),
            Point(2, MetricType.Gauge, TimeSpan.FromSeconds(30)),
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute);

        Assert.Equal(2d, buckets[0].Value);
    }

    [Fact]
    public void Aggregate_PointsFromDifferentAttributeSets_Throws()
    {
        var points = new[]
        {
            Point(1, MetricType.Gauge, TimeSpan.Zero, attributes: new Dictionary<string, string> { ["route"] = "/a" }),
            Point(2, MetricType.Gauge, TimeSpan.Zero, attributes: new Dictionary<string, string> { ["route"] = "/b" }),
        };

        Assert.Throws<ArgumentException>(() => MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute));
    }

    [Fact]
    public void Aggregate_PointsFromDifferentTypes_Throws()
    {
        var points = new[]
        {
            Point(1, MetricType.Gauge, TimeSpan.Zero),
            Point(2, MetricType.Sum, TimeSpan.Zero),
        };

        Assert.Throws<ArgumentException>(() => MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute));
    }

    [Fact]
    public void Aggregate_SameAttributesInDifferentOrder_IsOneSeries()
    {
        var first = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" };
        var second = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" };
        var points = new[]
        {
            Point(1, MetricType.Sum, TimeSpan.Zero, attributes: first),
            Point(5, MetricType.Sum, TimeSpan.FromSeconds(1), attributes: second),
        };

        var buckets = MetricAggregator.Aggregate(points, From, From.Add(Minute), Minute);

        Assert.Equal(5d, buckets[0].Value);
    }
}
