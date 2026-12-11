using System.Buffers.Binary;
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

    [Theory]
    [InlineData(5, MetricType.Gauge)]
    [InlineData(7, MetricType.Sum)]
    public void Decode_NumberDataPointAsDouble_MapsValueAndType(int typeField, MetricType expectedType)
    {
        byte[] payload = ResourceMetricsRequest(Resource("checkout"), NumberMetric(typeField, DoubleDataPoint(42.5)));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(payload));

        Assert.Equal(expectedType, point.Type);
        Assert.Equal(42.5, point.Value);
        Assert.Equal("queue.depth", point.MetricName);
        Assert.Equal("checkout", point.ServiceName);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), point.Timestamp);
    }

    [Theory]
    [InlineData(5, MetricType.Gauge)]
    [InlineData(7, MetricType.Sum)]
    public void Decode_NumberDataPointAsNegativeSfixed64_MapsSignedValue(int typeField, MetricType expectedType)
    {
        var dataPoint = new ProtobufWriter();
        dataPoint.WriteFixed64(3, TimeUnixNanos);
        // sfixed64 carries -5 as its two's-complement bit pattern; the decoder must sign-extend it.
        dataPoint.WriteFixed64(6, unchecked((ulong)-5L));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(ResourceMetricsRequest(Resource("checkout"), NumberMetric(typeField, dataPoint))));

        Assert.Equal(expectedType, point.Type);
        Assert.Equal(-5.0, point.Value);
    }

    [Fact]
    public void Decode_ResourceAfterScopeMetrics_StillUsesResourceServiceName()
    {
        byte[] payload = ResourceMetricsRequest(Resource("payments"), NumberMetric(5, DoubleDataPoint(1)), resourceFirst: false);

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(payload));

        Assert.Equal("payments", point.ServiceName);
    }

    [Fact]
    public void Decode_MissingServiceName_UsesUnknownService()
    {
        // An empty resource carries no attributes, so service.name is absent.
        byte[] payload = ResourceMetricsRequest(new ProtobufWriter(), NumberMetric(5, DoubleDataPoint(1)));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(payload));

        Assert.Equal("unknown_service", point.ServiceName);
    }

    [Theory]
    [InlineData(10)] // exponential_histogram
    [InlineData(11)] // summary
    public void Decode_UnsupportedTypeAfterGauge_ClearsSelectionAndEmitsNothing(int unsupportedField)
    {
        ProtobufWriter metric = NumberMetric(5, DoubleDataPoint(1));
        metric.WriteMessage(unsupportedField, new ProtobufWriter());

        byte[] payload = ResourceMetricsRequest(Resource("checkout"), metric);

        Assert.Empty(OtlpMetricsDecoder.Decode(payload));
    }

    [Fact]
    public void Decode_PackedBucketsWithBoundsFirst_MapsEachBucket()
    {
        var dataPoint = new ProtobufWriter();
        dataPoint.WriteFixed64(3, TimeUnixNanos);
        dataPoint.WriteBytes(7, PackedDoubles(1, 2, 5));
        dataPoint.WriteBytes(6, PackedFixed64(1, 2, 3, 4));

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(HistogramRequest(dataPoint)));

        AssertBuckets(point, (1, 1), (2, 2), (5, 3), (double.PositiveInfinity, 4));
    }

    [Fact]
    public void Decode_UnpackedBucketsWithBoundsFirst_MapsEachBucket()
    {
        var dataPoint = new ProtobufWriter();
        dataPoint.WriteFixed64(3, TimeUnixNanos);
        foreach (double bound in new double[] { 1, 2, 5 })
        {
            dataPoint.WriteDouble(7, bound);
        }

        foreach (ulong count in new ulong[] { 1, 2, 3, 4 })
        {
            dataPoint.WriteFixed64(6, count);
        }

        MetricPoint point = Assert.Single(OtlpMetricsDecoder.Decode(HistogramRequest(dataPoint)));

        AssertBuckets(point, (1, 1), (2, 2), (5, 3), (double.PositiveInfinity, 4));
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

    // Metric { name(1), unit(3), gauge(5) or sum(7) { data_points(1) } }
    private static ProtobufWriter NumberMetric(int typeField, ProtobufWriter dataPoint)
    {
        var numbers = new ProtobufWriter();
        numbers.WriteMessage(1, dataPoint);

        var metric = new ProtobufWriter();
        metric.WriteString(1, "queue.depth");
        metric.WriteString(3, "1");
        metric.WriteMessage(typeField, numbers);
        return metric;
    }

    // NumberDataPoint { time_unix_nano(3), as_double(4) }
    private static ProtobufWriter DoubleDataPoint(double value)
    {
        var dataPoint = new ProtobufWriter();
        dataPoint.WriteFixed64(3, TimeUnixNanos);
        dataPoint.WriteDouble(4, value);
        return dataPoint;
    }

    // ExportMetricsServiceRequest { resource_metrics(1) { resource(1), scope_metrics(2) { metrics(2) } } }
    // Protobuf fields may appear in any order, so the resource can follow scope_metrics when resourceFirst is false.
    private static byte[] ResourceMetricsRequest(ProtobufWriter resource, ProtobufWriter metric, bool resourceFirst = true)
    {
        var scopeMetrics = new ProtobufWriter();
        scopeMetrics.WriteMessage(2, metric);

        var resourceMetrics = new ProtobufWriter();
        if (resourceFirst)
        {
            resourceMetrics.WriteMessage(1, resource);
            resourceMetrics.WriteMessage(2, scopeMetrics);
        }
        else
        {
            resourceMetrics.WriteMessage(2, scopeMetrics);
            resourceMetrics.WriteMessage(1, resource);
        }

        var request = new ProtobufWriter();
        request.WriteMessage(1, resourceMetrics);
        return request.ToArray();
    }

    // Packed repeated fixed64 payload: values concatenated as little-endian 8-byte words.
    private static byte[] PackedFixed64(params ulong[] values)
    {
        var bytes = new byte[values.Length * sizeof(ulong)];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)), values[i]);
        }

        return bytes;
    }

    // Packed repeated double payload: values concatenated as little-endian 8-byte IEEE 754 words.
    private static byte[] PackedDoubles(params double[] values)
    {
        var bytes = new byte[values.Length * sizeof(double)];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(i * sizeof(double)), values[i]);
        }

        return bytes;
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
