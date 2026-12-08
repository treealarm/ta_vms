# Fire-panel bench: SME BACnetSim

A virtual BACnet/IP fire panel for the vertical slice in
[plans/fire-panel-slice.md](../../docs/plans/fire-panel-slice.md). Dev/test only: the simulator is a
profile in the root `docker-compose.yml` and never ships in `../ta_install`.

## What runs

- **SME BACnetSim v0.8.1** (validated) — `ghcr.io/smartedge-tech-dev/sme-bacnet-sim:latest`, profile
  `bacnet`. The panel is device **1002**, named `FirePanel-1`, at virtual network **100**, MAC `01`,
  behind the simulator's router (device 4194000).
- Two zones: `Zone-101` (points `Smoke-101`, `Heat-101`) and `Zone-102` (point `Heat-102`), plus one
  analog input outside the life-safety model.
- **BACnet/IP** on `127.0.0.1:47808/udp` (the published router port); routed requests use
  `DNET=100`, `DADR=01`, hop count `0xFF`.
- **HTTP API** on `http://127.0.0.1:8091` (the simulator's own port 8080 is published as 8091
  because Keycloak owns 8080 in dev).

The adapter (`VmsBacnet`) speaks only BACnet/IP. The HTTP API belongs to the scenario driver.

## Start

```sh
docker compose --profile bacnet up -d bacnetsim
python3 tests/fire-panel/fire_panel_bench.py state
```

The simulator configuration is [bacnetsim/config.yaml](bacnetsim/config.yaml). Bridge networking is
enough because the panel is addressed directly, not discovered with Who-Is: the simulator's virtual
devices do not answer a global Who-Is, only the router does.

## Driver

```sh
python3 tests/fire-panel/fire_panel_bench.py state          # simulator's life-safety view
python3 tests/fire-panel/fire_panel_bench.py read           # zones read over routed BACnet
python3 tests/fire-panel/fire_panel_bench.py set Smoke-101 alarm
python3 tests/fire-panel/fire_panel_bench.py reset          # quiet + LifeSafetyOperation reset
python3 tests/fire-panel/fire_panel_bench.py dcc disable    # BACnet outage, HTTP stays up
python3 tests/fire-panel/fire_panel_bench.py dcc enable
```

`reset` matters because the simulator latches `Present_Value`: setting tracking back to `quiet` does
not clear the reported value, and a zone's tracking follows its members' `Present_Value`. The driver
sets every point quiet, then sends `LifeSafetyOperation` reset to the points, then to the zones.
There is no HTTP reset route; [spike/](spike/) is the test-only C# helper that sends it. It is not
part of `dotnet/ta_vms.sln` and is not production code.

## Verified on the bench (2026-12-08)

- C# `BACnet` 4.0.0 reads the panel's `objectList`, zone names and `Present_Value` through the
  router (`RoutedSource = (100, 0x01)`).
- `Present_Value` mapping: `quiet=0`, `preAlarm=1`, `alarm=2`, `fault=3`; the simulator's HTTP
  accepts `quiet`, `pre-alarm`, `alarm`, `fault`.
- `LifeSafetyOperation` reset works: point reset unlatches the point, then the zone's tracking falls
  to the members' values, and a zone reset unlatches the zone.
- `SubscribeCOV` on `lifeSafetyPoint`/`lifeSafetyZone` is refused (`covSubscriptionFailed`, 43); an
  `analogInput` subscription succeeds. The adapter therefore polls `Present_Value`.
- `POST /api/devices/1002/dcc {"state":"disable"}` makes BACnet reads fail while HTTP stays
  available; `enable` recovers. This is the connection-loss scenario.

## The adapter in the dev stack

`VmsBacnet` is an `app` profile service, so a plain dev stack starts it with the quiet
[panels.json](panels.json). To poll the simulator, add the bench override:

```sh
docker compose --profile app --profile bacnet \
  -f docker-compose.yml -f tests/fire-panel/compose.bench.yml up -d
```

The adapter listens on `BACNET_SRV_PORT` (5152) on its own loopback, inside the sidecar's network
namespace; it has no published port. For an F5 run on a host with several interfaces, set
`BACNET_LOCAL_IP` (the launch configuration uses `127.0.0.1`); a container with one interface can
leave it unset.

## Configuration for VmsBacnet

- [panels.json](panels.json) — empty, the quiet default for a dev stack.
- [panels.bench.json](panels.bench.json) — the panel above, for the bench.
- [compose.bench.yml](compose.bench.yml) — mounts the bench list over the empty one.

`VmsBacnet` also needs `BACNET_SRV_PORT`, `BACNET_POLL_INTERVAL_SECONDS`, `PUBSUB_NAME` and
`APP_ID`; it refuses to start without them.

`network_key` is the stable identity key: `source_id` is derived from
`bacnet|{network_key}|{device_instance}`. `network` is only the BACnet DNET used for routing, so
moving the panel to another router or network number does not create a new VmsMap device. Changing
`network_key` deliberately does.
