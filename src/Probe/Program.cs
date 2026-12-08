using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Org.Eclipse.Tahu.Protobuf;
using Probe;
using Shared;
using Metric = Org.Eclipse.Tahu.Protobuf.Payload.Types.Metric;

// Measures the bridge from the outside, the way a Sparkplug host application sees it.
// Every command except "sizes" and "watch" starts its own bridge, so stop any other bridge first.
//
//   sizes              the same values as JSON and as Sparkplug B, in bytes
//   watch [seconds]    ask for a rebirth, then print every Sparkplug message of the group
//   traffic [modes]    one minute of LineDriver per bridge mode: messages, bytes, changes delivered
//                      modes: poll-all, poll-changes, subscribe, subscribe-1s (publishing interval 1000 ms)
//   pulses [count]     alarm pulses of 300 ms at random moments: how many of them reach the host, per bridge mode
//   kill [runs]        kill the bridge process, time until NDEATH arrives
//   freeze [seconds]   freeze the network between bridge and broker, time until NDEATH and rebirth
//   plc kill|pause     stop the PLC container, time until DDEATH and, after a restart, DBIRTH
//   rebirth [runs]     send a rebirth request, time until NBIRTH and DBIRTH
//   write              send a DCMD that tries to change the conveyor speed

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

int Number(int index, int fallback) => args.Length > index ? int.Parse(args[index]) : fallback;
TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);
double Ms(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

switch (args.FirstOrDefault())
{
    case "sizes": Sizes(); break;
    case "watch": await WatchAsync(Number(1, 60)); break;
    case "traffic": await TrafficAsync(args.Length > 1 ? args[1..] : ["poll-all", "poll-changes", "subscribe", "subscribe-1s"]); break;
    case "pulses": await PulsesAsync(Number(1, 40)); break;
    case "kill": await KillAsync(Number(1, 5)); break;
    case "freeze": await FreezeAsync(Number(1, 30)); break;
    case "plc": await PlcAsync(args.Length > 1 ? args[1] : "kill"); break;
    case "rebirth": await RebirthAsync(Number(1, 5)); break;
    case "write": await WriteAsync(); break;
    default: Console.WriteLine("Commands: sizes, watch, traffic, pulses, kill, freeze, plc kill|pause, rebirth, write"); break;
}

// ---------------------------------------------------------------------------------------------

void Sizes()
{
    var time = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    List<TagValue> all = [.. Line3.Tags.Select(tag => new TagValue(tag, tag.InitialValue, time, true))];
    List<TagValue> one = [new TagValue(Line3.ByMetric("Filler/BottlesFilled"), 18205u, time, true)];

    Console.WriteLine("| Message | JSON, one timestamp | JSON, a timestamp per value | Sparkplug B with names (DBIRTH) | Sparkplug B with aliases (DDATA) |");
    Console.WriteLine("|---|---:|---:|---:|---:|");
    foreach ((string label, List<TagValue> values) in new[] { ("All ten values", all), ("One changed value", one) })
    {
        Console.WriteLine($"| {label} | {JsonFlat(values).Length} | {JsonPerValue(values).Length} " +
                          $"| {SparkplugMessage(values, Sparkplug.BirthMetric).CalculateSize()} " +
                          $"| {SparkplugMessage(values, Sparkplug.DataMetric).CalculateSize()} |");
    }

    Console.WriteLine();
    Console.WriteLine("JSON, one timestamp, one changed value:");
    Console.WriteLine(System.Text.Encoding.UTF8.GetString(JsonFlat(one)));
    Console.WriteLine();
    string topic = Sparkplug.Topic(SparkplugHost.Group, "DDATA", SparkplugHost.Node, SparkplugHost.Device);
    Console.WriteLine($"Sparkplug topic: {topic} ({topic.Length} bytes)");
}

byte[] JsonFlat(List<TagValue> values) => JsonSerializer.SerializeToUtf8Bytes(new
{
    timestamp = Sparkplug.Timestamp(values[0].SourceTimestamp),
    values = values.ToDictionary(v => v.Tag.Metric, v => v.Value)
});

byte[] JsonPerValue(List<TagValue> values) => JsonSerializer.SerializeToUtf8Bytes(
    values.ToDictionary(v => v.Tag.Metric, v => new { value = v.Value, timestamp = Sparkplug.Timestamp(v.SourceTimestamp) }));

Payload SparkplugMessage(List<TagValue> values, Func<TagValue, Metric> toMetric)
{
    var payload = new Payload { Timestamp = Sparkplug.Timestamp(values[0].SourceTimestamp), Seq = 1 };
    payload.Metrics.AddRange(values.Select(toMetric));
    return payload;
}

// ---------------------------------------------------------------------------------------------

async Task WatchAsync(int seconds)
{
    await using SparkplugHost host = await SparkplugHost.ConnectAsync();
    bool born = false;
    host.OnReceived = received =>
    {
        // A DDATA that arrives before the DBIRTH has aliases that this host cannot name yet. It is not printed.
        if (received.Type == "DBIRTH") born = true;
        if (received.Type == "DDATA" && !born) return;
        Console.WriteLine(host.Describe(received));
    };

    // A host that starts after the bridge has missed the births, so it does not know the names
    // behind the aliases. It asks for them, as a real Sparkplug host does.
    await host.SendAsync(Sparkplug.Topic(SparkplugHost.Group, "NCMD", SparkplugHost.Node), RebirthRequest());
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} Rebirth request sent");

    await Task.Delay(Seconds(seconds));
    host.OnReceived = null;
    Console.WriteLine($"Sequence gaps: {host.SequenceGaps}");
}

