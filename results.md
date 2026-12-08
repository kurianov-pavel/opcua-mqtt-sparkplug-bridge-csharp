# Results

Measured on 2026-12-05. Two sections near the end and a second full run are from 2026-12-07. Bridge, LineDriver and Probe on the same Windows 10 machine, PLC and broker in Docker Desktop.
OPC PLC 2.15.16, Mosquitto 2.1.4, .NET 10, Release build, MQTTnet 5.2.0.1603,
OPCFoundation.NetStandard.Opc.Ua.Client 2.0.2, Google.Protobuf 3.36.2.

All numbers come from `Probe`, which is a Sparkplug host application with no user interface. Run the commands from `src/Probe`.
"Payload bytes" are the bytes of the Sparkplug (or JSON) payload. The MQTT packet adds the topic and a few header bytes.

## The same values as JSON and as Sparkplug B

`dotnet run -c Release --no-build -- sizes`:

| Message | JSON, one timestamp | JSON, a timestamp per value | Sparkplug B with names (DBIRTH) | Sparkplug B with aliases (DDATA) |
|---|---:|---:|---:|---:|
| All ten values | 281 | 604 | 365 | 163 |
| One changed value | 67 | 66 | 48 | 24 |

```
JSON, one timestamp, one changed value:
{"timestamp":1796472000000,"values":{"Filler/BottlesFilled":18205}}

Sparkplug topic: spBv1.0/Plant1/DDATA/Line3Bridge/Line3 (38 bytes)
```

The Sparkplug messages carry a timestamp per value, so the fair JSON comparison is the column
"a timestamp per value". The DBIRTH also carries the name and the data type of every tag, and an alias for each.

## One minute of the line, per bridge mode

`dotnet run -c Release --no-build -- traffic`:

| Bridge mode | DDATA messages | Values sent | Payload bytes | Bytes bridge to broker | Bytes broker to bridge | Bottle counts seen | Alarm pulses seen | Sequence gaps |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| poll-all | 61 | 610 | 9,944 | 12,567 | 0 | 55 | 0 of 2 | 0 |
| poll-changes | 61 | 189 | 3,503 | 6,068 | 0 | 56 | 2 of 2 | 0 |
| subscribe | 187 | 352 | 7,144 | 15,002 | 0 | 219 | 2 of 2 | 0 |
| subscribe-1s | 61 | 352 | 5,948 | 8,554 | 0 | 219 | 2 of 2 | 0 |

- LineDriver plays the same minute for every mode: 352 value changes, among them 219 bottle counts and two capper alarm pulses of 300 ms.
- "Bottle counts seen" counts the different new values of `Filler/BottlesFilled`, without the start value 18204.
- The counting starts when LineDriver prints `start` and ends one second after it prints `end`.
- The bytes are counted by a TCP proxy between the bridge and the broker.
- `subscribe` asks for a report every 250 ms, and OPC PLC gives one every 300 ms (see "The publishing interval that the server gives").
  `subscribe-1s` is `--mode subscribe --publishing 1000`: the same subscription, reporting once a second.
- Each DDATA message costs about 42 bytes on top of its payload: the MQTT header, the topic length and the 38-byte topic.
  For `subscribe`: (15,002 - 7,144) / 187 = 42.0 bytes.
- The broker sent nothing back to the bridge in the minute. QoS 0 has no acknowledgements,
  and MQTTnet sends no PINGREQ while it publishes all the time.
- Whether a poll mode sees the alarm pulses depends only on where the polls fall. The two pulses are exactly
  20 s apart, so both fall at the same point of the 1 s poll cycle: both are seen or both are missed.
  The `pulses` test below measures this properly.

Two earlier runs on the same day used a probe that also counted the start value 18204 when a poll returned it, and the bridge connected to
`localhost:1884`, which took 2 s longer (see the freeze test). Their poll rows: `poll-all` 57 bottle counts and 2 of 2
pulses, `poll-changes` 56 and 2 of 2; message, value and byte counts as above. Their `subscribe` rows: 189 messages,
352 values, 7,164 payload bytes, 15,105 bytes to the broker; and 187, 352, 7,144, 15,002.
The second of these earlier runs gave this `subscribe-1s` row: 61 messages, 352 values, 5,948 payload bytes, 8,561 bytes to the broker.
All subscription rows saw 219 bottle counts and 2 of 2 pulses, with no sequence gaps.

## Short alarm pulses

`dotnet run -c Release --no-build -- pulses 40`:

