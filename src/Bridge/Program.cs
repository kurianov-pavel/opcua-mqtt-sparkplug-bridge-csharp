using Bridge;

// A bridge from an OPC UA server to MQTT with Sparkplug B. It publishes the ten Line 3 tags
// as one Sparkplug device and never writes to the PLC.
//
//   --opcua  OPC UA endpoint, default opc.tcp://localhost:50000
//   --mqtt   MQTT broker as host:port, default localhost:1883
//   --mode   subscribe     (default) an OPC UA subscription reports each change, the bridge publishes it
//            poll-all      read the ten tags every second and publish all ten
//            poll-changes  read the ten tags every second and publish the ones that changed
//   --publishing  how often the subscription may report, in ms, default 250

BridgeOptions options = BridgeOptions.Parse(args);
using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

Log.Write($"Bridge started, mode {options.Mode}");
await using var edgeNode = new EdgeNode(options);
await edgeNode.StartAsync(stopping.Token);

try
{
    await new PlcSource(options, edgeNode).RunAsync(stopping.Token);
}
catch (OperationCanceledException)
{
    Log.Write("Stopping");
}

namespace Bridge
{
    public sealed record BridgeOptions(string OpcUaEndpoint, string MqttHost, int MqttPort, string Mode, int PublishingMs)
    {
        public string Group => "Plant1";
        public string Node => "Line3Bridge";
        public string Device => "Line3";

        public static BridgeOptions Parse(string[] args)
        {
            string Get(string name, string fallback)
            {
                int i = Array.IndexOf(args, name);
                return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
            }

            string mode = Get("--mode", "subscribe");
            if (mode is not ("subscribe" or "poll-all" or "poll-changes"))
                throw new ArgumentException($"Unknown mode '{mode}'. Use subscribe, poll-all or poll-changes.");

            string[] mqtt = Get("--mqtt", "localhost:1883").Split(':');
            return new BridgeOptions(Get("--opcua", "opc.tcp://localhost:50000"), mqtt[0], int.Parse(mqtt[1]), mode,
                int.Parse(Get("--publishing", "250")));
        }
    }

    public static class Log
    {
        public static void Write(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {text}");
    }
}
