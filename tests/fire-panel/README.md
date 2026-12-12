# Fire-panel bench: SME BACnetSim

A virtual BACnet/IP fire panel for the vertical slice in
[plans/archive/device-integration.md](../../docs/plans/archive/device-integration.md). Dev/test only: the simulator is a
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

The lifecycle scenarios read the product back through the gateway (web_srv.Server REST), the same
path the browser uses, so the whole stack must be up: VmsBacnet, VmsMap, VmsCfg, web-vms and the
Keycloak they log in to. The defaults are the dev ones (`http://127.0.0.1:5134`, `admin`/`admin`).

```sh
python3 tests/fire-panel/fire_panel_bench.py provision      # API-created panel, polled without a restart
python3 tests/fire-panel/fire_panel_bench.py cold           # created while VmsBacnet is stopped, picked up on return
python3 tests/fire-panel/fire_panel_bench.py enable         # disabled without polling, enabled again
python3 tests/fire-panel/fire_panel_bench.py reconfigure    # address change mid-poll, OFFLINE and back
python3 tests/fire-panel/fire_panel_bench.py alarm          # FIRE_ALARM, critical fire row, picture and space
python3 tests/fire-panel/fire_panel_bench.py prealarm       # warning, not aggregated
python3 tests/fire-panel/fire_panel_bench.py fault          # panel-reported fault, not source='fault'
python3 tests/fire-panel/fire_panel_bench.py point          # a point placed after the fire shows it at once
python3 tests/fire-panel/fire_panel_bench.py rights         # a right on one space reaches the whole family
python3 tests/fire-panel/fire_panel_bench.py outage         # OFFLINE, fire survives recovery
python3 tests/fire-panel/fire_panel_bench.py delete         # cascade, no revival, then a new generation
python3 tests/fire-panel/fire_panel_bench.py all            # all of the above, in order
python3 tests/fire-panel/fire_panel_bench.py all --skip cold  # a dev-stack adapter without compose control
```

Each scenario starts from a quiet panel (a reset plus closing returned fire rows), creates its own
uniquely named space, and removes it on the way out. `POLL` is read from
`BACNET_POLL_INTERVAL_SECONDS`, so the waits follow the adapter's own interval. The driver does not
restart the stack; `cold` stops and starts the compose pair `vmsbacnet` + `vmsbacnet-dapr` (`FIRE_PANEL_ADAPTER_SERVICE`
renames the app), and `all` requires that compose adapter. For a dev-stack or F5 adapter run
`all --skip cold`: the scenario cannot control a process it did not start. `--skip` takes a
comma-separated list; an unknown name is an error, not a silent skip.

`cold` stops the adapter, checks `ListIntegrations`/`Health` report it unavailable, deletes the
panel, creates it through `POST /api/devices` while the adapter is down, and checks that no map node
exists. The restore runs in `finally`, so it is attempted even when the checks fail; its success is
proved by `available=true` and `health=healthy`, not by `docker compose start` returning. If the
adapter did not come back, the scenario fails with the last availability/health answers and `all`
stops there. If both the check and the restore fail, both errors are reported and the check's error
is the one that propagates.

`enable` disables the panel through `PUT /api/devices/{id}/enabled`, waits for `DISABLED`, checks
the zones keep their last domain state and the adapter stops counting the device in `Health`, then
enables it and waits for `CONNECTED`. `reconfigure` changes `host` to an unreachable address while
the panel is polling, waits for `OFFLINE`, checks that a fire opened before the change stays open,
checks that an old `expectedRevision` is refused with 409, restores the host and waits for
`CONNECTED`. The host is restored in `finally` even when a check fails.

`provision` removes a panel left by an earlier run, then creates the device through
`POST /api/devices` and waits for its node: the adapter read the registry without a restart.
`delete` removes the device through `DELETE /api/devices/{id}` and proves that the nodes, pictures
and rows go with it and that unreachable snapshots do not revive it; re-creating the same
`network_key`/`device_instance` returns the same UUIDv5 id with a new generation, which the running
adapter polls again.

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
- The lifecycle scenarios below passed against the live stack on the same day: a zone alarm
  reaches the panel's counter, every picture and its space; a pre-alarm and the panel's fault do
  not; the alarm returns rather than closes; the picture placed after the fire shows it; a right on
  one space reaches the panel, its zones and its pictures; connection loss leaves the fire open;
  deletion takes the parts, pictures, alarms and states, and only a successful snapshot revives it.

## The adapter in the dev stack

`VmsBacnet` is an `app` profile service with no panel file: it registers with VmsCfg and polls the
`fire_panel` devices the registry lists. The bench provisions its panel through REST, so the compose
start needs no override:

```sh
docker compose --profile app --profile bacnet up -d
FIRE_PANEL_HOST=bacnetsim python3 tests/fire-panel/fire_panel_bench.py all
```

`FIRE_PANEL_HOST` is the address the *adapter* uses. The compose adapter reaches the simulator by
its service name; a local (F5/`dev_stack.py`) adapter runs outside that network and uses the
default `127.0.0.1`. The bench's own direct BACnet reads always use the published loopback port.

The adapter listens on `BACNET_SRV_PORT` (5152) on its own loopback, inside the sidecar's network
namespace; it has no published port. For an F5 run on a host with several interfaces, set
`BACNET_LOCAL_IP` (the launch configuration uses `127.0.0.1`); a container with one interface can
leave it unset.

## Panel configuration

The panel is a VmsCfg device of kind `fire_panel` (`integration: bacnet`). The bench creates it with
`POST /api/devices` from these fields:

```json
{ "network_key": "bench", "device_instance": 1002, "network": 100,
  "address": "01", "host": "<FIRE_PANEL_HOST>", "port": 47808 }
```

`network_key`/`device_instance` are the UUIDv5 identity VmsCfg computes; `network`/`address` are
only the route, so moving the panel to another router or network number does not create a new
device, while changing the key deliberately does. There is no panel file any more.

`VmsBacnet` also needs `BACNET_SRV_PORT`, `BACNET_POLL_INTERVAL_SECONDS`, `APP_ID`, `PUBSUB_NAME`
and `DAPR_CFG_APP_ID` — the Dapr app id of VmsCfg, which registration and the device read go
through; it refuses to start without them. `BACNET_LOCAL_IP` is optional and names the interface the
BACnet/IP stack binds to.

### Old test data

Before D3 the panel was a device of `source_kind='bacnet'`. Such nodes are not migrated or removed
by the map (they are not in the catalog), so a dev map that still has them shows both. Recreate the
test data — or delete the old `bacnet` nodes — before running the bench; the scenarios resolve their
nodes by the device id, so a stale node cannot be mistaken for the new one.
