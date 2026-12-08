using System.Threading.Channels;
using Opc.Ua;
using Opc.Ua.Client;
using Shared;

namespace Bridge;

/// <summary>
/// The OPC UA side of the bridge. It keeps a session to the PLC, passes new values to the edge node
/// and tells it when the PLC stops answering. It reads and subscribes; it never calls the Write service.
/// </summary>
public sealed class PlcSource(BridgeOptions options, EdgeNode edgeNode)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    public async Task RunAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            ISession? session = null;
            // Cancelled by the keep-alive handler below. It lives until the session is disposed,
            // so a late keep-alive event never touches a disposed token source.
            using var lost = new CancellationTokenSource();
            try
            {
                session = await Plc.ConnectAsync(options.OpcUaEndpoint, "Line3Bridge", stopping);
                Log.Write($"OPC UA connected to {options.OpcUaEndpoint}");

                // The session reads the server state every two seconds. A failed read means the PLC is gone.
                session.KeepAliveInterval = 2000;
                session.KeepAlive += (_, e) =>
                {
                    if (!ServiceResult.IsBad(e.Status) || lost.IsCancellationRequested) return;
                    Log.Write($"OPC UA keep-alive failed: {e.Status?.StatusCode}");
                    lost.Cancel();
                };

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, lost.Token);
                if (options.Mode == "subscribe")
                    await SubscribeAsync(session, linked.Token);
                else
                    await PollAsync(session, publishAll: options.Mode == "poll-all", linked.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                // the keep-alive handler cancelled the work and has already said why
            }
            catch (Exception e) when (!stopping.IsCancellationRequested)
            {
                Log.Write($"OPC UA connection lost: {e.Message}");
            }

            await edgeNode.DeviceLostAsync(); // tell the consumers first, clean up after
            session?.Dispose();
            await Task.Delay(RetryDelay, stopping);
        }
    }

    /// <summary>
    /// Report by exception: the server samples the tags every 100 ms and sends only what changed,
    /// once per publishing interval. The bridge asks for 250 ms by default; the server may give
    /// another interval (OPC PLC gives 300 ms). The queue keeps every change in between,
    /// so a short pulse is not lost.
    /// </summary>
    private async Task SubscribeAsync(ISession session, CancellationToken ct)
    {
        var changes = Channel.CreateUnbounded<IReadOnlyList<TagValue>>();
        var tagByHandle = new Dictionary<uint, LineTag>();

#pragma warning disable CS0618 // the classic Subscription API is marked obsolete in version 2.0 of the stack
        var subscription = new Subscription(session.DefaultSubscription)
        {
            PublishingInterval = options.PublishingMs,
            PublishingEnabled = true
        };
        foreach (LineTag tag in Line3.Tags)
        {
            var item = new MonitoredItem(subscription.DefaultItem)
            {
                StartNodeId = NodeId.Parse(tag.NodeId),
                AttributeId = Attributes.Value,
                SamplingInterval = 100,
                QueueSize = 10,
                DiscardOldest = true
            };
            subscription.AddItem(item);
            tagByHandle.Add(item.ClientHandle, tag);
        }

        // The callback runs on the subscription's thread. It only queues; one loop below publishes in order.
        subscription.FastDataChangeCallback = (_, notification, _) =>
        {
            var values = new List<TagValue>();
            foreach (MonitoredItemNotification change in notification.MonitoredItems)
                values.Add(ToTagValue(tagByHandle[change.ClientHandle], change.Value));
            changes.Writer.TryWrite(values);
        };
#pragma warning restore CS0618

        session.AddSubscription(subscription);
        await subscription.CreateAsync(ct);
        // The server may change the numbers that the client asked for.
        MonitoredItem first = subscription.MonitoredItems.First();
        Log.Write($"OPC UA subscription: asked for a report every {options.PublishingMs} ms, the server gives {subscription.CurrentPublishingInterval} ms" +
                  $" (sampling {first.Status.SamplingInterval} ms, queue {first.Status.QueueSize})");

        await foreach (IReadOnlyList<TagValue> values in changes.Reader.ReadAllAsync(ct))
            await edgeNode.UpdateAsync(values);
    }

    /// <summary>The way many bridges start: read every tag on a timer.</summary>
    private async Task PollAsync(ISession session, bool publishAll, CancellationToken ct)
    {
        ReadValueId[] toRead = [.. Line3.Tags.Select(tag => new ReadValueId { NodeId = NodeId.Parse(tag.NodeId), AttributeId = Attributes.Value })];
        var previous = new Dictionary<LineTag, object?>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        do
        {
            ReadResponse response = await session.ReadAsync(null, maxAge: 0, TimestampsToReturn.Source, toRead, ct);
            var values = new List<TagValue>(Line3.Tags.Count);
            for (int i = 0; i < Line3.Tags.Count; i++)
                values.Add(ToTagValue(Line3.Tags[i], response.Results[i]));

            List<TagValue> toSend = publishAll
                ? values
                : [.. values.Where(value => !previous.TryGetValue(value.Tag, out object? old) || !Equals(old, value.Value))];
            foreach (TagValue value in values) previous[value.Tag] = value.Value;

            await edgeNode.UpdateAsync(toSend);
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private static TagValue ToTagValue(LineTag tag, DataValue value)
    {
        var timestamp = (DateTime)value.SourceTimestamp;
        return new TagValue(tag, value.WrappedValue.AsBoxedObject(),
            timestamp == DateTime.MinValue ? DateTime.UtcNow : timestamp,
            StatusCode.IsGood(value.StatusCode));
    }
}