static Payload RebirthRequest()
{
    var command = new Payload { Timestamp = Sparkplug.Now() };
    command.Metrics.Add(new Metric { Name = Sparkplug.Rebirth, Datatype = (uint)DataType.Boolean, BooleanValue = true });
    return command;
}

// ---------------------------------------------------------------------------------------------

async Task TrafficAsync(string[] modes)
{
    var rows = new List<string>();
    foreach (string mode in modes)
    {
        Console.WriteLine($"--- mode {mode}");
        await using SparkplugHost host = await SparkplugHost.ConnectAsync();
        await using var tap = new TcpTap(1884, "localhost", 1883);

        Task<Received> birth = host.WaitAsync("DBIRTH", Seconds(60));
        using Child bridge = Child.Start("Bridge", $"{BridgeArguments(mode)} --mqtt 127.0.0.1:1884");
        await birth;

        using Child driver = Child.Start("LineDriver");
        Task<string> end = driver.WaitForLineAsync(line => line == "end", Seconds(120));
        string start = await driver.WaitForLineAsync(line => line.StartsWith("start"), Seconds(60));
        long from = Stopwatch.GetTimestamp();
        tap.ResetCounters();

        await end;
        await Task.Delay(1000); // the last changes are still on their way
        long bytesToBroker = tap.BytesToBroker;
        long bytesFromBroker = tap.BytesFromBroker;

        List<Received> data = [.. host.Since(from).Where(r => r.Type == "DDATA")];
        List<(string Name, object? Value)> metrics = DataMetrics(host, from);
        // Only new counter values: a poll right after the start can still return the start value, 18204.
        object startBottles = Line3.ByMetric("Filler/BottlesFilled").InitialValue;
        int bottleCounts = metrics.Where(m => m.Name == "Filler/BottlesFilled" && !Equals(m.Value, startBottles))
            .Select(m => m.Value).Distinct().Count();

        rows.Add($"| {mode} | {data.Count} | {metrics.Count} | {data.Sum(r => r.PayloadBytes):N0} | {bytesToBroker:N0} " +
                 $"| {bytesFromBroker:N0} | {bottleCounts} | {AlarmPulses(metrics)} of 2 | {host.SequenceGaps} |");
        Console.WriteLine($"LineDriver: {start}");
    }

    Console.WriteLine();
    Console.WriteLine("| Bridge mode | DDATA messages | Values sent | Payload bytes | Bytes bridge to broker | Bytes broker to bridge | Bottle counts seen | Alarm pulses seen | Sequence gaps |");
    Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
    rows.ForEach(Console.WriteLine);
}

// ---------------------------------------------------------------------------------------------

async Task PulsesAsync(int count)
{
    var rows = new List<string>();
    foreach (string mode in new[] { "poll-changes", "subscribe", "subscribe-1s" })
    {
        Console.WriteLine($"--- mode {mode}");
        await using SparkplugHost host = await SparkplugHost.ConnectAsync();
        Task<Received> birth = host.WaitAsync("DBIRTH", Seconds(60));
        using Child bridge = Child.Start("Bridge", BridgeArguments(mode), echo: false);
        await birth;

        using Child driver = Child.Start("LineDriver", $"--pulses {count}");
        Task<string> end = driver.WaitForLineAsync(line => line == "end", Seconds(600));
        await driver.WaitForLineAsync(line => line.StartsWith("start"), Seconds(60));
        long from = Stopwatch.GetTimestamp();
        await end;
        await Task.Delay(1500); // with a 1 s publishing interval the last pulse can arrive a little later

        rows.Add($"| {mode} | {AlarmPulses(DataMetrics(host, from))} of {count} |");
    }

    Console.WriteLine();
    Console.WriteLine("| Bridge mode | Alarm pulses seen |");
    Console.WriteLine("|---|---:|");
    rows.ForEach(Console.WriteLine);
}

