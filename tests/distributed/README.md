# Plan 48 live two-node check

`plan48_e2e.py` brings up one core, two independent nodes and OnvifSim on this machine, records
real H.264 streams from the simulator, and checks that each node owns its archive database and
directory while `web_srv` still presents one system.

```
core  PostgreSQL :55431   ta_cfg_e2e, ta_state_e2e
      VmsCfg, web_srv     native processes + native Dapr sidecars
      RabbitMQ :5675      container
node A PostgreSQL :55432  ta_fs
      VmsFs, video_srv    native processes + native Dapr sidecars
node B PostgreSQL :55433  ta_fs
      VmsFs, video_srv    Docker containers (bridge, ports published)
      Dapr sidecars       native processes
OnvifSim in Docker         two camera sources (master, master2)
```

Run from the repository root with the local build outputs present:

```
python3 tests/distributed/plan48_e2e.py
```

Options: `--skip-build` reuses the built VmsFs and forwarder images, `--skip-fault` skips stopping
the core PostgreSQL, `--keep` keeps the work directory and logs (default:
`../plan48-e2e-work`, override with `PLAN48_E2E_DIR`). The script uses no dev-stack services and no
Keycloak (its web_srv runs with authentication disabled). It needs Docker and the images
`postgis/postgis:latest`, `rabbitmq:management`, `treealarm/vms:latest`; it builds
`plan48-vmsfs` from this checkout.

## What it proves

- Each node's `video_srv` records its camera into its own archive root and its own `VmsFs` writes
  rows only into its own PostgreSQL `ta_fs`; the core PostgreSQL has no `ta_fs` at all.
- Per-camera `web_srv` queries route to the camera's node.
- Global `web_srv` listings merge both databases: FS activity contains both cameras, and two
  retention events with the same alarm timestamp page across both nodes with `limit=1` using the
  composite `(before, beforeEventId)` cursor.
- With the core PostgreSQL stopped, both nodes keep recording into their local databases; after
  it is restarted `web_srv` answers and still fans out over both nodes.

## Docker Desktop note

On Docker Desktop (Linux VM) a container's host network and its loopback are not the machine's, so
node B runs on a bridge network. The test builds `plan48-vmsfs-net` and `plan48-vms-net` — the
product images plus `socat` — and forwards the ports that the host-side Dapr sidecars and the
containerised processes need. On a native Docker Engine those forwarders are unnecessary; the
production Linux compose keeps using host networking.

This is a live end-to-end check of the node-local FS behaviour, not a test of
`../ta_install/scripts/distributed.sh` or of the production `docker-compose.distributed.yml`
(whose core and node profiles assume separate hosts).

# Plan 48 visual stand

`plan48_stand.py` is the interactive counterpart: the standard VS Code compound `Full stack (F5)`
(core + node A on the host) and a second node (node B) in Docker. Both nodes write to their own
archive directory and their own PostgreSQL `ta_fs`; both share the core configuration database
`ta_cfg`, the state store `ta_state`, and the dev RabbitMQ. It reuses the running dev
infrastructure (`ta_vms-postgres-1`, `ta_vms-rabbitmq-1`, `ta_vms-mediamtx-1`), starting them if
needed.

```
Host (compound "Full stack (F5)")
  core: VmsCfg, VmsMap, VmsUtils, VmsLogger, VmsSingleton, VmsPtzTrackingSingleton, web_srv
  node A ("vms"): VmsFs, video_srv, VmsOnvif, VmsOnvifActors, VmsLogger, VmsAnalytics
  ta_cfg / ta_map / ta_state / ta_fs on ta_vms-postgres-1 :5432 (dev databases)
  archive <repo>/../media_storage

Docker node B (containers on ta_vms_default, sidecars sharing each app's network namespace)
  VmsFs-2, video_srv-2, VmsOnvif-2, VmsOnvifActors-2, VmsLogger-2
  node B PostgreSQL container :55533   ta_fs
  archive <work>/node-b/archive

Consul on :8500 resolves sidecars across the host/Docker boundary (the same resolver a real
distributed deployment uses). While the stand is prepared, F5's sidecars run from
<work>/f5/dapr.yaml with DAPR_HOST_IP set to the host LAN address; `down` removes that setup.

OnvifSim in Docker: master -> node A, master2 -> node B; OnvifSim API on :8090.
```

Run with the local Debug builds present (the F5 compound builds them; the images
`mcr.microsoft.com/dotnet/aspnet:10.0`, `daprio/daprd:latest`, `treealarm/vms:latest`,
`postgis/postgis:latest` and `hashicorp/consul:latest` must be present):

```
python3 tests/distributed/plan48_stand.py up
# press F5 and choose "Full stack (F5)" when prompted
python3 tests/distributed/plan48_stand.py check --wait 120
python3 tests/distributed/plan48_stand.py down
```

`up` backs up the dev databases to a timestamped directory under `<work>/backup`, resets and
recreates them, writes the stand's sidecar configuration, starts Consul, node B's PostgreSQL and
OnvifSim, and waits for the standard F5 full stack. Once VmsCfg and web_srv answer (logged in as
the dev Keycloak's `admin`/`admin`), it provisions one storage and one camera per node, starts node
B's containers, and waits for both nodes' first clips. If `up` times out before F5 starts, the
stand is still prepared: press F5 and run `plan48_stand.py complete`. `plan48_stand.py down` stops
node B, removes the stand's Consul and F5 run file once F5 has been stopped, and restores the dev
databases from the backup taken by `up` (OnvifSim and the dev infrastructure are left running; use
`tests/onvifsim/onvifsim_lab.py down` to stop the simulator). Work files live in
`../plan48-stand` (override with `PLAN48_STAND_DIR`).