| Bridge mode | Alarm pulses seen |
|---|---:|
| poll-changes | 9 of 40 |
| subscribe | 40 of 40 |
| subscribe-1s | 40 of 40 |

LineDriver `--pulses 40` switches the capper alarm on for 300 ms, 40 times, with a random pause of 1.0 to 2.0 s
before each pulse (fixed seed, 72 s in all). A pulse counts as seen when the host gets the alarm as true after false.
`poll-all` reads the tags in the same way as `poll-changes`, so I did not run it separately.

## The bridge process dies

`dotnet run -c Release --no-build -- kill 5`. Probe starts the bridge, waits for NBIRTH and DBIRTH, waits one second
and kills the process, with no clean shutdown:

```
Run 1: NDEATH 15 ms after the kill, bdSeq 0 (the NBIRTH had bdSeq 0)
Run 2: NDEATH 11 ms after the kill, bdSeq 0 (the NBIRTH had bdSeq 0)
Run 3: NDEATH 11 ms after the kill, bdSeq 0 (the NBIRTH had bdSeq 0)
Run 4: NDEATH 12 ms after the kill, bdSeq 0 (the NBIRTH had bdSeq 0)
Run 5: NDEATH 10 ms after the kill, bdSeq 0 (the NBIRTH had bdSeq 0)
Min 10 ms, median 11 ms, max 15 ms
```

## The network between the bridge and the broker freezes

`dotnet run -c Release --no-build -- freeze 30`. The bridge connects through the TCP proxy, and LineDriver runs
with `--loop`, so the bridge publishes all the time. Five seconds after LineDriver starts, the proxy stops passing
anything on, in both directions, not even a closed connection. After 30 s it lets everything through again.

```
    [Bridge] 13:51:13.997 Bridge started, mode subscribe
    [Bridge] 13:51:14.080 MQTT connected to 127.0.0.1:1884, bdSeq 0
    [Bridge] 13:51:14.084 NBIRTH, bdSeq 0
    [Bridge] 13:51:14.807 OPC UA connected to opc.tcp://localhost:50000
    [Bridge] 13:51:15.211 DBIRTH, 10 metrics
13:51:21.994 Network between bridge and broker frozen
NDEATH 15.0 s after the freeze, bdSeq 0
13:51:51.995 Network back
    [Bridge] 13:51:52.004 MQTT connection lost: NormalDisconnection
    [Bridge] 13:51:52.010 MQTT connected to 127.0.0.1:1884, bdSeq 1
    [Bridge] 13:51:52.011 NBIRTH, bdSeq 1
    [Bridge] 13:51:52.011 DBIRTH, 10 metrics
NBIRTH 0.1 s after the network came back, bdSeq 1
While frozen: the bridge wrote 0 log lines, the probe received 0 DDATA messages
First NBIRTH bdSeq 0; sequence gaps seen: 0
```

- The bridge did not notice the freeze. It kept publishing and wrote no log line for 30 s.
  MQTTnet sends PINGREQ only when it has sent nothing else for a keep-alive period.
- The broker noticed after 15.0 s, 1.5 times the keep-alive of 10 s, and published the will: NDEATH with bdSeq 0.
- The DDATA messages from the frozen 30 s never arrived. QoS 0 has no acknowledgements, so the bridge did not know.
- When the proxy let the held close through, the bridge connected again with bdSeq 1 and sent NBIRTH and DBIRTH.

An earlier attempt at this test gave NDEATH after 15.3 s and NBIRTH 2.1 s after the network came back. The extra 2 s came
from the test setup: the bridge connected to `localhost:1884`, but the proxy listens on 127.0.0.1 only, and on Windows
a refused connection to `::1` costs about 2 s before the IPv4 attempt. Probe now passes `127.0.0.1:1884`.

## The PLC stops

`dotnet run -c Release --no-build -- plc kill` and `dotnet run -c Release --no-build -- plc pause`. Probe starts the
bridge, waits for DBIRTH and three more seconds, and stops the PLC container. Five seconds after the DDEATH it starts
the container again. The times start when Probe starts the `docker` command.

| How the PLC stopped | DDEATH after the stop | DBIRTH after the restart | Keep-alive status |
|---|---:|---:|---|
| `docker kill plc`, then `docker start plc` | 0.07 s | 3.02 s | BadSecureChannelClosed |
| `docker pause plc`, then `docker unpause plc` | 5.97 s | 0.44 s | BadNoCommunication |