static string BridgeArguments(string mode) =>
    mode == "subscribe-1s" ? "--mode subscribe --publishing 1000" : $"--mode {mode}";

/// <summary>Every value in the DDATA messages since a moment, in the order the host received them.</summary>
static List<(string Name, object? Value)> DataMetrics(SparkplugHost host, long from) =>
    [.. host.Since(from).Where(r => r.Type == "DDATA").SelectMany(r => r.Payload.Metrics)
        .Select(m => (host.NameOf(m), Sparkplug.ValueOf(m)))];

/// <summary>How many times the capper alarm went from off to on.</summary>
static int AlarmPulses(List<(string Name, object? Value)> metrics)
{
    int pulses = 0;
    bool on = false;
    foreach ((_, object? value) in metrics.Where(m => m.Name == "Capper/AlarmActive"))
    {
        if (value is true && !on) pulses++;
        on = value is true;
    }
    return pulses;
}

// ---------------------------------------------------------------------------------------------

async Task KillAsync(int runs)
{
    await using SparkplugHost host = await SparkplugHost.ConnectAsync();
    var times = new List<double>();
    for (int run = 1; run <= runs; run++)
    {
        Task<Received> nbirth = host.WaitAsync("NBIRTH", Seconds(60));
        Task<Received> dbirth = host.WaitAsync("DBIRTH", Seconds(60));
        using Child bridge = Child.Start("Bridge", echo: false);
        Received birth = await nbirth;
        await dbirth;
        await Task.Delay(1000);

        Task<Received> ndeath = host.WaitAsync("NDEATH", Seconds(120));
        long killed = Stopwatch.GetTimestamp();
        bridge.Kill();
        Received death = await ndeath;

        double ms = Ms(killed, death.Ticks);
        times.Add(ms);
        Console.WriteLine($"Run {run}: NDEATH {ms:F0} ms after the kill, bdSeq {SparkplugHost.BdSeqOf(death)} " +
                          $"(the NBIRTH had bdSeq {SparkplugHost.BdSeqOf(birth)})");
    }
    Console.WriteLine($"Min {times.Min():F0} ms, median {Median(times):F0} ms, max {times.Max():F0} ms");
}

// ---------------------------------------------------------------------------------------------

async Task FreezeAsync(int frozenSeconds)
{
    await using SparkplugHost host = await SparkplugHost.ConnectAsync();
    await using var tap = new TcpTap(1884, "localhost", 1883);

    Task<Received> nbirth0 = host.WaitAsync("NBIRTH", Seconds(60));
    Task<Received> dbirth = host.WaitAsync("DBIRTH", Seconds(60));
    using Child bridge = Child.Start("Bridge", "--mqtt 127.0.0.1:1884");
    Received firstBirth = await nbirth0;
    await dbirth;

    using Child driver = Child.Start("LineDriver", "--loop", echo: false);
    await driver.WaitForLineAsync(line => line.StartsWith("start"), Seconds(60));
    await Task.Delay(Seconds(5));

    Task<Received> ndeath = host.WaitAsync("NDEATH", Seconds(120));
    long frozen = Stopwatch.GetTimestamp();
    tap.Freeze();
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} Network between bridge and broker frozen");

    Received death = await ndeath;
    Console.WriteLine($"NDEATH {Ms(frozen, death.Ticks) / 1000:F1} s after the freeze, bdSeq {SparkplugHost.BdSeqOf(death)}");

    TimeSpan left = Seconds(frozenSeconds) - Stopwatch.GetElapsedTime(frozen);
    if (left > TimeSpan.Zero) await Task.Delay(left);

    Task<Received> nbirth = host.WaitAsync("NBIRTH", Seconds(120));
    Task<Received> rebirthDevice = host.WaitAsync("DBIRTH", Seconds(120));
    long thawed = Stopwatch.GetTimestamp();
    tap.Unfreeze();
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} Network back");

    Received birth = await nbirth;
    await rebirthDevice;
    Console.WriteLine($"NBIRTH {Ms(thawed, birth.Ticks) / 1000:F1} s after the network came back, bdSeq {SparkplugHost.BdSeqOf(birth)}");

    int lines = bridge.LinesSince(frozen).Count(l => l.Ticks < thawed);
    int dataWhileFrozen = host.Since(frozen).Count(r => r.Type == "DDATA" && r.Ticks < thawed);
    Console.WriteLine($"While frozen: the bridge wrote {lines} log lines, the probe received {dataWhileFrozen} DDATA messages");
    Console.WriteLine($"First NBIRTH bdSeq {SparkplugHost.BdSeqOf(firstBirth)}; sequence gaps seen: {host.SequenceGaps}");
}

// ---------------------------------------------------------------------------------------------

