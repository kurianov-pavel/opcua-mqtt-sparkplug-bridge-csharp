using Google.Protobuf;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Org.Eclipse.Tahu.Protobuf;
using Shared;
using Metric = Org.Eclipse.Tahu.Protobuf.Payload.Types.Metric;

namespace Bridge;

/// <summary>
/// The Sparkplug B side of the bridge: one edge node with one device, the PLC.
/// Every publish goes through one lock, so the sequence numbers follow the order on the wire.
/// </summary>
public sealed class EdgeNode(BridgeOptions options) : IAsyncDisposable
{
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly IMqttClient _mqtt = new MqttClientFactory().CreateMqttClient();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<ulong, TagValue> _values = []; // the last value of every tag, by alias
    private CancellationToken _stopping;
    private int _connects;
    private ulong _bdSeq;
    private ulong _seq;
    private bool _deviceOnline;
    private long _published;
    private long _dropped;

    private string NodeTopic(string type) => Sparkplug.Topic(options.Group, type, options.Node);
    private string DeviceTopic(string type) => Sparkplug.Topic(options.Group, type, options.Node, options.Device);

    public async Task StartAsync(CancellationToken stopping)
    {
        _stopping = stopping;
        _mqtt.ApplicationMessageReceivedAsync += OnCommandAsync;
        _mqtt.DisconnectedAsync += e =>
        {
            if (e.ClientWasConnected && !_stopping.IsCancellationRequested)
            {
                Log.Write($"MQTT connection lost: {e.Reason}");
                _ = Task.Run(ConnectAsync);
            }
            return Task.CompletedTask;
        };
        await ConnectAsync();
    }

