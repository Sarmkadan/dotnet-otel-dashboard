using System.Globalization;
using DotnetOtelDashboard.Otlp;

namespace DotnetOtelDashboard.Tests.Otlp;

public class OtlpAttributeDecoderTests
{
    [Fact]
    public void DecodeAnyValue_StringValue_ReturnsString()
    {
        string decoded = OtlpAttributeDecoder.DecodeAnyValue(AnyString("hello"));

        Assert.Equal("hello", decoded);
    }

    [Fact]
    public void DecodeAnyValue_BoolTrue_ReturnsTrue()
    {
        string decoded = OtlpAttributeDecoder.DecodeAnyValue(AnyBool(true));

        Assert.Equal("true", decoded);
    }

    [Fact]
    public void DecodeAnyValue_BoolFalse_ReturnsFalse()
    {
        string decoded = OtlpAttributeDecoder.DecodeAnyValue(AnyBool(false));

        Assert.Equal("false", decoded);
    }

    [Fact]
    public void DecodeAnyValue_NegativeIntValue_ReturnsSignedDecimal()
    {
        byte[] anyValue = AnyInt(-5);

        // Field 3 tag (1 byte) followed by a 10-byte varint for a negative 64-bit value.
        Assert.Equal(11, anyValue.Length);
        Assert.Equal("-5", OtlpAttributeDecoder.DecodeAnyValue(anyValue));
    }

    [Fact]
    public void DecodeAnyValue_DoubleValue_IgnoresCurrentCulture()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            string decoded = OtlpAttributeDecoder.DecodeAnyValue(AnyDouble(1.5));

            Assert.Equal("1.5", decoded);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void DecodeAnyValue_BytesValue_ReturnsLowercaseHex()
    {
        var anyValue = new ProtobufWriter();
        anyValue.WriteBytes(7, [0xDE, 0xAD, 0x0F]);

        string decoded = OtlpAttributeDecoder.DecodeAnyValue(anyValue.ToArray());

        Assert.Equal("dead0f", decoded);
    }

    [Fact]
    public void DecodeAnyValue_ArrayValue_FormatsAsBracketList()
    {
        byte[] anyValue = AnyArray(AnyString("a"), AnyInt(1));

        string decoded = OtlpAttributeDecoder.DecodeAnyValue(anyValue);

        Assert.Equal("[a, 1]", decoded);
    }

    [Fact]
    public void DecodeAnyValue_KeyValueListValue_FormatsAsBraceMap()
    {
        byte[] anyValue = AnyKeyValueList(KeyValue("k", AnyString("v")));

        string decoded = OtlpAttributeDecoder.DecodeAnyValue(anyValue);

        Assert.Equal("{k=v}", decoded);
    }

    [Fact]
    public void DecodeAnyValue_NestingAtLimit_Decodes()
    {
        // Each array wrapper adds one level; 32 wrappers put the deepest AnyValue at depth 32, which is allowed.
        string decoded = OtlpAttributeDecoder.DecodeAnyValue(NestedArrays(32));

        string expected = new string('[', 32) + "leaf" + new string(']', 32);
        Assert.Equal(expected, decoded);
    }

    [Fact]
    public void DecodeAnyValue_NestingBeyondLimit_Throws()
    {
        // 33 wrappers put the deepest AnyValue at depth 33, which exceeds MaxNestingDepth (32).
        byte[] payload = NestedArrays(33);

        Assert.Throws<InvalidDataException>(() => OtlpAttributeDecoder.DecodeAnyValue(payload));
    }

    [Fact]
    public void ExtractServiceName_FirstServiceNameWins()
    {
        var resource = new ProtobufWriter();
        resource.WriteBytes(1, KeyValue("service.name", AnyString("orders")));
        resource.WriteBytes(1, KeyValue("service.name", AnyString("payments")));

        string serviceName = OtlpAttributeDecoder.ExtractServiceName(resource.ToArray());

        Assert.Equal("orders", serviceName);
    }

    [Fact]
    public void ExtractServiceName_EmptyResource_ReturnsUnknownService()
    {
        string serviceName = OtlpAttributeDecoder.ExtractServiceName([]);

        Assert.Equal("unknown_service", serviceName);
    }

    [Fact]
    public void ExtractServiceName_NonStringServiceName_ReturnsDecodedFormOfFirstMatch()
    {
        // The decoder does not check the AnyValue type: an int service.name is returned in its string form,
        // and the first match ends the search, so a later string service.name is not used.
        var resource = new ProtobufWriter();
        resource.WriteBytes(1, KeyValue("service.name", AnyInt(42)));
        resource.WriteBytes(1, KeyValue("service.name", AnyString("orders")));

        string serviceName = OtlpAttributeDecoder.ExtractServiceName(resource.ToArray());

        Assert.Equal("42", serviceName);
    }

    [Fact]
    public void AddKeyValue_DuplicateKey_KeepsLastValue()
    {
        var target = new Dictionary<string, string>(StringComparer.Ordinal);

        OtlpAttributeDecoder.AddKeyValue(target, KeyValue("env", AnyString("staging")));
        OtlpAttributeDecoder.AddKeyValue(target, KeyValue("env", AnyString("production")));

        Assert.Single(target);
        Assert.Equal("production", target["env"]);
    }

    private static byte[] AnyString(string value)
    {
        var writer = new ProtobufWriter();
        writer.WriteString(1, value);
        return writer.ToArray();
    }

    private static byte[] AnyBool(bool value)
    {
        var writer = new ProtobufWriter();
        writer.WriteVarint(2, value ? 1UL : 0UL);
        return writer.ToArray();
    }

    private static byte[] AnyInt(long value)
    {
        var writer = new ProtobufWriter();
        writer.WriteVarint(3, unchecked((ulong)value));
        return writer.ToArray();
    }

    private static byte[] AnyDouble(double value)
    {
        var writer = new ProtobufWriter();
        writer.WriteDouble(4, value);
        return writer.ToArray();
    }

    private static byte[] AnyArray(params byte[][] values)
    {
        var array = new ProtobufWriter();
        foreach (byte[] value in values)
        {
            array.WriteBytes(1, value);
        }

        var writer = new ProtobufWriter();
        writer.WriteBytes(5, array.ToArray());
        return writer.ToArray();
    }

    private static byte[] AnyKeyValueList(params byte[][] keyValues)
    {
        var list = new ProtobufWriter();
        foreach (byte[] keyValue in keyValues)
        {
            list.WriteBytes(1, keyValue);
        }

        var writer = new ProtobufWriter();
        writer.WriteBytes(6, list.ToArray());
        return writer.ToArray();
    }

    private static byte[] KeyValue(string key, byte[] value)
    {
        var writer = new ProtobufWriter();
        writer.WriteString(1, key);
        writer.WriteBytes(2, value);
        return writer.ToArray();
    }

    private static byte[] NestedArrays(int wrappers)
    {
        byte[] value = AnyString("leaf");
        for (int i = 0; i < wrappers; i++)
        {
            value = AnyArray(value);
        }

        return value;
    }
}