- `docker kill` closes the TCP connection, so the OPC UA client reported the closed channel at once.
- `docker pause` keeps the connection open, but the server stops answering. The keep-alive read runs every 2 s,
  and the session reported BadNoCommunication after 5.97 s.
- While the killed container was down, one connect attempt waited until the restart and then failed with
  BadConnectionClosed. The next attempt, 2 s later, worked. So most of the 3.02 s is the bridge's retry delay.
- Every DBIRTH had all ten metrics, and there were no sequence gaps.

`plc kill`:

```
    [Bridge] 13:52:06.801 Bridge started, mode subscribe
    [Bridge] 13:52:06.890 MQTT connected to localhost:1883, bdSeq 0
    [Bridge] 13:52:06.894 NBIRTH, bdSeq 0
    [Bridge] 13:52:07.764 OPC UA connected to opc.tcp://localhost:50000
    [Bridge] 13:52:08.106 DBIRTH, 10 metrics
    [Bridge] 13:52:11.179 OPC UA keep-alive failed: [80860000] (BadSecureChannelClosed) '[80860000] (BadSecureChannelClosed)'
    [Bridge] [80860000] (BadSecureChannelClosed)
    [Bridge] 13:52:11.180 DDEATH
13:52:11.859 docker kill plc: done in 751 ms
DDEATH 0.07 s after 'docker kill plc'
13:52:17.111 docker start plc: done in 241 ms
    [Bridge] 13:52:17.287 OPC UA connection lost: [80AE0000] (BadConnectionClosed) 'Remote side closed the connection.'
    [Bridge] 13:52:19.474 OPC UA connected to opc.tcp://localhost:50000
    [Bridge] 13:52:19.885 DBIRTH, 10 metrics
DBIRTH 3.02 s after 'docker start plc', 10 metrics
Sequence gaps seen: 0
```

In this run the bridge still logged the whole keep-alive result, over two lines. It now logs only the status code.

`plc pause`:

```
    [Bridge] 13:52:50.887 Bridge started, mode subscribe
    [Bridge] 13:52:51.002 MQTT connected to localhost:1883, bdSeq 0
    [Bridge] 13:52:51.007 NBIRTH, bdSeq 0
    [Bridge] 13:52:51.916 OPC UA connected to opc.tcp://localhost:50000
    [Bridge] 13:52:52.308 DBIRTH, 10 metrics
13:52:55.393 docker pause plc: done in 80 ms
    [Bridge] 13:53:01.280 OPC UA keep-alive failed: BadNoCommunication [0x80310000]
    [Bridge] 13:53:01.284 DDEATH
DDEATH 5.97 s after 'docker pause plc'
    [Bridge] 13:53:06.347 OPC UA connected to opc.tcp://localhost:50000
13:53:06.355 docker unpause plc: done in 64 ms
    [Bridge] 13:53:06.727 DBIRTH, 10 metrics
DBIRTH 0.44 s after 'docker unpause plc', 10 metrics
Sequence gaps seen: 0
```

## A rebirth request

`dotnet run -c Release --no-build -- rebirth 5`. Probe sends NCMD with `Node Control/Rebirth` = true:

```
Run 1: NBIRTH after 57.2 ms (seq 0, bdSeq 0), DBIRTH after 57.3 ms (seq 1, 365 bytes)
Run 2: NBIRTH after 50.7 ms (seq 0, bdSeq 0), DBIRTH after 50.8 ms (seq 1, 365 bytes)
Run 3: NBIRTH after 48.6 ms (seq 0, bdSeq 0), DBIRTH after 48.6 ms (seq 1, 365 bytes)
Run 4: NBIRTH after 58.9 ms (seq 0, bdSeq 0), DBIRTH after 58.9 ms (seq 1, 365 bytes)
Run 5: NBIRTH after 48.4 ms (seq 0, bdSeq 0), DBIRTH after 48.5 ms (seq 1, 365 bytes)
Until DBIRTH: min 48.5 ms, median 50.8 ms, max 58.9 ms
```

The bridge log shows the command and both births in the same millisecond (for example `13:53:35.071` three times),
so nearly all of the time is the way from the probe through the broker to the bridge and back.

## A write command

`dotnet run -c Release --no-build -- write`. Probe sends DCMD with `Conveyor/Speed` = 2.5:

