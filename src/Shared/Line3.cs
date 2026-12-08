using Org.Eclipse.Tahu.Protobuf;

namespace Shared;

/// <summary>One tag of the line: where it lives in the PLC and what it is called in Sparkplug.</summary>
public sealed record LineTag(string NodeId, string Metric, ulong Alias, DataType Type, object InitialValue);

/// <summary>The ten tags of Line 3, the same line as in the simulator's line3.json.</summary>
public static class Line3
{
    public static readonly IReadOnlyList<LineTag> Tags =
    [
        new("ns=3;s=Line3.Conveyor.Running",          "Conveyor/Running",           1, DataType.Boolean, true),
        new("ns=3;s=Line3.Conveyor.Speed",            "Conveyor/Speed",             2, DataType.Float,   1.2f),
        new("ns=3;s=Line3.Conveyor.MotorTemperature", "Conveyor/MotorTemperature",  3, DataType.Float,   61.5f),
        new("ns=3;s=Line3.Filler.BottlesFilled",      "Filler/BottlesFilled",       4, DataType.Uint32,  18204u),
        new("ns=3;s=Line3.Filler.Pressure",           "Filler/Pressure",            5, DataType.Float,   2.4f),
        new("ns=3;s=Line3.Filler.TankTemperature",    "Filler/TankTemperature",     6, DataType.Float,   4.8f),
        new("ns=3;s=Line3.Capper.Torque",             "Capper/Torque",              7, DataType.Float,   1.9f),
        new("ns=3;s=Line3.Capper.Rejects",            "Capper/Rejects",             8, DataType.Uint32,  37u),
        new("ns=3;s=Line3.Capper.AlarmActive",        "Capper/AlarmActive",         9, DataType.Boolean, false),
        new("ns=3;s=Line3.State",                     "State",                     10, DataType.String,  "Running"),
    ];

    public static LineTag ByMetric(string metric) => Tags.Single(tag => tag.Metric == metric);
}

/// <summary>A value of one tag as the PLC reported it.</summary>
public sealed record TagValue(LineTag Tag, object? Value, DateTime SourceTimestamp, bool Good);
