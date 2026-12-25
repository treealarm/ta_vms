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
