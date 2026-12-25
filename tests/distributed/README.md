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

`plan48_stand.py` is the interactive counterpart: a full Docker system (core + node A) and a
second node (node B) started from VS Code with F5 under the debugger. Both write to their own
archive directory and their own PostgreSQL `ta_fs`; both share the core configuration database in
Docker. It reuses the running dev infrastructure (`ta_vms-postgres-1`, `ta_vms-rabbitmq-1`,
`ta_vms-mediamtx-1`), starting them if needed, and uses the stand-only databases `ta_cfg_stand`,
`ta_map_stand` and `ta_state_stand` so the regular dev databases are left alone.

```
Docker system (core + node A)
  ta_cfg_stand / ta_map_stand / ta_state_stand  on ta_vms-postgres-1 :5432
  VmsCfg, VmsMap, VmsUtils, VmsLogger, VmsSingleton, VmsPtzTrackingSingleton, web_srv
  VmsFs, video_srv, VmsOnvif, VmsOnvifActors    (app containers + their Dapr sidecars)
  node A PostgreSQL container :55532   ta_fs
  archive <work>/node-a/archive

F5 node B (compound "Plan 48 node 2 (F5)")
  VmsFs-2, video_srv-2, VmsOnvif-2, VmsOnvifActors-2, VmsLogger-2
  node B PostgreSQL container :55533   ta_fs
  archive <work>/node-b/archive
  Dapr sidecars are containers on ta_vms_default; host socat proxies connect them to the
  F5 processes' loopback ports.

OnvifSim in Docker: master -> node A, master2 -> node B; OnvifSim API on :8090.
```

Run with the local Debug builds present (once `dotnet build dotnet/ta_vms.sln` and the
`video_srv` build):

```
python3 tests/distributed/plan48_stand.py up
# Open http://127.0.0.1:5134, then press F5 and choose "Plan 48 node 2 (F5)"
python3 tests/distributed/plan48_stand.py check --wait 120
python3 tests/distributed/plan48_stand.py down
```

`up` starts OnvifSim, resets and creates the stand databases, starts the Docker apps and their
sidecars, provisions one storage and one camera per node, waits for node A's first clip, and
prepares the node B sidecars. The compound's `prepare: node2` task builds the solution and runs
`plan48_stand.py node-b-sidecars up` before starting the F5 processes; `plan48_stand.py down`
stops the stand containers, sidecars and host proxies (OnvifSim and the dev infrastructure are
left running; use `tests/onvifsim/onvifsim_lab.py down` to stop the simulator). Work files live
in `../plan48-stand` (override with `PLAN48_STAND_DIR`).
