using System.Globalization;
using Org.Eclipse.Tahu.Protobuf;
using Metric = Org.Eclipse.Tahu.Protobuf.Payload.Types.Metric;

namespace Shared;

/// <summary>The few pieces of Sparkplug B that the bridge and the probe both need.</summary>
public static class Sparkplug
{
    public const string Namespace = "spBv1.0";
    public const string BdSeq = "bdSeq";
    public const string Rebirth = "Node Control/Rebirth";

    /// <summary>spBv1.0/group/TYPE/node, or spBv1.0/group/TYPE/node/device for device messages.</summary>
    public static string Topic(string group, string messageType, string node, string? device = null) =>
        device is null
            ? $"{Namespace}/{group}/{messageType}/{node}"
            : $"{Namespace}/{group}/{messageType}/{node}/{device}";

    /// <summary>Sparkplug timestamps are milliseconds since 1970-01-01 UTC.</summary>
    public static ulong Timestamp(DateTime utc) =>
        (ulong)new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public static ulong Now() => Timestamp(DateTime.UtcNow);

    /// <summary>A metric for a birth message: name, alias, data type, value and timestamp.</summary>
    public static Metric BirthMetric(TagValue value) =>
        WithValue(new Metric
        {
            Name = value.Tag.Metric,
            Alias = value.Tag.Alias,
            Datatype = (uint)value.Tag.Type,
            Timestamp = Timestamp(value.SourceTimestamp)
        }, value);

    /// <summary>A metric for a data message: the alias stands in for the name, and the data type is left out.</summary>
    public static Metric DataMetric(TagValue value) =>
        WithValue(new Metric { Alias = value.Tag.Alias, Timestamp = Timestamp(value.SourceTimestamp) }, value);

    private static Metric WithValue(Metric metric, TagValue value)
    {
        if (!value.Good || value.Value is null)
        {
            metric.IsNull = true;
            return metric;
        }

        switch (value.Tag.Type)
        {
            case DataType.Boolean: metric.BooleanValue = Convert.ToBoolean(value.Value, CultureInfo.InvariantCulture); break;
            case DataType.Float: metric.FloatValue = Convert.ToSingle(value.Value, CultureInfo.InvariantCulture); break;
            case DataType.Uint32: metric.IntValue = Convert.ToUInt32(value.Value, CultureInfo.InvariantCulture); break;
            case DataType.String: metric.StringValue = Convert.ToString(value.Value, CultureInfo.InvariantCulture) ?? ""; break;
            default: throw new NotSupportedException($"{value.Tag.Type} is not used in this sample.");
        }
        return metric;
    }

    /// <summary>The value of a metric as a .NET object, or null when it has none.</summary>
    public static object? ValueOf(Metric metric) => metric.ValueCase switch
    {
        Metric.ValueOneofCase.BooleanValue => metric.BooleanValue,
        Metric.ValueOneofCase.FloatValue => metric.FloatValue,
        Metric.ValueOneofCase.DoubleValue => metric.DoubleValue,
        Metric.ValueOneofCase.IntValue => metric.IntValue,
        Metric.ValueOneofCase.LongValue => metric.LongValue,
        Metric.ValueOneofCase.StringValue => metric.StringValue,
        _ => null
    };
}