```
13:53:39.156 DCMD sent: Conveyor/Speed = 2.5
    [Bridge] 13:53:39.212 Refused a command for 'Conveyor/Speed' on spBv1.0/Plant1/DCMD/Line3Bridge/Line3: this bridge does not write to the PLC
    [Bridge] 13:53:42.214 NCMD: rebirth requested
    [Bridge] 13:53:42.214 NBIRTH, bdSeq 0
    [Bridge] 13:53:42.215 DBIRTH, 10 metrics
Conveyor/Speed before: 1.2, DDATA for it in the next 3 s: 0, after a rebirth: 1.2
```

## The publishing interval that the server gives

Measured on 2026-12-07. An OPC UA server may change the numbers that a client asks for. The bridge now logs what
it got after it has created the subscription. I started it nine times with `--publishing <ms>`:

```
13:04:45.048 OPC UA subscription: asked for a report every 50 ms, the server gives 100 ms (sampling 100 ms, queue 10)
13:04:48.436 OPC UA subscription: asked for a report every 100 ms, the server gives 100 ms (sampling 100 ms, queue 10)
13:04:51.927 OPC UA subscription: asked for a report every 150 ms, the server gives 200 ms (sampling 100 ms, queue 10)
13:04:55.275 OPC UA subscription: asked for a report every 200 ms, the server gives 200 ms (sampling 100 ms, queue 10)
13:04:58.608 OPC UA subscription: asked for a report every 250 ms, the server gives 300 ms (sampling 100 ms, queue 10)
13:05:01.869 OPC UA subscription: asked for a report every 300 ms, the server gives 300 ms (sampling 100 ms, queue 10)
13:05:05.407 OPC UA subscription: asked for a report every 400 ms, the server gives 400 ms (sampling 100 ms, queue 10)
13:05:08.624 OPC UA subscription: asked for a report every 500 ms, the server gives 500 ms (sampling 100 ms, queue 10)
13:05:12.056 OPC UA subscription: asked for a report every 1000 ms, the server gives 1000 ms (sampling 100 ms, queue 10)
```

- OPC PLC 2.15.16 rounds the publishing interval up to the next 100 ms. It gave the sampling interval of 100 ms
  and the queue size of 10 as asked.
- So the default mode `subscribe` asks for 250 ms and reports every 300 ms. `subscribe-1s` reports every 1000 ms, as asked.
- Both full runs were made before the bridge had this log line. They used the same request and the same server image,
  and their numbers fit 300 ms: the line runs for 55 of the 60 s, and 55 s / 0.3 s is 183 reports. `subscribe` sent
  186 to 189 DDATA messages. With a report every 250 ms it would be about 220.
- A bottle comes every 250 ms, so with a report every 300 ms about every fifth DDATA carries two bottle counts.

## A host that starts late

Captured on 2026-12-07 with the three commands from the README, from the repository folder: the bridge first,
`LineDriver --loop` four seconds later, and `dotnet run --project src/Probe -c Release --no-build -- watch 30`
ten seconds after the bridge. Probe sends a rebirth request first, because it has missed the births and does not
know the names behind the aliases.

The bridge log:

```
13:05:14.426 Bridge started, mode subscribe
13:05:14.544 MQTT connected to localhost:1883, bdSeq 0
13:05:14.550 NBIRTH, bdSeq 0
13:05:15.368 OPC UA connected to opc.tcp://localhost:50000
13:05:15.467 OPC UA subscription: asked for a report every 250 ms, the server gives 300 ms (sampling 100 ms, queue 10)
13:05:15.816 DBIRTH, 10 metrics
13:05:24.713 NCMD: rebirth requested
13:05:24.714 NBIRTH, bdSeq 0
13:05:24.716 DBIRTH, 10 metrics
```

The first lines of Probe:

```
13:05:24.657 Rebirth request sent
13:05:24.713 NCMD, 35 bytes: Node Control/Rebirth=True
13:05:24.754 NBIRTH seq 0, 64 bytes: bdSeq=0, Node Control/Rebirth=False
13:05:24.755 DBIRTH seq 1, 365 bytes: Conveyor/Running=True, Conveyor/Speed=1.2, Conveyor/MotorTemperature=61.5, Filler/BottlesFilled=18220, Filler/Pressure=2.37, Filler/TankTemperature=4.8, Capper/Torque=1.93, Capper/Rejects=37, Capper/AlarmActive=False, State=Running
13:05:24.755 DDATA seq 2, 24 bytes: Filler/BottlesFilled=18221
13:05:25.019 DDATA seq 3, 24 bytes: Filler/BottlesFilled=18222
13:05:25.318 DDATA seq 4, 24 bytes: Filler/BottlesFilled=18223
13:05:25.616 DDATA seq 5, 71 bytes: Conveyor/MotorTemperature=61.6, Capper/Torque=1.88, Filler/BottlesFilled=18224, Filler/BottlesFilled=18225
13:05:25.919 DDATA seq 6, 24 bytes: Filler/BottlesFilled=18226
13:05:26.218 DDATA seq 7, 24 bytes: Filler/BottlesFilled=18227
13:05:26.515 DDATA seq 8, 56 bytes: Filler/Pressure=2.38, Capper/Torque=1.89, Filler/BottlesFilled=18228
13:05:26.815 DDATA seq 9, 24 bytes: Filler/BottlesFilled=18229
13:05:27.116 DDATA seq 10, 39 bytes: Filler/BottlesFilled=18230, Filler/BottlesFilled=18231
```

