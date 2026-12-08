using System.Diagnostics;
using System.Globalization;
using Google.Protobuf;
using MQTTnet;
using Org.Eclipse.Tahu.Protobuf;
using Shared;
using Metric = Org.Eclipse.Tahu.Protobuf.Payload.Types.Metric;

namespace Probe;

/// <summary>One Sparkplug message as the probe received it. Ticks come from Stopwatch.GetTimestamp().</summary>
public sealed record Received(long Ticks, string Type, string Topic, Payload Payload, int PayloadBytes);

/// <summary>
/// The consuming side: subscribes to the group, decodes every message, learns the aliases from DBIRTH
/// and checks that the sequence numbers have no gaps.
/// </summary>
public sealed class SparkplugHost : IAsyncDisposable
{
    public const string Group = "Plant1";
    public const string Node = "Line3Bridge";
    public const string Device = "Line3";

    private readonly IMqttClient _mqtt = new MqttClientFactory().CreateMqttClient();
    private readonly object _sync = new();
    private readonly List<Received> _received = [];
    private readonly List<(Func<Received, bool> Match, TaskCompletionSource<Received> Done)> _waiters = [];
    private readonly Dictionary<ulong, string> _names = [];
    private ulong? _lastSeq;

    public int SequenceGaps { get; private set; }
    public Action<Received>? OnReceived { get; set; }

    public static async Task<SparkplugHost> ConnectAsync(string host = "localhost", int port = 1883)
    {
        var probe = new SparkplugHost();
        probe._mqtt.ApplicationMessageReceivedAsync += e =>
        {
            probe.Add(e.ApplicationMessage);
            return Task.CompletedTask;
        };
        await probe._mqtt.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"probe-{Environment.ProcessId}")
            .WithCleanSession(true)
            .Build());
        await probe._mqtt.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter($"{Sparkplug.Namespace}/{Group}/#")
            .Build());
        return probe;
    }

    private void Add(MqttApplicationMessage message)
    {
        long ticks = Stopwatch.GetTimestamp();
        var received = new Received(ticks, message.Topic.Split('/')[2], message.Topic,
            Payload.Parser.ParseFrom(message.Payload), (int)message.Payload.Length);

        lock (_sync)
        {
            if (received.Type == "DBIRTH")
                foreach (Metric metric in received.Payload.Metrics) _names[metric.Alias] = metric.Name;

            CheckSequence(received);
            _received.Add(received);
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (!_waiters[i].Match(received)) continue;
                _waiters[i].Done.TrySetResult(received);
                _waiters.RemoveAt(i);
            }
        }
        OnReceived?.Invoke(received);
    }

    /// <summary>Every message of the edge node after a birth carries the previous seq plus one, 255 wraps to 0.</summary>
    private void CheckSequence(Received received)
    {
        if (received.Type is "NDEATH" or "NCMD" or "DCMD") return; // a will has no seq; commands come from hosts
        if (received.Type == "NBIRTH")
        {
            _lastSeq = received.Payload.Seq;
            return;
        }
        if (_lastSeq is { } last && received.Payload.Seq != (last + 1) % 256) SequenceGaps++;
        _lastSeq = received.Payload.Seq;
    }

    /// <summary>Waits for the next message that matches. Call it before the action that causes the message.</summary>
    public Task<Received> WaitAsync(string type, TimeSpan timeout) => WaitAsync(r => r.Type == type, timeout);

    public Task<Received> WaitAsync(Func<Received, bool> match, TimeSpan timeout)
    {
        var done = new TaskCompletionSource<Received>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _waiters.Add((match, done));
        return done.Task.WaitAsync(timeout);
    }

    public List<Received> Since(long ticks)
    {
        lock (_sync) return [.. _received.Where(r => r.Ticks >= ticks)];
    }

    public string NameOf(Metric metric)
    {
        if (metric.HasName) return metric.Name;
        lock (_sync) return _names.TryGetValue(metric.Alias, out string? name) ? name : $"alias {metric.Alias}";
    }

    public static ulong BdSeqOf(Received received) =>
        received.Payload.Metrics.First(m => m.Name == Sparkplug.BdSeq).LongValue;

    public string Describe(Received r)
    {
        string metrics = string.Join(", ", r.Payload.Metrics.Select(m =>
            $"{NameOf(m)}={(m.IsNull ? "null" : Convert.ToString(Sparkplug.ValueOf(m), CultureInfo.InvariantCulture))}"));
        string seq = r.Payload.HasSeq ? $" seq {r.Payload.Seq}" : "";
        return $"{DateTime.Now:HH:mm:ss.fff} {r.Type}{seq}, {r.PayloadBytes} bytes: {metrics}";
    }

    public async Task SendAsync(string topic, Payload payload) =>
        await _mqtt.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload.ToByteArray())
            .Build());

    public async ValueTask DisposeAsync()
    {
        if (_mqtt.IsConnected) await _mqtt.DisconnectAsync();
        _mqtt.Dispose();
    }
}
