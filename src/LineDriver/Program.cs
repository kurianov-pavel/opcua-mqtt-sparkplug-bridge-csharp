using System.Diagnostics;
using Opc.Ua;
using Opc.Ua.Client;
using Shared;

// Plays the PLC program of Line 3: writes changing values into the ten tags of the simulator.
// The scenario is the same on every run (fixed random seed) and lasts one minute:
//   - a bottle every 250 ms while the line runs
//   - pressure and cap torque move a little every second
//   - motor and tank temperature drift every 5 and 10 seconds
//   - a reject at 12, 31 and 47 s
//   - a capper alarm that lasts 300 ms, at 20 and 40 s
//   - the line stops at 50 s and runs again from 55 s
//
//   --opcua   OPC UA endpoint, default opc.tcp://localhost:50000
//   --loop    repeat the run until Ctrl+C
//   --pulses  N: instead of the scenario, N capper alarm pulses of 300 ms at random moments

int i = Array.IndexOf(args, "--opcua");
string endpoint = i >= 0 && i + 1 < args.Length ? args[i + 1] : "opc.tcp://localhost:50000";
bool loop = args.Contains("--loop");
int p = Array.IndexOf(args, "--pulses");
int pulses = p >= 0 && p + 1 < args.Length ? int.Parse(args[p + 1]) : 0;

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

List<Step> scenario = pulses > 0 ? Scenario.Pulses(pulses) : Scenario.Build();
int lengthMs = pulses > 0 ? scenario[^1].AtMs + 1000 : 60_000;
string description = pulses > 0
    ? $"{pulses} alarm pulses of 300 ms in {lengthMs / 1000} s"
    : $"{scenario.Count} value changes in 60 s";
using ISession session = await Plc.ConnectAsync(endpoint, "Line3Driver", stopping.Token);

try
{
    do
    {
        // Back to the start state, so that every run counts the same changes.
        await WriteAsync(session, Line3.Tags.Select(tag => (tag, tag.InitialValue)), stopping.Token);
        await Task.Delay(1000, stopping.Token);

        Console.WriteLine($"start: {description}");
        var clock = Stopwatch.StartNew();
        foreach (IGrouping<int, Step> due in scenario.GroupBy(step => step.AtMs))
        {
            long wait = due.Key - clock.ElapsedMilliseconds;
            if (wait > 0) await Task.Delay((int)wait, stopping.Token);
            await WriteAsync(session, due.Select(step => (step.Tag, step.Value)), stopping.Token);
        }

        long rest = lengthMs - clock.ElapsedMilliseconds;
        if (rest > 0) await Task.Delay((int)rest, stopping.Token);
        Console.WriteLine("end");
    }
    while (loop);
}
catch (OperationCanceledException)
{
}

static async Task WriteAsync(ISession session, IEnumerable<(LineTag Tag, object Value)> values, CancellationToken ct)
{
    WriteValue[] toWrite = [.. values.Select(v => new WriteValue
    {
        NodeId = NodeId.Parse(v.Tag.NodeId),
        AttributeId = Attributes.Value,
        Value = new DataValue(v.Value switch
        {
            bool b => new Variant(b),
            float f => new Variant(f),
            uint u => new Variant(u),
            string s => new Variant(s),
            _ => throw new NotSupportedException(v.Value.GetType().Name)
        })
    })];

    WriteResponse response = await session.WriteAsync(null, toWrite, ct);
    for (int n = 0; n < toWrite.Length; n++)
    {
        if (StatusCode.IsBad(response.Results[n]))
            throw new InvalidOperationException($"Write to {toWrite[n].NodeId} failed: {response.Results[n]}");
    }
}

sealed record Step(int AtMs, LineTag Tag, object Value);

static class Scenario
{
    public static List<Step> Build()
    {
        var random = new Random(42);
        var steps = new List<Step>();
        var current = Line3.Tags.ToDictionary(tag => tag, tag => tag.InitialValue);

        void Set(int atMs, string metric, object value)
        {
            LineTag tag = Line3.ByMetric(metric);
            if (Equals(current[tag], value)) return; // only real changes count
            current[tag] = value;
            steps.Add(new Step(atMs, tag, value));
        }

        float Noise(float range) => (float)(random.NextDouble() * 2 - 1) * range;

        uint bottles = 18204, rejects = 37;
        float motor = 61.5f, tank = 4.8f;

        for (int t = 0; t < 60_000; t += 250)
        {
            bool running = t < 50_000 || t >= 55_000;

            if (t == 50_000)
            {
                Set(t, "State", "Stopped");
                Set(t, "Conveyor/Running", false);
                Set(t, "Conveyor/Speed", 0f);
            }
            if (t == 55_000)
            {
                Set(t, "State", "Starting");
                Set(t, "Conveyor/Running", true);
                Set(t, "Conveyor/Speed", 1.2f);
            }
            if (t == 56_000) Set(t, "State", "Running");

            if (running && t > 0) Set(t, "Filler/BottlesFilled", ++bottles);

            if (t % 1000 == 0)
            {
                Set(t, "Filler/Pressure", MathF.Round(2.4f + Noise(0.05f), 2));
                if (running) Set(t, "Capper/Torque", MathF.Round(1.9f + Noise(0.05f), 2));
            }
            if (t % 5000 == 0 && t > 0)
            {
                motor = MathF.Round(motor + 0.05f + Noise(0.2f), 1);
                Set(t, "Conveyor/MotorTemperature", motor);
            }
            if (t % 10_000 == 0 && t > 0)
            {
                tank = MathF.Round(tank + Noise(0.1f), 1);
                Set(t, "Filler/TankTemperature", tank);
            }

            if (t is 12_000 or 31_000 or 47_000) Set(t, "Capper/Rejects", ++rejects);
            if (t is 20_000 or 40_000) Set(t, "Capper/AlarmActive", true);
            if (t is 20_250 or 40_250) Set(t + 50, "Capper/AlarmActive", false); // off 300 ms after it came on
        }

        return [.. steps.OrderBy(step => step.AtMs)];
    }

    /// <summary>
    /// Capper alarm pulses of 300 ms, each after a random pause of 1.0 to 2.0 s,
    /// so every pulse starts at a different point of a one-second poll cycle.
    /// </summary>
    public static List<Step> Pulses(int count)
    {
        var random = new Random(7);
        LineTag alarm = Line3.ByMetric("Capper/AlarmActive");
        var steps = new List<Step>();
        int t = 0;
        for (int n = 0; n < count; n++)
        {
            t += 1000 + random.Next(1000);
            steps.Add(new Step(t, alarm, true));
            steps.Add(new Step(t + 300, alarm, false));
            t += 300;
        }
        return steps;
    }
}
