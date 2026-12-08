# An OPC UA to MQTT bridge with Sparkplug B in C#

A small bridge that reads ten tags of a bottling line from an OPC UA server and publishes them
to an MQTT broker as one [Sparkplug B](https://sparkplug.eclipse.org/) device. Everything runs
on one machine: a free PLC simulator and the Mosquitto broker, both in Docker.

![The test setup: PLC simulator, bridge, MQTT broker and host](images/architecture.png)

What Sparkplug B adds on top of plain MQTT, and what this sample measures:

1. **Small, typed messages.** Protobuf instead of JSON, and a number (alias) instead of the tag name after the birth message.
2. **Report by exception.** The bridge publishes a value when it changes, driven by an OPC UA subscription.
3. **State that a consumer can trust.** Birth and death messages say when values are live and when they are stale,
   and sequence numbers show a lost message.

The bridge never writes to the PLC. Sparkplug commands that try to change a value are refused.

- PLC: [Microsoft OPC PLC](https://github.com/Azure-Samples/iot-edge-opc-plc) 2.15.16 with the ten Line 3 tags in `docker/plc/line3.json`
- Broker: [Eclipse Mosquitto](https://mosquitto.org/) 2.1.4, anonymous, port 1883
- Bridge: .NET 10, `MQTTnet` 5.2, `OPCFoundation.NetStandard.Opc.Ua.Client` 2.0.2, `Google.Protobuf` 3.36
- `proto/sparkplug_b.proto`: the Sparkplug B payload definition from [Eclipse Tahu](https://github.com/eclipse-tahu/tahu), licensed under EPL-2.0

## The projects

| Project | What it does |
|---|---|
| `src/Bridge` | The bridge. `PlcSource` is the OPC UA side, `EdgeNode` is the Sparkplug side. |
| `src/LineDriver` | Plays the PLC program: writes a one-minute scenario of changing values into the simulator. |
| `src/Probe` | A Sparkplug host application for testing: decodes messages, checks sequence numbers, measures. |
| `src/Shared` | The tag list, the generated Sparkplug B classes and the OPC UA connection code. |

## Run it

Build and start the PLC and the broker:

```bash
docker build -t sparkplug-plc docker/plc
docker build -t sparkplug-broker docker/broker
docker run -d --name plc -p 50000:50000 sparkplug-plc --pn=50000 --aa --ut --nf=sim/line3.json
docker run -d --name broker -p 1883:1883 sparkplug-broker
```

Build the code:

```bash
dotnet build -c Release
```

Then, in three terminals:

```bash
dotnet run --project src/Bridge -c Release --no-build
dotnet run --project src/LineDriver -c Release --no-build -- --loop
dotnet run --project src/Probe -c Release --no-build -- watch 30
```

The bridge logs its connections, births, DDEATH and commands, but not the data messages:

```
13:05:14.426 Bridge started, mode subscribe
13:05:14.544 MQTT connected to localhost:1883, bdSeq 0
13:05:14.550 NBIRTH, bdSeq 0
13:05:15.368 OPC UA connected to opc.tcp://localhost:50000
13:05:15.467 OPC UA subscription: asked for a report every 250 ms, the server gives 300 ms (sampling 100 ms, queue 10)
13:05:15.816 DBIRTH, 10 metrics
```

`watch` plays a Sparkplug host that starts late. It asks the bridge for a rebirth and prints what comes back:
its own NCMD, then NBIRTH and DBIRTH with the tag names, then every DDATA until the 30 seconds are over.
A DDATA that arrives before the DBIRTH is not printed, because the host cannot name its aliases yet.

```
13:05:24.657 Rebirth request sent
13:05:24.713 NCMD, 35 bytes: Node Control/Rebirth=True
13:05:24.754 NBIRTH seq 0, 64 bytes: bdSeq=0, Node Control/Rebirth=False
13:05:24.755 DBIRTH seq 1, 365 bytes: Conveyor/Running=True, Conveyor/Speed=1.2, ..., State=Running
13:05:24.755 DDATA seq 2, 24 bytes: Filler/BottlesFilled=18221
13:05:25.019 DDATA seq 3, 24 bytes: Filler/BottlesFilled=18222
13:05:25.318 DDATA seq 4, 24 bytes: Filler/BottlesFilled=18223
13:05:25.616 DDATA seq 5, 71 bytes: Conveyor/MotorTemperature=61.6, Capper/Torque=1.88, Filler/BottlesFilled=18224, Filler/BottlesFilled=18225
```

The bridge takes `--mode subscribe` (default), `--mode poll-all` or `--mode poll-changes`,
`--publishing <ms>` (how often the subscription may report, default 250),
`--opcua opc.tcp://host:port` and `--mqtt host:port`.
The server may give another publishing interval than the bridge asks for. OPC PLC rounds it up to the next
100 ms, so the default of 250 ms becomes a report every 300 ms. The bridge logs what it got.
LineDriver takes `--loop` to repeat the minute, and `--pulses <count>` to play only short alarm pulses.

## Topics

| Message | Topic | When |
|---|---|---|
| NBIRTH | `spBv1.0/Plant1/NBIRTH/Line3Bridge` | after every connect to the broker, and on a rebirth request |
| NDEATH | `spBv1.0/Plant1/NDEATH/Line3Bridge` | the MQTT will: the broker sends it when the bridge vanishes |
| DBIRTH | `spBv1.0/Plant1/DBIRTH/Line3Bridge/Line3` | when the PLC answers with a value for every tag |
| DDATA | `spBv1.0/Plant1/DDATA/Line3Bridge/Line3` | when values change |
| DDEATH | `spBv1.0/Plant1/DDEATH/Line3Bridge/Line3` | when the PLC stops answering |
| NCMD | `spBv1.0/Plant1/NCMD/Line3Bridge` | a host asks for a rebirth |
| DCMD | `spBv1.0/Plant1/DCMD/Line3Bridge/Line3` | a host tries to write a value; the bridge refuses |

## Measure

Each `Probe` command except `sizes` and `watch` starts its own bridge, so stop the bridge and LineDriver
from the step above first.
Run them from `src/Probe`:

```bash
dotnet run -c Release --no-build -- sizes          # the same values as JSON and as Sparkplug B
dotnet run -c Release --no-build -- traffic        # one minute of LineDriver per bridge mode
dotnet run -c Release --no-build -- pulses 40      # 40 alarm pulses of 300 ms: how many reach the host
dotnet run -c Release --no-build -- kill 5         # kill the bridge, time until NDEATH
dotnet run -c Release --no-build -- freeze 30      # freeze the network for 30 s, time until NDEATH and rebirth
dotnet run -c Release --no-build -- plc kill       # kill the PLC container, time until DDEATH and DBIRTH
dotnet run -c Release --no-build -- plc pause      # freeze the PLC container instead
dotnet run -c Release --no-build -- rebirth 5      # rebirth request, time until NBIRTH and DBIRTH
dotnet run -c Release --no-build -- write          # a DCMD that tries to change the conveyor speed
```

`plc kill` and `plc pause` run `docker` and expect the PLC container to be called `plc`.
`traffic` and `freeze` put a small TCP proxy on port 1884 between the bridge and the broker.

## Results

See [results.md](results.md) for the numbers from my machine. It has two full runs, two days apart.

The charts in `images/` show the numbers of the first run. They are drawn from the HTML files in `images/src`;
`images/src/render.ps1` turns them into PNG files and needs Microsoft Edge.

## Not covered

- No TLS and no passwords, on the broker or on the OPC UA side. Fine for a local test only.
- No store-and-forward. Values that change while the broker is unreachable are lost.
- No primary host application (`STATE` messages). The bridge publishes as soon as it is connected.
- `bdSeq` starts at 0 every time the process starts. A production edge node keeps it on disk.
- One device with ten fixed tags. The bridge does not browse the server.
- Data goes out with QoS 0, as Sparkplug asks. The will (NDEATH) uses QoS 1.

Remove the containers when you are done:

```bash
docker rm -f plc broker
```
