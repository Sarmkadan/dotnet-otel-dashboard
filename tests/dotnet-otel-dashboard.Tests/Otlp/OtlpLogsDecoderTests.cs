using DotnetOtelDashboard.Otlp;

namespace DotnetOtelDashboard.Tests.Otlp;

public class OtlpLogsDecoderTests
{
    private static readonly byte[] TraceIdBytes = [0xAB, 0xCD, 0xEF, 0x01, 0x23, 0x45, 0x67, 0x89, 0xFA, 0xBC, 0xDE, 0xF0, 0x12, 0x34, 0x56, 0xFF];
    private static readonly byte[] SpanIdBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01, 0x0A, 0xFF];

    private const ulong StartUnixNanos = 1_700_000_000_000_000_000UL;
    private const ulong ObservedUnixNanos = 1_700_000_005_000_000_000UL;

    [Fact]
    public void Decode_ZeroTimeUnixNano_FallsBackToObservedTime()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, 0);
        record.WriteFixed64(11, ObservedUnixNanos);
        record.WriteString(3, "Information");
        record.WriteMessage(5, StringValue("hello"));
        byte[] payload = Payload("checkout", record);

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks((long)(ObservedUnixNanos / 100)), decoded.Timestamp);
    }

    [Fact]
    public void Decode_BothTimestampsZero_UsesUnixEpoch()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, 0);
        record.WriteFixed64(11, 0);
        record.WriteMessage(5, StringValue("hello"));
        byte[] payload = Payload("checkout", record);

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Equal(DateTimeOffset.UnixEpoch, decoded.Timestamp);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(1000)]
    public void Decode_SeverityAboveSpecRange_ClampsToTwentyFour(int severityNumber)
    {
        // ToSeverityNumber clamps values above the SeverityNumber maximum (24) to 24 instead of rejecting the record.
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteVarint(2, (ulong)severityNumber);
        record.WriteMessage(5, StringValue("hello"));
        byte[] payload = Payload("checkout", record);

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Equal(24, decoded.Severity);
    }

    [Fact]
    public void Decode_KvlistBody_FlattensToBraceForm()
    {
        var keyValueList = new ProtobufWriter();
        keyValueList.WriteMessage(1, KeyValue("user", StringValue("alice")));
        keyValueList.WriteMessage(1, KeyValue("retries", IntValue(3)));

        var body = new ProtobufWriter();
        body.WriteMessage(6, keyValueList);

        byte[] payload = Payload("checkout", BodyRecord(body));

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Equal("{user=alice, retries=3}", decoded.Body);
    }

    [Fact]
    public void Decode_ArrayBody_FlattensToBracketForm()
    {
        var array = new ProtobufWriter();
        array.WriteMessage(1, StringValue("a"));
        array.WriteMessage(1, IntValue(2));

        var body = new ProtobufWriter();
        body.WriteMessage(5, array);

        byte[] payload = Payload("checkout", BodyRecord(body));

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Equal("[a, 2]", decoded.Body);
    }

    [Fact]
    public void Decode_EmptyTraceAndSpanId_AreNull()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteBytes(9, []);
        record.WriteBytes(10, []);
        record.WriteMessage(5, StringValue("hello"));
        byte[] payload = Payload("checkout", record);

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Null(decoded.TraceId);
        Assert.Null(decoded.SpanId);
    }

    [Fact]
    public void Decode_FifteenByteTraceId_Throws()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteBytes(9, new byte[15]);
        byte[] payload = Payload("checkout", record);

        var ex = Assert.Throws<InvalidDataException>(() => OtlpLogsDecoder.Decode(payload));

        Assert.Equal("trace_id must be 16 bytes but was 15.", ex.Message);
    }

    [Fact]
    public void Decode_SevenByteSpanId_Throws()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteBytes(10, new byte[7]);
        byte[] payload = Payload("checkout", record);

        var ex = Assert.Throws<InvalidDataException>(() => OtlpLogsDecoder.Decode(payload));

        Assert.Equal("span_id must be 8 bytes but was 7.", ex.Message);
    }

    [Fact]
    public void Decode_TraceAndSpanIds_AreLowercaseHex()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteBytes(9, TraceIdBytes);
        record.WriteBytes(10, SpanIdBytes);
        byte[] payload = Payload("checkout", record);

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(payload));

        Assert.Equal("abcdef0123456789fabcdef0123456ff", decoded.TraceId);
        Assert.Equal("deadbeef00010aff", decoded.SpanId);
    }

    [Fact]
    public void Decode_ResourceAfterScopeLogs_StillSetsServiceName()
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteMessage(5, StringValue("hello"));

        var scopeLogs = new ProtobufWriter();
        scopeLogs.WriteMessage(2, record);

        // resource(1) is written after scope_logs(2) on the wire.
        var resourceLogs = new ProtobufWriter();
        resourceLogs.WriteMessage(2, scopeLogs);
        resourceLogs.WriteMessage(1, Resource("payments"));

        var request = new ProtobufWriter();
        request.WriteMessage(1, resourceLogs);

        LogRecord decoded = Assert.Single(OtlpLogsDecoder.Decode(request.ToArray()));

        Assert.Equal("payments", decoded.ServiceName);
    }

    // ExportLogsServiceRequest { resource_logs(1) { resource(1), scope_logs(2) { log_records(2) } } }
    private static byte[] Payload(string serviceName, params ProtobufWriter[] records)
    {
        var scopeLogs = new ProtobufWriter();
        foreach (ProtobufWriter record in records)
        {
            scopeLogs.WriteMessage(2, record);
        }

        var resourceLogs = new ProtobufWriter();
        resourceLogs.WriteMessage(1, Resource(serviceName));
        resourceLogs.WriteMessage(2, scopeLogs);

        var request = new ProtobufWriter();
        request.WriteMessage(1, resourceLogs);
        return request.ToArray();
    }

    // LogRecord { time_unix_nano(1), body(5) } with a fixed timestamp; body is an AnyValue.
    private static ProtobufWriter BodyRecord(ProtobufWriter body)
    {
        var record = new ProtobufWriter();
        record.WriteFixed64(1, StartUnixNanos);
        record.WriteMessage(5, body);
        return record;
    }

    // Resource { attributes(1) { KeyValue { key(1), value(2) } } } with service.name set.
    private static ProtobufWriter Resource(string serviceName)
    {
        var resource = new ProtobufWriter();
        resource.WriteMessage(1, KeyValue("service.name", StringValue(serviceName)));
        return resource;
    }

    // AnyValue { string_value(1) }
    private static ProtobufWriter StringValue(string value)
    {
        var anyValue = new ProtobufWriter();
        anyValue.WriteString(1, value);
        return anyValue;
    }

    // AnyValue { int_value(3) }
    private static ProtobufWriter IntValue(ulong value)
    {
        var anyValue = new ProtobufWriter();
        anyValue.WriteVarint(3, value);
        return anyValue;
    }

    // KeyValue { key(1), value(2) }
    private static ProtobufWriter KeyValue(string key, ProtobufWriter value)
    {
        var keyValue = new ProtobufWriter();
        keyValue.WriteString(1, key);
        keyValue.WriteMessage(2, value);
        return keyValue;
    }
}