async Task PlcAsync(string how)
{
    (string down, string up) = how == "pause" ? ("pause plc", "unpause plc") : ("kill plc", "start plc");

    await using SparkplugHost host = await SparkplugHost.ConnectAsync();
    Task<Received> dbirth = host.WaitAsync("DBIRTH", Seconds(60));
    using Child bridge = Child.Start("Bridge");
    await dbirth;
    await Task.Delay(Seconds(3));

    Task<Received> ddeath = host.WaitAsync("DDEATH", Seconds(120));
    long stopped = Stopwatch.GetTimestamp();
    await DockerAsync(down);
    Received death = await ddeath;
    Console.WriteLine($"DDEATH {Ms(stopped, death.Ticks) / 1000:F2} s after 'docker {down}'");

    await Task.Delay(Seconds(5));
    Task<Received> rebirth = host.WaitAsync("DBIRTH", Seconds(120));
    long started = Stopwatch.GetTimestamp();
    await DockerAsync(up);
    Received birth = await rebirth;
    Console.WriteLine($"DBIRTH {Ms(started, birth.Ticks) / 1000:F2} s after 'docker {up}', {birth.Payload.Metrics.Count} metrics");
    Console.WriteLine($"Sequence gaps seen: {host.SequenceGaps}");
}

async Task DockerAsync(string arguments)
{
    using var docker = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
    long from = Stopwatch.GetTimestamp();
    await docker.WaitForExitAsync();
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} docker {arguments}: done in {Ms(from, Stopwatch.GetTimestamp()):F0} ms");
}

// ---------------------------------------------------------------------------------------------

async Task RebirthAsync(int runs)
{
    await using SparkplugHost host = await SparkplugHost.ConnectAsync();
    Task<Received> first = host.WaitAsync("DBIRTH", Seconds(60));
    using Child bridge = Child.Start("Bridge");
    await first;
    await Task.Delay(1000);

    string topic = Sparkplug.Topic(SparkplugHost.Group, "NCMD", SparkplugHost.Node);
    var times = new List<double>();
    for (int run = 1; run <= runs; run++)
    {
        Task<Received> nbirth = host.WaitAsync("NBIRTH", Seconds(30));
        Task<Received> dbirth = host.WaitAsync("DBIRTH", Seconds(30));
        Payload command = RebirthRequest();

        long sent = Stopwatch.GetTimestamp();
        await host.SendAsync(topic, command);
        Received node = await nbirth;
        Received device = await dbirth;
        times.Add(Ms(sent, device.Ticks));
        Console.WriteLine($"Run {run}: NBIRTH after {Ms(sent, node.Ticks):F1} ms (seq {node.Payload.Seq}, bdSeq {SparkplugHost.BdSeqOf(node)}), " +
                          $"DBIRTH after {Ms(sent, device.Ticks):F1} ms (seq {device.Payload.Seq}, {device.PayloadBytes} bytes)");
        await Task.Delay(500);
    }
    Console.WriteLine($"Until DBIRTH: min {times.Min():F1} ms, median {Median(times):F1} ms, max {times.Max():F1} ms");
}

// ---------------------------------------------------------------------------------------------

async Task WriteAsync()
{
    await using SparkplugHost host = await SparkplugHost.ConnectAsync();
    Task<Received> first = host.WaitAsync("DBIRTH", Seconds(60));
    using Child bridge = Child.Start("Bridge");
    Received birth = await first;
    object? before = Sparkplug.ValueOf(birth.Payload.Metrics.First(m => m.Name == "Conveyor/Speed"));

    var command = new Payload { Timestamp = Sparkplug.Now() };
    command.Metrics.Add(new Metric { Name = "Conveyor/Speed", Datatype = (uint)DataType.Float, FloatValue = 2.5f });
    long sent = Stopwatch.GetTimestamp();
    await host.SendAsync(Sparkplug.Topic(SparkplugHost.Group, "DCMD", SparkplugHost.Node, SparkplugHost.Device), command);
    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} DCMD sent: Conveyor/Speed = 2.5");
    await Task.Delay(Seconds(3));

    int speedChanges = host.Since(sent)
        .Where(r => r.Type == "DDATA")
        .SelectMany(r => r.Payload.Metrics)
        .Count(m => host.NameOf(m) == "Conveyor/Speed");

    Task<Received> rebirth = host.WaitAsync("DBIRTH", Seconds(30));
    await host.SendAsync(Sparkplug.Topic(SparkplugHost.Group, "NCMD", SparkplugHost.Node), RebirthRequest());
    object? after = Sparkplug.ValueOf((await rebirth).Payload.Metrics.First(m => m.Name == "Conveyor/Speed"));

    Console.WriteLine($"Conveyor/Speed before: {before}, DDATA for it in the next 3 s: {speedChanges}, after a rebirth: {after}");
}

static double Median(List<double> values)
{
    double[] sorted = [.. values.Order()];
    return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