    /// <summary>Connects until it works. Every connection gets the next bdSeq, and the will carries it.</summary>
    private async Task ConnectAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            _bdSeq = (ulong)(_connects++ % 256);
            try
            {
                await _mqtt.ConnectAsync(ClientOptions(), _stopping);
                await _mqtt.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                    .WithTopicFilter(NodeTopic("NCMD"))
                    .WithTopicFilter(Sparkplug.Topic(options.Group, "DCMD", options.Node, "+"))
                    .Build(), _stopping);
                Log.Write($"MQTT connected to {options.MqttHost}:{options.MqttPort}, bdSeq {_bdSeq}");
                await BirthAsync();
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Write($"MQTT connect failed: {e.Message}");
                await Task.Delay(RetryDelay, _stopping);
            }
        }
    }

    private MqttClientOptions ClientOptions() =>
        new MqttClientOptionsBuilder()
            .WithTcpServer(options.MqttHost, options.MqttPort)
            .WithClientId(options.Node)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession(true)
            .WithKeepAlivePeriod(KeepAlive)
            .WithTimeout(TimeSpan.FromSeconds(5))
            // If this process dies, or the broker hears nothing from it for 1.5 keep-alive periods,
            // the broker publishes this NDEATH on the bridge's behalf.
            .WithWillTopic(NodeTopic("NDEATH"))
            .WithWillPayload(NodeDeath().ToByteArray())
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

    private Payload NodeDeath()
    {
        var death = new Payload { Timestamp = Sparkplug.Now() };
        death.Metrics.Add(new Metric { Name = Sparkplug.BdSeq, Datatype = (uint)DataType.Uint64, LongValue = _bdSeq });
        return death;
    }

    /// <summary>NBIRTH, and DBIRTH if the PLC is online. Sent after every connect and on a rebirth request.</summary>
    private async Task BirthAsync()
    {
        await _gate.WaitAsync();
        try
        {
            ulong now = Sparkplug.Now();
            var birth = new Payload { Timestamp = now, Seq = _seq = 0 };
            birth.Metrics.Add(new Metric { Name = Sparkplug.BdSeq, Datatype = (uint)DataType.Uint64, LongValue = _bdSeq, Timestamp = now });
            birth.Metrics.Add(new Metric { Name = Sparkplug.Rebirth, Datatype = (uint)DataType.Boolean, BooleanValue = false, Timestamp = now });
            await PublishAsync(NodeTopic("NBIRTH"), birth);
            Log.Write($"NBIRTH, bdSeq {_bdSeq}");

            if (_deviceOnline) await DeviceBirthAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>New values from the PLC. The first complete set goes out as DBIRTH, everything after it as DDATA.</summary>
    public async Task UpdateAsync(IReadOnlyList<TagValue> values)
    {
        if (values.Count == 0) return;

        await _gate.WaitAsync();
        try
        {
            foreach (TagValue value in values) _values[value.Tag.Alias] = value;

            if (!_deviceOnline)
            {
                if (_values.Count < Line3.Tags.Count) return; // a birth must carry every tag
                _deviceOnline = true;
                await DeviceBirthAsync();
                return;
            }

            var data = new Payload { Timestamp = Sparkplug.Now(), Seq = NextSeq() };
            data.Metrics.AddRange(values.Select(Sparkplug.DataMetric));
            await PublishAsync(DeviceTopic("DDATA"), data);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The PLC stopped answering. DDEATH tells every consumer that its last values are stale.</summary>
    public async Task DeviceLostAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_deviceOnline) return;
            _deviceOnline = false;
            _values.Clear();
            await PublishAsync(DeviceTopic("DDEATH"), new Payload { Timestamp = Sparkplug.Now(), Seq = NextSeq() });
            Log.Write("DDEATH");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DeviceBirthAsync()
    {
        var birth = new Payload { Timestamp = Sparkplug.Now(), Seq = NextSeq() };
        birth.Metrics.AddRange(Line3.Tags.Select(tag => Sparkplug.BirthMetric(_values[tag.Alias])));
        await PublishAsync(DeviceTopic("DBIRTH"), birth);
        Log.Write($"DBIRTH, {birth.Metrics.Count} metrics");
    }

    private ulong NextSeq() => _seq = (_seq + 1) % 256;

    /// <summary>QoS 0, as Sparkplug asks for data. While the broker is unreachable, messages are dropped.</summary>
    private async Task PublishAsync(string topic, Payload payload)
    {
        if (!_mqtt.IsConnected)
        {
            _dropped++;
            return;
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload.ToByteArray())
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .Build();
        try
        {
            await _mqtt.PublishAsync(message, CancellationToken.None);
            _published++;
        }
        catch (Exception e)
        {
            _dropped++;
            Log.Write($"Publish failed: {e.Message}");
        }
    }

    /// <summary>NCMD and DCMD. The bridge carries out one command, a rebirth request. Writes are refused.</summary>
    private async Task OnCommandAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        string topic = e.ApplicationMessage.Topic;
        Payload command;
        try
        {
            command = Payload.Parser.ParseFrom(e.ApplicationMessage.Payload);
        }
        catch (InvalidProtocolBufferException)
        {
            Log.Write($"Ignored a command that is not a Sparkplug payload on {topic}");
            return;
        }

        if (topic == NodeTopic("NCMD") && command.Metrics.Any(m => m.Name == Sparkplug.Rebirth && m.BooleanValue))
        {
            Log.Write("NCMD: rebirth requested");
            await BirthAsync();
            return;
        }

        foreach (Metric metric in command.Metrics)
        {
            string name = metric.HasName ? metric.Name : $"alias {metric.Alias}";
            Log.Write($"Refused a command for '{name}' on {topic}: this bridge does not write to the PLC");
        }
    }

    /// <summary>
    /// A clean stop. The broker sends the will only when a client vanishes,
    /// so on a clean stop the bridge publishes its NDEATH itself.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_mqtt.IsConnected)
        {
            await PublishAsync(NodeTopic("NDEATH"), NodeDeath());
            await _mqtt.DisconnectAsync();
        }
        Log.Write($"Published {_published} messages, dropped {_dropped}");
        _mqtt.Dispose();
    }
}
