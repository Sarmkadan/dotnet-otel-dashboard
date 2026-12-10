using DotnetOtelDashboard.Otlp;

namespace DotnetOtelDashboard.Tests.Otlp;

public class OtlpMetricsDecoderTests
{
    private const ulong TimeUnixNanos = 1_700_000_000_000_000_000UL;

    [Fact]
    public void Decode_NBoundsAndNPlusOneCounts_MapsOneCountPerBucket()
    {
        byte[] payload = HistogramRequest(HistogramDataPoint(
            bounds: [1, 2, 5],
            counts: [1, 2, 3, 4]));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(payload));

        AssertBuckets(point, (1, 1), (2, 2), (5, 3), (double.PositiveInfinity, 4));
    }

    [Fact]
    public void Decode_ExtraBucketsBeyondBounds_AreSummedIntoPositiveInfinity()
    {
        byte[] payload = HistogramRequest(HistogramDataPoint(
            bounds: [1, 2],
            counts: [1, 2, 3, 4, 5]));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(payload));

        AssertBuckets(point, (1, 1), (2, 2), (double.PositiveInfinity, 3 + 4 + 5));
    }

    [Fact]
    public void Decode_DuplicateBounds_AreSummedIntoOneBucket()
    {
        byte[] payload = HistogramRequest(HistogramDataPoint(
            bounds: [5, 5, 10],
            counts: [1, 2, 3, 4]));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(payload));

        AssertBuckets(point, (5, 1 + 2), (10, 3), (double.PositiveInfinity, 4));
    }

    [Fact]
    public void Decode_BucketCountAboveLongMaxValue_Throws()
    {
        byte[] payload = HistogramRequest(HistogramDataPoint(
            bounds: [1],
            counts: [1, ulong.MaxValue]));

        Assert.Throws<InvalidDataException>(() => OtlpMetricsDecoder.Decode(payload));
    }

    [Fact]
    public void Decode_BucketTotalOverflowingLong_Throws()
    {
        byte[] payload = HistogramRequest(HistogramDataPoint(
            bounds: [5, 5],
            counts: [(ulong)long.MaxValue, 1]));

        Assert.Throws<InvalidDataException>(() => OtlpMetricsDecoder.Decode(payload));
    }

    private static void AssertBuckets(MetricPoint point, params (double Bound, long Count)[] expected)
    {
        Assert.NotNull(point.HistogramBuckets);
        Assert.Equal(expected.Length, point.HistogramBuckets.Count);
        foreach ((double bound, long count) in expected)
        {
            Assert.Equal(count, point.HistogramBuckets[bound]);
        }
    }

    // ExportMetricsServiceRequest { resource_metrics(1) { resource(1), scope_metrics(2) { metrics(2) { name(1), unit(3), histogram(9) } } } }
    private static byte[] HistogramRequest(ProtobufWriter dataPoint)
    {
        var histogram = new ProtobufWriter();
        histogram.WriteMessage(1, dataPoint);

        var metric = new ProtobufWriter();
        metric.WriteString(1, "http.server.duration");
        metric.WriteString(3, "ms");
        metric.WriteMessage(9, histogram);

        var scopeMetrics = new ProtobufWriter();
        scopeMetrics.WriteMessage(2, metric);

        var resourceMetrics = new ProtobufWriter();
        resourceMetrics.WriteMessage(1, Resource("checkout"));
        resourceMetrics.WriteMessage(2, scopeMetrics);

        var request = new ProtobufWriter();
        request.WriteMessage(1, resourceMetrics);
        return request.ToArray();
    }

    // HistogramDataPoint { time_unix_nano(3), sum(5), bucket_counts(6), explicit_bounds(7) }
    private static ProtobufWriter HistogramDataPoint(double[] bounds, ulong[] counts)
    {
        var dataPoint = new ProtobufWriter();
        dataPoint.WriteFixed64(3, TimeUnixNanos);
        dataPoint.WriteDouble(5, 0);
        foreach (ulong count in counts)
        {
            dataPoint.WriteFixed64(6, count);
        }

        foreach (double bound in bounds)
        {
            dataPoint.WriteDouble(7, bound);
        }

        return dataPoint;
    }

    private static ProtobufWriter Resource(string serviceName)
    {
        var anyValue = new ProtobufWriter();
        anyValue.WriteString(1, serviceName);

        var keyValue = new ProtobufWriter();
        keyValue.WriteString(1, "service.name");
        keyValue.WriteMessage(2, anyValue);

        var resource = new ProtobufWriter();
        resource.WriteMessage(1, keyValue);
        return resource;
    }
}