- The run ended with `Sequence gaps: 0` after 100 DDATA messages in 30 s, one about every 300 ms.
  20 of the 100 carried two bottle counts.
- The DBIRTH came 98 ms after the line `Rebirth request sent`. The `rebirth` test above measures about 50 ms per request.
  Here the request was the first message of a probe that had just connected. I did not look into the difference.
- Probe also receives its own NCMD, because it subscribes to the whole group.
- Before 2026-12-07, `watch` did not ask for a rebirth, and a probe that started after the bridge printed
  `alias 4=18216` instead of `Filler/BottlesFilled=18216`. Now it asks, and it does not print a DDATA that
  arrives before the DBIRTH.

## A second run, two days later

On 2026-12-07 I deleted `bin` and `obj`, built again (0 warnings), created the two containers again with the
README commands and ran every command from `sizes` to `write` once more, in the same order. The whole set took about 10 minutes
(12:32:11 to 12:42:22). The article quotes the first run. This is what the second run gave:

`sizes`: the same eight numbers, to the byte.

`traffic`:

| Bridge mode | DDATA messages | Values sent | Payload bytes | Bytes bridge to broker | Bytes broker to bridge | Bottle counts seen | Alarm pulses seen | Sequence gaps |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| poll-all | 61 | 610 | 9,944 | 12,567 | 0 | 57 | 0 of 2 | 0 |
| poll-changes | 60 | 184 | 3,427 | 5,950 | 0 | 55 | 0 of 2 | 0 |
| subscribe | 186 | 352 | 7,134 | 14,949 | 0 | 219 | 2 of 2 | 0 |
| subscribe-1s | 61 | 352 | 5,948 | 8,557 | 0 | 219 | 2 of 2 | 0 |

`pulses 40`:

| Bridge mode | Alarm pulses seen |
|---|---:|
| poll-changes | 13 of 40 |
| subscribe | 40 of 40 |
| subscribe-1s | 40 of 40 |

The other tests:

| Test | First run, 2026-12-05 | Second run, 2026-12-07 |
|---|---|---|
| `kill 5`: NDEATH after the kill | 15, 11, 11, 12, 10 ms; median 11 ms | 19, 11, 11, 13, 15 ms; median 13 ms |
| `freeze 30`: NDEATH after the freeze | 15.0 s | 15.5 s |
| `freeze 30`: NBIRTH after the network came back | 0.1 s | 0.1 s |
| `plc kill`: DDEATH, then DBIRTH after the start | 0.07 s, 3.02 s | 0.22 s, 2.99 s |
| `plc pause`: DDEATH, then DBIRTH after the unpause | 5.97 s, 0.44 s | 5.98 s, 0.44 s |
| `rebirth 5`: until DBIRTH, min / median / max | 48.5 / 50.8 / 58.9 ms | 48.9 / 49.2 / 60.5 ms |
| `write`: `Conveyor/Speed` before, DDATA for it, after a rebirth | 1.2, 0, 1.2 | 1.2, 0, 1.2 |

- Both subscriptions again sent 352 values and delivered all 219 bottle counts and all 40 pulses. The traffic, freeze and PLC tests again saw no sequence gap.
- The poll rows move from run to run, because they depend on where the reads fall: 55 to 57 bottle counts,
  0 or 2 of the two pulses in the minute, 9 or 13 of the 40 random pulses.
- In the freeze test the bridge again wrote no log line and the probe received no DDATA while the network was frozen.
- The `plc kill` time starts when Probe starts the `docker` command, and `docker kill` itself took 907 ms this time
  (751 ms in the first run). In both runs the bridge sent DDEATH 1 or 2 ms after its OPC UA client reported the
  closed channel. The extra time lies before that, so it is probably Docker and not the bridge.
