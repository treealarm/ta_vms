# Scaling classes, the core-and-nodes layout, and infrastructure of its own

> Moved out of `CLAUDE.md`. These are the full statements; the rules themselves live there.

### Scaling model per service

- `web_srv.Server` — stateless, scales by **replicas**. Keep it that way: no per-instance session
  tables (WHEP session state travels in an AES-GCM sealed token, see `WhepSessionToken`), no
  subscriptions, no local files.
- `video_srv` (`vms`) and `VmsFs` — scale by **sharding**: one pair per node, pinned to that
  node's storage. More capacity means another server↔FS pair, never a second replica of the same
  app id.
- `VmsOnvif` and `VmsOnvifActors` — also **sharded by node**, for a different reason: ONVIF reaches a
  camera over the same local subnet RTSP does, so an instance can only serve the cameras of the media
  server it sits next to. `OWN_SERVER_ID` names that node; the actor type name carries it too
  (`CameraActorType`), because Dapr placement routes actors by type name and would otherwise put a
  camera's actor on a host with no route to it.
- `VmsSingleton` — **exactly one instance, ever.** The suffix is the deployment contract: this is
  where work that must happen once for the whole system lives, together with in-memory aggregation a
  second copy would split rather than share (all replicas of one app id share a Dapr consumer group,
  so each would see half the events). Anything that does not need that property must not go here —
  otherwise it becomes a dumping ground and the guarantee stops meaning anything.
- `VmsAnalytics` — **sharded by node**, like `VmsOnvif`: each instance serves the cameras of the
  media server named by its `OWN_SERVER_ID`, drives that node's `analytics-worker`s
  (`DAPR_ANALYTICS_WORKER_APP_IDS`, sharded among them by rendezvous hash), writes crops to that
  node's storage disk and holds the live detection/event broadcasters for its cameras. The app id
  is `vmsanalytics` on the core/standalone (node `vms`) and `vmsanalytics-<name>` on a node; the
  peer that needs an analytics instance finds it in VmsCfg's node registry (`analytics_id`, the
  sixth part of `MEDIA_SERVER_PAIRS`). The shared `ta_analytics` database on the core still keeps
  identity, event sessions, search, the delivery journal and the detection rows; rows and delivery
  journal records carry `server_id` (the node that wrote them and owns the crop file), and cleanup
  is scoped to the owner. A camera moves between nodes by moving its watch; old rows and crops
  stay on the node that wrote them, and are read through that row's `server_id`. The archive search
  probe that re-embeds a crop can only read the local node's disk: with `store_embeddings` on, the
  probe is served from the shared database and works regardless of the node; without stored vectors,
  an `ArchiveTrackProbe` for a detection written before a camera move cannot find the old crop.
  The worker stream is thinned by contract: `DetectionEvent.embedding` is sent only on the frame
  it was freshly recomputed (`embedding_is_fresh`), and `crop_jpeg` only on `event_candidate`
  frames (the first frame of each `(kind, track_id)` — with `embedding_slot` separating unassociated
  plates with `track_id` 0 — and then at most once per `WatchRequest.event_interval_sec`, the
  same window as `ANALYTICS_DEBOUNCE_SECONDS`). `VmsAnalytics`
  keeps the last fresh vector per track, kind and `embedding_slot` for live probes and for events
  persisted on later frames.
  Windows nodes run `VmsAnalytics` in ONVIF-only mode (no worker build there).
- `VmsCfg`, `VmsUtils`, `VmsLogger` — `VmsCfg` and `VmsUtils` are replicable (their once-only work
  lives in `VmsSingleton`); `VmsLogger` is sharded by node, because it reads node-local files.
- `VmsMap` — the map's tree, states, events, rights and files, and the only owner of `ta_map`; also
  the adapter that turns camera configuration, retention episodes and source outages into nodes,
  states and journal events, and the `Watch` stream the web turns into SSE. **Replicable**: all its
  state is in the database, files included, and an alarm update recomputes the affected path's
  counters in its own transaction, so two replicas cannot each hold half the truth the way an
  in-memory aggregator would. It runs on the core, like `VmsCfg`.
- `roitrc` (the ROI re-compression service; the `ta_roienc` library it links lives in its own repository) — **sharded by node**, and this one is a correctness requirement
  rather than a capacity choice. It is handed absolute paths to clips on the node's own disk, so an
  instance elsewhere either finds nothing there or finds a *different* node's file at the same path
  and overwrites it. Which instance a node talks to therefore comes from that node's entry in
  VmsCfg's node registry (`roi_id`; the fifth part of a `MEDIA_SERVER_PAIRS` entry), resolved through VmsCfg — never from a global env
  var, which cannot express "the one next to me". A node that names none simply does not
  re-compress.

## Distributed layout: a core and nodes

A deployment is one **core** and any number of **nodes**, and one machine may be both.
- The core holds the shared infrastructure and everything system-wide: PostgreSQL (with the shared
  `ta_cfg`, `ta_state`, `ta_analytics`, ... databases and the archive database `ta_fs` of the core's
  own node), RabbitMQ, Dapr placement, Keycloak, `VmsCfg`, `VmsUtils` and the singletons.
- A node holds what is pinned to its own disk and subnet: its `vms`↔`vmsfs` pair, `vmsonvif`,
  `vmsonvif-actors`, `vmslogger`, `vmsanalytics` (with its analytics worker on Linux), each with app
  ids and an `OWN_SERVER_ID` of its own and an entry in VmsCfg's node registry. A node may run
  Linux (compose) or Windows (the installer). It also runs its own local PostgreSQL on the loopback
  for its `ta_fs` archive database (`POSTGRES_FS_*`, created by `node-db-init` on Linux and by
  `TaVmsHost` on Windows): a node's archive metadata survives the failure of the core and of other
  machines. `VmsFs`'s background work owns all rows in its node's `ta_fs`; cameras that moved away
  keep their old archive on the old node, which continues to retain and clean it. Fan-out listings
  in `web_srv` merge the node databases with a deterministic order (key, `fs_id`, id), a global
  limit and a composite cursor; placement history and routing old archive to a previous node are a
  later step.
- **Every machine runs a `web_srv`** (`web-vms-<node>` on a node): an operator opens any of them and
  sees the whole deployment as one system, logged in at the core's Keycloak, which therefore
  listens on the core's address. Realm users are managed from any machine's web under
  Admin → System → Users.
- **MediaMTX runs on the core, and on a node unless it was joined without one** (`--no-mediamtx`,
  the installer's `NodeMediaMtx=0`). Which one a camera publishes to is configuration: a MediaMTX
  row in VmsCfg pinned to a node (`server_id`) or shared, and VmsCfg gives a camera its own node's
  first, so that its live video stays on that machine. Every MediaMTX of a deployment uses the
  core's accounts. Its API and WHEP listen on the machine's address, where VmsUtils and every web
  reach them.
- A standalone install — the Windows installer by default, `../ta_install` compose — is a core and
  a node on one machine, with fixed app ids.
- Over several machines, each is a core or a node, on Linux or Windows in any mix: on Linux
  `../ta_install/docker-compose.distributed.yml` through `scripts/distributed.sh core|join`,
  on Windows the installer with `Role=core|node` (`TAVMS_ROLE`), which runs
  `TaVmsHost core|join`. Both lay out the same files and read the same node package, so a
  core of either kind takes nodes of either.

Nothing may tie a service to "everything is on this machine": addresses and ports come only from
env, and the only place that fixes app ids and `OWN_SERVER_ID` for one machine is
`../ta_install/windows/config/services.json`, per role (and, on Linux,
`../ta_install/docker-compose.distributed.yml`); a node's app ids carry its name. Between
machines, sidecars cannot use the sqlite resolver (see "Infrastructure of its own" below); they use
HashiCorp Consul, and talk over mutual TLS with certificates from Dapr Sentry on the core, which
signs one only against a token for that app id (`../ta_install/scripts/distributed.sh`,
`../ta_install/windows/TaVmsHost/Distributed.cs`). A node takes from its core only the credentials
and ports of its PostgreSQL, RabbitMQ, MediaMTX and Keycloak and the WHEP session key (`core.env`
in the package), never the core's whole environment: a Windows core's holds Windows paths. The
node's own `POSTGRES_FS_DB` is not in the package. Dapr's
other resolvers do not fit: `mdns` has no settings at all, so two installations on one LAN share
every app id, and `nameformat` returns a host name without a port, while on Windows every sidecar
has a port of its own. Consul and Sentry exist only in a deployment over several machines; one
machine runs neither.

A node's services find their partners through its entry in VmsCfg's node registry, which they read
from VmsCfg (`ListMediaServers`) — never from a deployment-wide app id variable, which on a node
would name the core's service.

**The node registry is VmsCfg's table, and joining is a request to the core's web.** A machine that
is to become a node asks `POST /api/deployment/join` for its package (`node-<name>.tar.gz`): VmsCfg
registers it and signs its Sentry tokens with the core's key (`TAVMS_DISTRIBUTED_DIR`). The core
learns the node there and then; nothing restarts. Joining has two stages. While the deployment is
being set up, enrollment is open and any machine that reaches the core's web gets in; once the
administrator closes it (Administration → Deployment), a new node needs an administrator's user name
and password, checked at Keycloak. A new package for a node already there (installed over, or at a
new address it then moves to) needs them even while enrollment is open: an added node shows in the
list, but a second package would let anyone become one unseen. Without Keycloak the join endpoint
takes nobody for an administrator. Enrollment starts open only on a new database; one VmsCfg ran on
before the switch existed starts closed. The administrator removes a node there as well; removal
does not yet revoke its tokens. `MEDIA_SERVER_PAIRS`
names only what this machine's own configuration fixes — the core's own node, and nodes joined with
a package before the registry existed — and VmsCfg writes those rows at every start, marked
configured: they cannot be removed in the web, since they would be back on the next start.

**The registry belongs to a tenant, not to a cluster.** In Kubernetes several companies may share a
cluster (`../multitenant_admin`: a tenant is a Keycloak realm, its databases and a namespace), each
with VmsCfg and webs of its own, so each has its own nodes, its own enrollment switch and its own
signing key — a Secret of its namespace there, a directory on a machine. multitenant_admin manages
who the users are; whether one of them may add servers is the realm's `admin` role, which is what
closed enrollment checks. Do not move the registry into multitenant_admin: it has no database and no
Dapr of its own, and a second copy of the nodes would have to be kept in step with this one. For
the same reason the package names each of the core's services by its own address (`POSTGRES_HOST`,
`RABBITMQ_HOST`, `VMS_MTX_HOST`, `KEYCLOAK_URL` in `core.env`) instead of leaving them to
`CORE_ADDRESS`: behind a cluster they are different addresses, and on a machine they are all the
core's.

**An app listens on the loopback only** (`ListenLocalhost`, `127.0.0.1` in `vms`): its own sidecar
is its one client, and it always runs beside it — the same host on Windows, and in a manifest
Compose contour one isolated netns shared by every app, sidecar, placement, Keycloak and MediaMTX
of the slot (`network_mode: service:netns-<slot>`, held by a stable small container). The legacy
dev/distributed compose files still run each sidecar in its app's namespace
(`network_mode: service:<app>`). The one exception is `web_srv`, the browser's way in. The
sidecar's own API is its app's alone in the same way (`-dapr-listen-addresses 127.0.0.1` in both
compose files and from TaVmsHost; daprd listens on every address otherwise, and that API invokes
any service and reads and writes the state store without asking who calls); the internal gRPC
listener is also loopback-only in a manifest Compose contour. What crosses machines is the
sidecar's internal gRPC port, never an app port or the API, so do not open either to the network
to make a call between machines work.

**App-facing sidecar ports are one fixed table, below both dynamic ranges.** `-dapr-grpc-port` is
19031–19046, one number per app, and the same numbers appear in `dotnet/dapr.yaml`,
`windows/config/services.json` and `docker-compose.distributed.yml`. The legacy single-machine
compose runs each sidecar in its app's netns, so all of them share 19001 (internal gRPC 19002 in
the same way); a manifest-rendered contour gives every sidecar its own planned ports inside the
contour's one shared netns.
These are below the default Linux ephemeral port range (32768–60999) and the default Windows
dynamic TCP port range (49152–65535), so an ordinarily allocated outgoing socket of the app, which
shares the netns or the localhost, does not pick one of them as its local source port. A binding
that names the port explicitly can still collide; the ranges are administrator-configurable and
the values above are the defaults. In distributed deployments, only the internal gRPC ports
(19011–19031) are opened in the firewall; app-facing gRPC ports remain loopback-only. A new
service takes the next number from the table, in all three files. Core and node use the same
numbers because each machine runs one instance of each corresponding service: the core runs its
node services under standalone app ids, and further nodes run theirs under node-specific ids on
separate machines.

**Naming rule:** a service that cannot be replicated carries `Singleton` in its project name and Dapr
app-id. A reader must be able to tell the scaling class from the name alone, without reading
`Program.cs` to discover a background job hiding inside.

## Integration instances on a machine

An administrator defines an integration instance in **Administration → Integrations**: identity
(`app_id`), display name, configuration and `desired_state`, plus a **placement** naming one
deployment node (`vms` for a standalone installation or a core, `vms-<name>` for a node). The web
writes the definition to VmsCfg and nothing else happens: `web_srv` is replicable and unprivileged,
and it never starts a process. Deployment applies the definitions on the machine they name.

- **A Node reads a protected local export of its verified assignment** written by its local
  `VmsCfg` at `<TAVMS_DATA_DIR>/node-config/process-assignment.json` (directory `0700`, file
  `0600` on Unix, written atomically). It carries only `formatVersion`, `serverId`, the applied
  `generation` and `sha256`, and the `integrationId`/`appId`/`desiredState` of
  `managed_by = defined` instances placed on the node. An unprovisioned or corrupt Node has no
  export (inspection removes it), so the installer refuses rather than applying an older or empty
  slice. The installer validates the file strictly (regular owner-only file, the exact schema
  without extra fields, this node's `serverId`, valid ids) and maps the integration id to
  image/exe/protocol/port variable **only** through its local adapter registry — no path, command
  or image is ever taken from the snapshot. The web never starts or confirms a process; only the
  installer's `instances apply` changes processes. A legacy Node without a rendered profile and
  without an export still reads the definitions through its local web until plan 47i.
- **Linux**: `../ta_install/scripts/instances.sh apply`, or `scripts/distributed.sh instances apply`
  on a core or node. On a Node it reads the verified export (no web, administrator token or
  Keycloak; `--assignment-file` names it explicitly, otherwise `TAVMS_DATA_DIR` or `data/` is
  used). On standalone/core, or a legacy node without an export, it reads `managed_by = defined`
  definitions placed on this node from the local web (an administrator's token,
  `TAVMS_INSTANCES_USER`/`TAVMS_INSTANCES_PASSWORD` or asked for). It renders
  `data/instances/docker-compose.instances.yml`, and runs it merged with the installation's own
  compose file in the same project, with `--remove-orphans` so a stopped or re-placed definition
  goes away. One adapter service and one daprd per running instance.
- **Windows**: `TaVmsHost instances apply`. A Node reads the same protected export
  (`data\node-config\process-assignment.json` or `--assignment-file`) without asking the web or
  Keycloak; a legacy Node without an export and core/standalone keep the local-web path. It writes
  `data/instances/services.instances.json` (app id, exe, ports, env), which `TaVmsHost run` merges
  with `config/services.json` at every start, plus the sidecar configurations and tokens; in v1 it
  then restarts the service.
- **Ports** are deterministic and persisted (`data/instances/ports.json`): a block of five from 5200
  up per app id, below the Linux ephemeral and Windows dynamic ranges. A later apply keeps an
  instance's block; a removed one leaves its block reserved.
- **The adapter is named by `../ta_install/init_files/instances/adapters.json`**: image, exe,
  protocol and the environment variable that carries the app port (adapters read their own
  environment; the SDK never does). An integration without an entry cannot be applied anywhere.
- **One `bacnet` instance per machine.** The adapter holds one local BACnet/IP context and a fixed
  UDP port; `apply` refuses a second running definition on one deployment node and names both app
  ids, before changing any process. The host registry also reserves that fixed UDP port per owner
  (`reserve-instance-ports --udp-ports`), so two deployments on one host cannot both claim it.
- **Every check runs before any process changes**: the adapter registry, the bacnet rule, the
  protected export of a Node, and in a deployment over several machines the Sentry tokens. In the
  legacy local-web path VmsCfg signs a token for an instance's app id on request (`IssueAppToken`,
  asked through the local web by deployment) — no node package was made for an app id that did not
  exist when the machine joined. A Node importing its verified assignment never calls the web; a
  missing pre-provisioned sidecar token is refused instead.
- **No live reload.** A configuration change takes effect at the next `apply`; the UI says so.
- **In dev**, `scripts/dev-up.sh --instances` (`scripts/dev-instances.py`) applies the same
  definitions by starting `dotnet <Adapter>.dll` and a `daprd` beside it, through the same port
  allocation; it exists for the "create an instance, apply, it works" check without Docker.
  `TAVMS_DEV_SLOT` separates parallel dev slots of one checkout: the slot name is validated, it
  owns its pid directory, its `ports.json` and its registry owner, and every pid file is checked
  for the slot and checkout before a process is signalled. `dev-instances.py` uses the shared
  host registry or an explicit isolated one (`TAVMS_REGISTRY_DIR`, or `TAVMS_DEV_ISOLATED=1`);
  it never falls back silently. Without a slot the previous F5 paths stay unchanged.

## Infrastructure of its own

ta_vms joins no other project's docker network and keeps no data in another project's container.
The dev compose and `../ta_install` compose each run in compose's own default network; the Windows
installer has no Docker at all.

- **The state store is its own PostgreSQL** (database `POSTGRES_STATE_DB`, component
  `init_files/dapr_components/statestore.yaml`), **the pub/sub its own `rabbitmq`**
  (`init_files/dapr_components/orderpubsub.yaml`; the component name `orderpubsub` is historical).
  Another project's `redis` belongs in neither: it is declared without a volume, and when databases
  are stamped out per tenant, a shared Redis with `keyPrefix: "name"` would give every tenant the
  same `cam-perm-version` key. Separately about Redis: two different containers with the same alias
  `redis` in one network make Docker answer DNS queries with a random round-robin between them
  (verified empirically) — so keeping our own Redis beside another one was impossible, and that is
  one of the reasons the broker became RabbitMQ (the second: Redis does not install natively on
  Windows, and the standalone installer needs it there).
- **App ids resolve over mDNS in Docker**; the single-machine Windows install uses Dapr's `sqlite`
  resolver with `DAPR_HOST_IP=127.0.0.1` instead, because mDNS announced the sidecars on the
  machine's LAN address — calls broke when that address changed or went away, and two installs on
  one LAN mixed their identical app ids.

## Installation manifest, host slots and isolation foundations (plan 47a, in progress)

A platform-neutral tool `tools/TaVms.Install` in `../ta_install` (`ta-install`) owns the
installation manifest v1 and the host registry that plan 47a builds the multi-instance layout on.
It is shared with `TaVmsHost`; the Linux shell scripts and the dev instance scripts call the same
CLI so no second port/name allocator exists.

- The manifest is strict JSON v1: unknown versions/fields and duplicate keys are refused. An empty
  `installationId` is derived from the short host name plus the first free number; a manual value
  is validated as written and a host rename does not change the stored one. `standalone` expands
  to `site` + `node`; `core` is refused until 47j and an old `core` is only imported explicitly
  with `import-legacy` as Site + Node.
- The host registry (`registry.json`, protected by an OS file lock and atomic replacement) owns
  the short `ta<N>` slot and every reserved name, port, path, database and vhost. Ports are
  allocated as deterministic blocks inside 21000..31999, outside the default Linux/Windows
  dynamic ranges; media ports (including UDP RTP/RTCP/ICE) are reserved only when the manifest
  enables MediaMTX.
- `apply` reserves under the lock, materializes secrets (owner-only files, generated once and
  kept on repeat), per-service env files, Dapr components and the sqlite resolver, and commits
  the active manifest atomically through a journal. The journal records the canonical absolute
  root and each operation holds an inter-process operation lock to completion; a second apply
  to the same root waits on a root lock so an auto-named repeat reuses the first installation.
  `recover` touches only operations bound to its own root and only when the operation lock is
  free (a crashed apply), re-verifies the root, owner and `Preparing` state under the registry
  lock before deleting or committing, finishes an operation whose marker carries its id, and
  leaves live applies, committed slots and their secrets alone; an `Aborted` operation is never
  treated as `Preparing`. PostgreSQL roles are least-privilege and RabbitMQ users are confined
  to their contour vhost.
- A saved manifest goes through the same declaration validation as a supplied one on every CLI
  entry (`validate`, `plan`, `apply`, `render`): `core` is refused until 47j, and reservations
  may not be shared by two instances of one installation — slot, port, database, database role,
  path, vhost and name conflicts name the owning instance. Only installation-scoped
  infrastructure resources and the preserved pre-47a legacy tree may be shared. Saved ports are
  checked against the new host's OS port policy and, with `--check-host-ports`, its live bind:
  a busy saved port refuses with its holder unless the listener is provably this installation's
  own process (`TAVMS_INSTALLATION_ID` and `TAVMS_INSTANCE_KEY` in its environment, or its
  working directory under the instance root); names are never recalculated on conflict.
- Dapr API and app tokens are generated per sidecar/app. `DAPR_API_TOKEN` protects the sidecar
  API; `APP_API_TOKEN` makes the sidecar send `dapr-api-token` to the app and the .NET/C++
  services validate it when the variable is set. Unset, the checks are no-ops so the existing
  dev/standalone run keeps working.
- Streaming gRPC calls through a Dapr sidecar need `dapr-stream: true` metadata together with
  `dapr-app-id` (Dapr 1.18 requirement). .NET services create invokers only through
  `VmsLog.DaprInvocation.CreateInvoker`, whose wrapper adds exactly one `dapr-stream: true` to
  streaming calls and leaves unary calls and caller metadata untouched; `CreateInvocationInvoker`
  itself adds only `dapr-app-id` and the API token.
- `ta-install render <manifest> --platform compose|systemd|kubernetes|windows` turns the same plan
  into platform artifacts without a cluster or a running installation. Without a registered
  installation it is a clean dry run (plans against a snapshot, writes no files or registry);
  `--apply` writes only for an unambiguously identified active manifest under the registry lock
  or creates the installation through the same `apply` first, and verifies every target path is
  reserved to that installation before replacing files. Compose gets one project,
  one isolated netns shared by every container of the slot, bind-mounted directories and
  per-service env per slot plus a separate installation project for PostgreSQL/RabbitMQ; systemd
  gets per-slot units under distinct system users, a slot `db-prepare` oneshot running
  `scripts/prepare-databases.sh` with the manifest's complete per-database blocks before apps, and
  an nftables rule that restricts the slot's loopback ports to its UID; Kubernetes gets a namespace
  per slot with default-deny NetworkPolicy, per-service Secrets, PVCs, Services and Dapr component
  CRs (the Keycloak realm is mounted from its Secret, not a ConfigMap; RabbitMQ's administrator
  config with `default_user`/`default_pass` is a Secret mounted at
  `/etc/rabbitmq/conf.d/20-config.conf`; empty allowed env values are explicit quoted `""`; every
  container uses `imagePullPolicy: IfNotPresent` so locally loaded images are not pulled from a
  registry; the Dapr control-plane policy allows both Service and post-DNAT target ports), validated
  without an API server across the whole resource graph — type, namespace, name and key of every
  Secret/ConfigMap reference, PVC claim, volume mount and `subPath`, Dapr token secret and app-id
  Service, Service selector and target port, cluster-local DNS Service/port reference and
  NetworkPolicy selector. This is the managed-pod mode of 47c:40–44 (API Secrets/PVCs, Dapr
  control plane required; it is not a cold autonomous start) and was run live in minikube with
  Calico by `scripts/tests/installation-kubernetes-live-test.sh`;
  Windows gets `instance.json` facts and
  per-installation PostgreSQL/RabbitMQ settings (Erlang node name, distribution/EPMD ports,
  cookie). Placement is planned only for a contour that hosts ONVIF actors: a node, never a Site.
- Integration instance port blocks reserve both TCP and UDP OS exclusions; a fixed BACnet/IP
  local UDP port (`0xBAC1`, 47809) is reserved per app in the same host registry via
  `reserve-instance-ports --udp-ports <app>:<port>`, so two deployments on one host cannot both
  claim the UDP bind.
- A manifest may declare host `requirements` — `freeDiskBytes`, `executables` (a PATH command
  or a path under the root) and `hardware` (`dri`/`vaapi`/`qsv`, `nvidia`/`nvenc`, `gpu`,
  `media-foundation` or a device path). `plan`, `apply` and `render` run the manifest
  requirements and root writability before any side effect; `ta-install preflight` (and
  `render --check-host`) additionally verifies the platform's required binaries — the systemd
  services and infrastructure under the install prefix, or `docker` for compose. All failures
  are reported together with their owner (installation, service or infrastructure).
- The Windows slot path (`TaVmsHost --root --installation --slot` and the installer's
  `Slot`/`InstallationId`/`Root` properties) stages a version directory per slot, gives each slot
  its own SCM service, named pipe, firewall group, per-slot registry key and WFP loopback
  isolation keyed by the service SID, and creates installation-scoped PostgreSQL/RabbitMQ services.
  A second slot refuses to start when the elevated installer has not recorded the WFP isolation
  proof. The shared MSI package is installed once; slot updates switch only one slot's service and
  roll back on failure, and legacy uninstall refuses while slot services exist.
- `TaVmsHost` in slot mode verifies each slot database through its own owner role and imports each
  site slot's Keycloak realm from its own generated realm file.
- A Node's optional `roitrc` and `analytics-worker` processes are enabled only by the manifest's
  `tasks` declaration (`"analytics"`, `"roi"` — the 47f assignment fixture). A Node without tasks
  runs neither process nor its sidecar/unit/target: no app id, port (`analytics-worker.rtsp`
  included), token or `MEDIA_SERVER_PAIRS` ROI target is emitted and
  `DAPR_ANALYTICS_WORKER_APP_IDS` is empty. When enabled, one plan gives the suffixed app ids and
  ports, loopback binds (`ANALYTICS_GRPC_BIND`, `ANALYTICS_RTSP_BIND`,
  `ANALYTICS_ADVERTISE_HOST`, `GRPC_ROI_BIND`), the worker model path (`/models` for containers,
  `<install-prefix>/video_a/models` for systemd) and `ROI_ALLOWED_ROOTS` confined to that slot's
  storage; the tasks are supported on compose and systemd and refused on windows and kubernetes
  before any side effect. The `video_a` worker binds its gRPC server to loopback by default
  (`ANALYTICS_GRPC_BIND`), takes the RTSP push bind from `ANALYTICS_RTSP_BIND` (legacy default
  `0.0.0.0`, manifest loopback) and validates the Dapr sidecar's `dapr-api-token` against
  `APP_API_TOKEN` on every gRPC callback when set.
- Shareable defaults from `--base-env` are kept as an owner-only snapshot under
  `installations/<id>/base.env` (credentials filtered out), so a later apply or render without
  `--base-env` — in particular `apply --provision` after a render with `--base-env` — reuses the
  same effective settings instead of rewriting service env files with missing values. Each
  process's required environment (ports, database block, Dapr app ids, tokens, Keycloak and
  worker/ROI parameters) is validated before a render/apply switches service env files or
  platform artifacts; missing keys fail naming the instance, service and keys.
- Native systemd install scripts grant each slot and infrastructure user execute-only traversal
  on the closed ancestor chain (a named execute-only POSIX ACL entry, `setfacl`, with an
  execute-only fallback where ACL tooling is absent) without opening or listing the installation
  root; the slot user owns only its own tree. A repeated `apply`/`render` keeps existing directory
  modes and POSIX ACLs (only new directories get the default private mode, unchanged files are not
  rewritten, overwritten files keep their mode). The install prefix must carry real PostgreSQL,
  RabbitMQ/Erlang, Dapr, MediaMTX, Keycloak/JRE (Keycloak built once with `kc.sh build` for the
  `start --optimized` unit), the service executables and `ta-install`. A Site slot's scheduled
  backup runs in a dedicated
  `tavms-<slot>-backup` user/oneshot unit triggered by a spool path unit: VmsSingleton only
  dispatches a request through the group-writable spool, the task user owns the secrets
  directory read-only and reads the manifest/config via minimal ACL/group rights (the install
  script grants the backup user traverse on `instances/` and explicit `rX` on its config and
  components, including the installation's infrastructure config; the task never lists
  `installations/`), and its unit rejects private `/tmp`-like targets so only a persistent
  destination is accepted (see [site-backup.md](site-backup.md)). PostgreSQL and RabbitMQ units run installed copies
  under `/etc/treealarm/` (`postgres-init-<id>.sh`, `rabbitmq-init-<id>.sh`), and the broker
  bootstrap builds its runtime config from the secret-free rendered `rabbitmq.conf` plus the
  prepared owner-only `rabbitmq-admin.env` (`default_user`/`default_pass`/`default_permissions`
  from RabbitMQ's config schema), so the administrator exists before provisioning.

The current standalone/core launches in `../ta_install` are not switched to manifest apply yet;
that cutover is plan 47i.

### Limits, maintenance, runtime audit and legacy boundary (plan 47a follow-up)

- **Explicit infrastructure limits.** One installation PostgreSQL runs with
  `max_connections=200`; every provisioned database role is `LOGIN NOSUPERUSER NOCREATEDB
  NOCREATEROLE CONNECTION LIMIT 40`. Each installation RabbitMQ user is capped at
  `max-connections=40`, `max-channels=100` through the management user-limits API, and the broker
  config sets `vm_memory_high_watermark.relative = 0.4` and `disk_free_limit.absolute = 1GB`.
  The broker's Erlang distribution listener is pinned to the planned `erlang-distribution` port on
  `127.0.0.1` via `distribution.listener.port_range.min/max/interface` in the rendered RabbitMQ
  configuration (Compose, systemd and Windows) and the installation's EPMD port through
  `ERL_EPMD_PORT`, so no random inter-node port leaks outside the plan.
- **Ordered SQLite resolver start.** The native systemd slot renders a one-shot
  `tavms-<slot>-dapr-resolver` unit before the app sidecars: it starts a short-lived `daprd` and
  waits until the shared SQLite name resolver has initialized, then the sidecars depend on it
  (`Requires=`/`After=`). Compose/Windows launch sidecars one by one as before; a fresh-resolver
  concurrent start no longer produces `SQLITE_BUSY`. The Compose resilience test also covers a
  fresh concurrent start, shutting one sidecar down through `/v1.0/shutdown` (a restart gets a new
  PID), loss of the contour netns owner (the published entry breaks) and group recreation with
  `docker compose up -d --force-recreate` without losing data.
- **Systemd placement, firewall and installed entry points.** Every slot's placement uses a planned
  `placement.raft` port and starts with `--initial-cluster dapr-placement-0=127.0.0.1:<raft>`;
  placement's healthz/metrics bind the wildcard despite their listen-address flags, so the slot's
  nftables `input` chain drops non-loopback traffic to every internal TCP port. The systemd
  `web-vms` unit sets `ASPNETCORE_WEBROOT=<prefix>/dotnet/web_srv.Server/wwwroot` because its
  working directory is the slot root (otherwise the SPA 404s), Keycloak's realm import runs with
  `kc.sh import --optimized --file` (the prefix is read-only under `ProtectSystem=strict`; the
  installed Keycloak must have been built with `kc.sh build` including `KC_DB=postgres`), and slot
  install scripts restart their target on reinstall so a repaired render actually takes effect.
- **Repair-safe systemd render and install.** Re-running `infrastructure/systemd/install.sh`
  (`chmod 0700 infrastructure/config`) no longer locks the Site backup task out: it re-grants the
  backup users' `rX` entry after the chmod, as the slot installer does. Repeated `render --apply`
  no longer writes the placeholder realm template over the deployed
  `instances/<slot>/config/keycloak-realm.json`; the real realm with the generated administrator
  secret is written only when its content changes, preserving the file's owner and mode. Covered by
  `PlatformRenderTests`/`installation-systemd-test.sh` and verified on the systemd VM (scheduled
  backup succeeded after a repair run; repeated render kept the realm inode/owner/secret).
- **Linux slot stop/uninstall.** `ta-install slot stop|uninstall --platform compose|systemd`
  verifies the active manifest, the installation registration and slot/path/name reservations and
  the rendered platform entry (`instances/<slot>/compose.yml` or
  `instances/<slot>/systemd/<prefix>.target`) before any action; a swapped `(installation, slot)`
  pair, missing render or inactive installation is refused with nothing called. Compose stop/down
  runs `docker compose -p <project> -f <file> stop|down --remove-orphans` for that slot's project
  only. Systemd stops the slot target and its firewall unit, disables the target, deletes only
  that prefix's installed `/etc/systemd/system/<prefix>.target`,
  `<prefix>-*.service|path`, its wants links and `/etc/treealarm/ta-install-backup-<slot>`, and
  reloads systemd; the firewall unit carries no `PartOf=` so it is stopped explicitly to remove its
  nftables table. Uninstall keeps the slot's data, media storage, logs, secrets, config, rendered
  files, databases, vhosts, active manifest and all host reservations; shared installation
  infrastructure is never stopped. A later `render --apply` and `install.sh` reinstalls a removed
  slot.
- **Runtime audit from one manifest input.** The systemd stand's `131` planned ports, `88`
  installation processes, database roles/databases, RabbitMQ vhosts/users/permissions/limits and
  file ownership were compared against the plan: `123` planned listeners were bound; the eight
  remaining are the two `vmssingleton.link*` ports per slot (link is not configured without
  `VMS_LINK_*`) and `vmsonvif.app` on the two Node slots (VmsCfg's imported node rows stay
  `active=false` until 47h enrolment, so `VmsOnvif` refuses to open its port while the actor host
  and the rest of the node run). All slot processes run as their planned OS users, each slot has
  its own SQLite resolver and placement runs only on nodes, all roles carry the connection limit,
  and all slot data/logs/secrets have the planned owners. The web port is the only public bind by
  design; placement wildcard binds are covered by the nftables input rules. Two installations on
  one host were audited in one run on the same systemd stand (`pc-1` Site `ta1` + Nodes
  `ta2`/`ta3`, `pc-2` Site `ta4`): 41 checks passed — 164/174 planned listeners bound (10 expected
  unbound: link ports without `VMS_LINK_*` and `vmsonvif.app` on inactive pre-47h node rows), 61
  running units under their own slot users, disjoint OS users/ports/databases/roles/vhosts/
  RabbitMQ users, cross-installation database-role, broker-administrator and Site-secret access
  refused, the same state key holding different values in each sidecar, foreign/missing/wrong
  Dapr API tokens refused with 401, and the same topic published through each sidecar's own
  broker; the Compose stand (`installation-compose-test.sh`,
  `installation-node-slots-dapr-test.sh`) covers two installations and three Node slots as well.
- **Legacy boundary and slot resource ownership.** The pre-47a layout is deliberately NOT replaced
  until 47i. A legacy joined node keeps its archive database in its own local PostgreSQL described
  by `node.env`'s `POSTGRES_FS_HOST/PORT/USER/PASSWORD/DB` block (the volume is
  `data/postgres` for the node's `ta_fs`; `site.env` holds the core's `POSTGRES_*`/`POSTGRES_FS_*`
  on Windows). `ta-install import-legacy` maps that node block into the manifest (its infrastructure
  postgres port comes from `POSTGRES_FS_PORT`, the `ta_fs` database and `fs` role are preserved, the
  secret reference names the file that actually holds `POSTGRES_FS_PASSWORD` and the imported node
  env keeps `POSTGRES_FS_HOST/PORT`), is dry-run only and refuses to apply the legacy layout in
  place (`InstallationManifestTests.Legacy_node_import_preserves_its_own_ta_fs_block_and_local_postgres_port`).
  A named old Node lists base pair names (`vms:vmsfs:...`) while its `services.json` app ids carry
  the node suffix; the importer now applies that suffix to the pair and `serverId` so all node
  apps and ports are preserved. A dry-run legacy plan keeps the old saved ports even when they
  fall in the host's ephemeral exclusion range (old Linux trees used `50051` for `vms` gRPC),
  while any live legacy apply stays refused until 47i. The old `node.env`/`site.env`, volume
  names and runtime names stay unchanged until 47i. A copy of the real old node snapshot with
  `node.env` and a real PostgreSQL `data/postgres` volume (`ta_fs`) and a copy of the old core/Site
  `site.env` tree were imported and planned dry-run: every old file kept its SHA-256, no secret
  entered the manifest or plan, `POSTGRES_FS_*`/database role/volume paths were preserved and the
  copied volumes still served their marker rows afterwards.
- **Ownership from reservation to use.** The host registry owns the slot name `ta<N>`, port block
  (including UDP), paths, database names, database roles, broker vhost/user, Keycloak realm/client
  and names (`composeProject`, `systemdPrefix`, `osUser`, `windowsService`,
  `firewallGroup`, `registryKey`, `controlPipe`). The installation (installation id) owns one
  PostgreSQL/RabbitMQ pair, its process users, data directories, ports, admin secrets and Erlang
  cookie; a slot never starts, stops or updates it. Each slot instance owns
  `instances/<slot>` (data, media_storage, exports, logs, staging, config, dapr components and
  SQLite resolver, secrets), OS user `tavms-<slot>` plus `tavms-<slot>-backup` on a Site, its Dapr
  app ids and API/app tokens, its databases/roles and vhost/broker user, its Keycloak realm/client
  and realm-admin secret, its MediaMTX accounts and media ports when enabled, its systemd unit
  prefix/target or Compose project/network, its nftables table, and (Site) the backup spool,
  verified target and recovery key. `apply` reserves all of it, `render` materializes
  secrets/env/components, `apply --provision` creates the database roles/databases and broker
  user/vhost/permissions/limits, `install.sh` installs units/ACL/firewall, and then the slot's
  sidecars and apps connect using only those values.

## Site profile: composition, identity and empty store (plan 47b)

A manifest `site` instance is the store's authority and runs only `web_srv.Server`, Keycloak,
`VmsCfg` with its registry, `VmsMap`, `VmsUtils`, `VmsSingleton`, `VmsPtzTrackingSingleton` and
its own `VmsLogger`; a Site-only machine runs no `vms`, `VmsFs`, ONVIF, `roitrc`, analytics worker
or node MediaMTX. Each `VmsLogger` reads only its own instance's log directory. Until 47f brings
the archive analytics mode, the analytics consumers are explicitly disabled for the `site` role
instead of looking for analytics on a "first node" or following a test pair's `analytics_id`:
`VmsMap` does not subscribe to `analytics-event`, `VmsPtzTrackingSingleton` discovers no
instances and rejects target selection, `web_srv.Server` reports analytics APIs and live streams
as unavailable with the reason (ordinary PTZ and node routing stay intact), and
`VmsSingleton`'s device purge treats analytics history as unavailable unless no active or
historical node ever named an analytics instance. `VmsAnalytics` itself does not run on Site.

The Site identity is `site_id`, generated once by migration 0013 in `ta_cfg.deployment` and never
derived from the map tree, `CORE_ADDRESS` or `TAVMS_DISTRIBUTED_DIR`. The `deployment` row keeps
`enrollment_open` closed for a new Site; the legacy enrollment switch, node packages and Sentry
app-token issuance are refused for the new `site`/`node` profiles (plan 47h replaces them).

A new Site owns its node registry in the database: `MEDIA_SERVER_PAIRS` may be explicitly empty
(`""`), and when non-empty it is imported **once** as inactive rows (`active = false`, registered
without admission) rather than re-seeded at every start. The import commits its
`deployment.pairs_imported` marker with the rows through EF Core in the migrator's locked
transaction — also when the environment is empty — so an ordinary restart, a restore of a Site
backup or a later change of `MEDIA_SERVER_PAIRS` never turns into an import. Only active rows
(`ListMediaServers`, camera/device assignment checks, integration placements, the ONVIF builtin
projection and its device backfill) serve routing; a builtin ONVIF row of a node that became
inactive stops and loses its placement while keeping historical device assignments, and a camera
cannot be saved against an unknown or inactive node. `ListNodes` carries each row's
`analytics_id` (active or historical) so a purge can tell "never configured" from an unavailable
owner. At startup an empty Site creates no fictitious node, storage or MediaMTX row, and the demo
requiring `OWN_SERVER_ID` is disabled.

`web_srv.Server` distinguishes a successful `ListMediaServers` with zero rows (a valid empty store:
login, administration, map, empty lists and the connection hint stay available) from an
unreachable VmsCfg (explicit 503 readiness, never an empty successful configuration). A registry
refresh carries a bounded budget (gRPC deadline plus linked token); the background loop keeps
retrying until the host stops, and a hung or failed refresh after a success reports the gateway
not ready while keeping the last map for the error detail. A state store failure reports node
status as `unknown`, never `offline`. A fan-out returns failures and cooldown-skipped FS sources
alongside results; retention events mark an incomplete page and carry the unavailable sources
permitted for the caller plus the original retry boundary, so missing rows are not treated as
covered by the cursor. Node heartbeat status defaults to `unknown` until 47g adds one;
`DeploymentPanel` keeps the deployment, node and backup reads separate — loading, failure, zero
active nodes (while registered inactive rows stay listed) and active nodes are distinct, and
freshness is shown as unknown rather than repeating the status; it shows the store id, roles, node
state/freshness, the empty-store hint and the Site backup settings, and hides legacy join controls
for new profiles. The backup settings live in their own panel with the save action and refusal
beside the form; the panel distinguishes executor states (`unsupported`, `not_configured`,
`ready`, `error`) and target states (`not_configured`, `unverified`, `verified`, `error`) with
their last-check times, and the schedule can only be enabled after the local task has verified
the target with its own rights (no VmsCfg-side filesystem probe).

Product profiles (`TAVMS_ROLE` = `site`, `node`, `standalone`, `core`) require a non-empty
`KEYCLOAK_URL` before `web_srv` registers authentication; the dev stack (role unset) keeps the
auth-disabled mode. A Site's Keycloak imports its own per-slot realm with a generated application
realm administrator password (`KEYCLOAK_REALM_ADMIN_PASSWORD`, separate from the Keycloak master
bootstrap secret), and a restart does not re-import or re-seed an existing realm. The Site
backup bundle, two-phase maintenance barrier (versioned signal, attempt id and owner
confirmations), executor/target verification and isolated restore are described in
[site-backup.md](site-backup.md).

## SiteLink/NodeLink transport between contours (plan 47c, in progress)

`SiteLink` and `NodeLink` are modules of each contour's one `VmsSingleton`, not new applications.
Each manifest site and node instance includes `vmssingleton` (a Node's `VmsSingleton` builds only
its local process set and `NodeLink`: no `MapGateway`, event router, schedules, backup or purge),
and their transport is enabled only when the complete `VMS_LINK_*` configuration is present; the
legacy standalone/core and link-less manifest starts keep their existing path. On a Site, linked
node app ids are called through the local SiteLink gateway with the target app id in the
`x-vms-target-app-id` metadata field (`VMS_LINK_FORWARD_APP_ID` and `VMS_LINK_REMOTE_APP_IDS`
configure that forwarding); the target id is never sent as `dapr-app-id`, and
`DaprServiceInvokerFactory` owns the cached `CallInvoker`s instead of `ServerPairRegistry`.

The link entry is a separate loopback HTTP/2 listener with mTLS. The installation planner reserves
`vmssingleton.link` (the listener) and `vmssingleton.link-forward` (the published L4 entry) for
every site/node instance; they stay unused until the link is rendered. `ta-install render
--platform compose --link-fixture <dir>` turns them on with the 47c test CA, certificates and
membership JSON (materialized into `instances/<slot>/secrets/link`, mounted read-only at
`/run/secrets/link`): a `link-forward-<slot>` container in the same netns runs `alpine/socat`
and relays raw TCP from the published port to `127.0.0.1:<vmssingleton.link>` without terminating
TLS, because plain Docker `ports:` DNAT cannot reach a loopback listener. The other platform
renderers refuse the fixture and 47h replaces it with product bootstrap and membership. The local
Dapr listener and the link listener have separate route sets selected by the port the request
arrived on, never by a Host header; the link listener serves only
`vms.link.LinkControl/OpenSession` on Site and the allowlisted typed handlers on Node. Reflection
and arbitrary proxy paths are not mapped. Peer authentication checks the certificate chain against
the link CA, expiry, SHA-256 fingerprint and identity pinned in the membership record, then the
active membership and session — socket state alone is not proof.

`proto/vms_link.proto` defines the Node-initiated duplex control session: hello/welcome negotiate
protocol version `[1, 1]`, exchange authority/member/membership/link ids and capabilities, carry
the node's applied generation/hash and stream cursors, and carry heartbeats (15 s default, three
missed heartbeats make the session stale; reconnect uses exponential backoff with jitter clamped
inside the configured 1–60 s bounds). The welcome carries the Site's current declarative
generation for the member (`authority_generation`), and heartbeats carry the node's applied
generation and the Site's refreshed authority generation (see the 47d section below). Required
capabilities for the currently linked methods (`fs`) are advertised in hello and welcome; a missing
capability is a separate `incompatible` state, not an inactive member or an offline session. The
handshake timeout starts before hello is written and covers waiting for welcome; stale-heartbeat
monitoring is independent of the write loop, so a blocked stream write cannot postpone closure. An
inactive membership starts no exchange while local services keep running; an unreadable or
inconsistent fixture is reported as configuration error.

The Site assigns a strictly higher session number inside one membership epoch; the highest number
survives disconnect/removal and retired epochs are refused, while different membership epochs are
not compared by number. A late older handshake is rejected without touching the newer session, and
only the winner cancels the predecessor and its resources. Session numbers are durable in each
side's own VmsCfg (`link_membership`, migration 0017): the Site reserves the next number through
`ReserveLinkSession` before publishing the session and sending the welcome, and the Node records
the accepted maximum through `RecordLinkSession` before installing the welcome; both require a
current active membership row matching authority, member, membership and link ids, and a crash or
restart never reissues a reserved number (skipping a number is allowed). `VMS_LINK_MEMBERSHIP_FILE`
is still the 47c test fixture for the membership document, and its rows are written by test
provisioning until 47h replaces them with the product join API; `FileLinkMembership` keeps the
in-memory counter only for in-process transport tests.

Each session's admission is bounded at handshake time by the certificates of both sides and the
trusted chain: the earliest `notAfter` is the UTC boundary and the remaining duration on the
monotonic clock is an independent boundary, both read through `TimeProvider`, so stepping the wall
clock back does not extend rights. Lifetime expiry, a backward clock step beyond tolerance, an
inactive/removed membership, a changed trust binding (identity, membership/link id, pinned
certificate or pinned address) or loss of UTC control closes the session, cancels its in-flight
calls and disposes its channels; a new exchange requires a new handshake. Membership changes are
announced once through a validated snapshot/revision from the membership fixture, not by reading
the file per chunk. Diagnostic state for both directions is exposed through `SiteLinkState`
(`LinkDirectionStatus`) and `NodeLinkState` (`NodeLinkStatus`) without secrets: control state and
reason, session number/id, admission expiry, clock skew, capabilities, and reverse reachability
bound to the current session id.

Only explicitly allowlisted typed methods cross the link — currently
`vms.fs.FsService/GetFsActivity`, `vms.fs.FsService/ReadArchiveTs`, the internal
`vms.fs.FsService/GetRecordingByUid` lookup used by `ReadArchiveTs` (never exposed on the Site's
local Dapr listener), and `vms.fs.FsService/ListDirectories` restricted to the node's local
storage-base tree (`storage_base_only = true`, within `VMS_STORAGE_BASE_PATH`) for the Site's
storage inventory and root confirmation. The Site rebuilds cross-contour metadata from an allowlist and never
forwards `dapr-app-id`, `dapr-stream`, API tokens or user credentials; the Node resolves the local
app id only from its own `MEDIA_SERVER_PAIRS` entry and calls its local Dapr sidecar with fresh
metadata. Target app ids are resolved strictly by the pair `(service kind of the LinkRoute, target
app id)` with exactly one active membership match: a target under another kind, a missing
declaration, an ambiguous pair or a local pair that disagrees with the membership is refused before
any local FS handler runs; the Node also requires its membership entry to declare the route kind.
Both sides apply the membership scope to requests and responses (camera ids, clip ids, limits) with
the axes intersected — an FsFileEvent must satisfy both the camera and the clip restriction, its
response size is checked against the effective request limit, and GUID identifiers are compared in
one canonical form. `ReadArchiveTs` proves the record's owner on the Site (target, clip uid and the
indexed recording fetched through `GetRecordingByUid`) and independently on the Node (local FS index
before the first byte); the owner is the recording's own `camera_id` from the FS index, never a
current camera assignment, and an unprovable owner is refused, including on test fixtures. The
check and the read share the same resolved member, session and invoker, so the object cannot change
between them. Each hop admits at most 8 concurrent data calls per member session (`LinkRoutes.MaxConcurrentCallsPerSession`)
without consuming control-stream capacity; a call takes one budget that links the caller token,
the session token and the remaining deadline before the target is resolved and applies it to
resolution, waiting, stream reads and every `WriteAsync`, releasing its slot in `finally`.
Cancellation, deadline expiry, session closure and limit exhaustion are distinct statuses (limit
exhaustion is `ResourceExhausted`). Both sides propagate the remaining deadline and cancellation,
bound call duration and archive transfer size, wait for each stream write, dispose readers/leases in
`finally`, and copy only allowlisted trailers.

After welcome the Site probes the reverse direction with the bounded typed `LinkControl/Probe` call
on the member's pinned reverse address, without blocking the control duplex and retrying briefly
while the Node installs the new session; the probe result is reset on replacement and recorded only
for the current session. Transport failures mark the reverse direction unreachable, while
application statuses such as `NotFound` and client cancellations do not: a reachable FS returning
`NotFound` leaves the link reachable. Reverse reachability stays separate from the active control
session. Code inside the Site's `VmsSingleton` uses `ISiteLinkFsClient` directly instead of invoking
its own Dapr app id; other node RPCs (event-router retention, ONVIF relay, analytics purge) stay on
their existing Dapr path until the 47g client transfer adds their typed routes.

### Outbound journal exchange (plan 47g)

Store facts leave a Node through a durable outbound journal owned by the producing service
(`ta_fs` in VmsFs and its `OutboundJournalSource` API), not through RabbitMQ publication. A fact
change and its journal row share one transaction; the stream identity is
`(membership_id, producer, receiver, partition)` with a dense `seq` allocated under the counter row
lock. Each row is an immutable canonical snapshot with a monotonic fact revision, a change UUID,
the occurrence time, the live session number when the fact occurred (0 when no link was up), the
assignment revision and the configuration generation; retention carries its expected end and the
receiver computes expiration. Large facts split into verified parts sharing the fact UUID. The
local accessor pages rows (`PullBatch`), records the sent high-water mark, accepts only the
contiguous confirmed prefix as an acknowledgement (`AckOutboundChanges`) and reconciles the
receiver's cursor before the first delivery of a session, turning unsent purge positions into
content-free tombstones while leaving accepted bytes alone.

`NodeLink` pulls through that owner API and delivers serialized batches over the Site's link entry
(`LinkControl/DeliverOutboundBatch`); `SiteLink` checks the authenticated membership and producer,
stamps the authenticated session as the delivery session and routes the stream to exactly one
receiving owner (retention and outages to `VmsMap`, inventory to `VmsCfg`, detections to archival
`VmsAnalytics`). The receivers keep their own `outbound_inbox`/`accepted_fact` tables behind the
`OutboundJournalIngress` API: one transaction locks the membership session barrier
`(membership_id, session_number, allowed)` and the stream, fixes the batch, advances the contiguous
checkpoint and answers the ack; duplicates return the previous ack, a gap reports the expected
position, a content substitution is quarantined with diagnostics and a schema error stops only
that stream. On session open, replace and close `SiteLink` installs the monotonic barrier at every
receiver independently (a lower number can never replace a higher one and `allowed=false` is
irreversible for its number); a new membership epoch is activated through the gateway only after
every configured receiver with an ingress confirmed its barrier for the first session, while
receivers that answer `Unimplemented` are skipped. After a Site restart the durable link journal
in `VmsCfg` (`ListLinkMemberships` with the last reserved session number) replays the close
barrier for sessions that are no longer live. `NodeLink` installs the matching producer barrier
and live session marker in the Node's local `VmsCfg` (`GetLinkMembership`,
`MarkLinkSessionLive`, `ClearLinkSessionLive`). An idle poll interval is configurable with the
optional `VMS_LINK_OUTBOUND_POLL_MS`.

A membership epoch change is also a producer-journal barrier: opening addressing in a new epoch
freezes every earlier epoch in `outbound_addressing_barrier`, so its unconfirmed tail stays
local for explicit 47h reconciliation and can never be pulled or acknowledged into the new
store. Facts written while no active membership addressing exists — and facts whose epoch was
already frozen — are preserved in `outbound_unassigned` without a receiver assignment; a purge
replaces their content with the same content-free delete marker. When a receiver cursor falls
behind the acknowledged watermark or ahead of the allocated sequence the source sets
`recovery_required` without resetting the counter and writes an explicit gap report
(`outbound_recovery_report`, `GetRecoveryReport` / `GetSourceStatus`): the missing range, what
the owner journal still holds, how many candidate positions the Node backup journal contains and
whether the gap needs manual reconciliation.

Projection runs after the durable ack, never inside it: accepted facts are applied in order per
stream with the mark in the same transaction. `VmsMap` projects a retention episode through one
verified `AlarmService` entry (`RecordVerifiedAsync`) — one map record per `event_uuid`, renewals
move the projected end, an elapsed end or a non-live/old-owner fact writes history without opening
a live alarm, tombstones cut late records off with an explicit result — and its sweep reads the
accepted revision by episode UUID while recording an unknown tail separately from a confirmed end.
The legacy `retention-event-created` pub/sub signal remains only for the shared legacy contour.

`VmsSingleton.Tests/LinkDaprLiveTests` runs the full chain through real `daprd` sidecars with the
SQLite resolver and `dapr-stream` metadata on both hops: Site client → Site daprd → Site
`vmssingleton` → mTLS link → Node `vmssingleton` → Node daprd → VmsFs fixture. It covers scope
filtering, first chunk before RPC end, slow-reader backpressure with concurrent heartbeats,
cancellation from both sides, deadlines, midway disconnects, errors after a partial stream with
allowlisted trailers, target substitution, stale sessions, a second control stream, and wire
metadata (including that the plain SDK invoker adds no `dapr-stream`). The tests are skipped when
no `daprd` binary is installed and were run against 1.18.3 and the Compose image's 1.18.12.
`VmsSingleton.Tests/LinkSessionLifecycleTests` covers the session-ordering, admission lifetime,
clock-rollback, revocation/binding-change, call-admission, capabilities, reverse-probe, silent-peer
and bounded-handshake regressions in-process.

### Replaceable node state, budgets and quota loss (plan 47g §2)

Replaceable runtime state is a separate channel from the durable journal (`proto/vms_state.proto`).
Its wire identity is a structured `(source_id, kind, state_key)` — never a local Dapr key such as
`ms-status-*` or `stream-stats-*`, which stay on the Node. The Node owner records a source-global
durable `seq` under a counter row lock; the seq is also the key revision and survives restarts.
Records carry source version, device epoch/seq, source time, assignment revision and the current
pair (`server_id`/`fs_id`/`onvif_id`). Deltas merge at the Site projection by revision, so an older
delta or an older snapshot copy never wins over a fresher one. Snapshot reconciliation runs right
after the handshake and periodically (15 minutes by default, `VMS_LINK_STATE_RECONCILE_MS`): the
source fixes a snapshot at a boundary with a page set, entry count and completeness digest; the
Site stages pages and removes absent keys (marking them deleted at the boundary revision) only
after the final marker, every page and the digest check out, leaving keys newer than the boundary
untouched. Freshness is computed from the Site's receive time, not a camera or source clock.
`NodeStateCollector` exports local heartbeat, stream statistics and recorder state with the
current pair and camera assignment revision, and publishes the Node's observed integration
services as `device.services`; `NodeStateReporter` publishes storage free space and outbound queue
pressure. The recorder local key (`recorder-state-*`) stays on the Node and its payload carries no
local segment path. The generic publish API also carries GPU and model kinds for the compute agent
introduced in 47p.
`StreamStatsCache` and `MediaServerStatusReader` read the Site projection when it has rows and keep
the legacy shared state store only for the old contour. Diagnostics (`debug-entity-state`) remains
best-effort pub/sub without history.

The link's control stream and heartbeats have their own budget; outbound journal batches take a
shared in-flight limit per session (`VMS_LINK_OUTBOUND_MAX_IN_FLIGHT`, default 4) and the state
channel runs as an independent task after the handshake, so a slow export or large stream cannot
starve control traffic. The outbound queue in `ta_fs` is limited by a separate storage budget
outside the recording reserve (`VMS_OUTBOUND_STORAGE_BUDGET_BYTES`, optional with a bounded
default; size it at installation as peak bytes/s × outage window plus index/WAL margin). Every
queued row is charged its payload plus 2 KiB overhead by a trigger, and accepted rows are never
evicted to make room. At 80% the owner raises a warning, stops optional statistics telemetry and
pauses optional edge import (queued jobs stay in the database). When the budget is exhausted the
owner still writes and retains the local fact/alarm, but instead of a new position updates the
stream's pre-reserved loss row (first/last local change number, time, count and reason). Before
ordinary numbering resumes, the next dense position is a content-free `journal.gap` marker with
the loss range; the receiver acknowledges it normally but keeps the stream marked incomplete in
`outbound_incomplete` until an operator confirms it through `ConfirmIncomplete` after reconciling
the current state. Lost changes are never reconstructed from mutable retention/outage tables.

A PostgreSQL disk-full failure (`SQLSTATE 53100` or an OS ENOSPC error) is treated as a local fault
including WAL/reserve: unsafe writes are stopped through the local write gate, the journal source
answers `Unavailable` so nothing is acknowledged or advanced, and an out-of-volume marker is
written to `VMS_OUTBOUND_FAILURE_SIGNAL_PATH` (also always logged on stderr). After space is freed
the reconciler verifies the archive index and journal tables are readable again and clears the
marker; no clips are deleted for the queue outside rules 49 and `StorageSpaceCleaner`.

### Rendered-Compose link RPCs, cold start and measurements (plan 47c follow-up)

- **Standard tokens and membership through rendered Compose.** With `--link-fixture` the Compose
  renderer now also gives the Site's `web-vms` app `VMS_LINK_FORWARD_APP_ID=<Site vmssingleton app
  id>` and `VMS_LINK_REMOTE_APP_IDS=<every linked node's vmsfs app id>`; a node contour never gets
  the forwarding pair. Without those variables the Site's `DaprServiceInvokerFactory` looked for
  node FS app ids in the local Dapr instead of the SiteLink gateway. The new
  `scripts/tests/installation-link-rpcs-compose-test.sh` (with the minimal fixture app under
  `scripts/tests/link-fixture-app/`) starts only the rendered netns owners, forwarders and
  singleton/fixture-FS services with their rendered sidecars, then calls through the rendered
  `web-vms` Dapr sidecar using the generated `DAPR_API_TOKEN` and the generated
  `APP_API_TOKEN`s. It verifies both `GetFsActivity` and `ReadArchiveTs` cross the mTLS link through
  the rendered membership fixture: allowed-camera events only after scope filtering, streamed bytes
  match for an allowed clip, a clip owned by a denied camera is refused (`NotFound`, zero bytes),
  the node fixture validates the rendered app token on every call, and both RPCs reach the fixture
  behind the node sidecar. The fixture's membership addresses use `host.docker.internal` with
  matching certificate SANs because the two contours are separate netns; product bootstrap and
  LAN addresses remain 47h.
- **Node without MediaMTX.** A Node slot with `mediaMtx: false` renders no MediaMTX unit, process
  or media ports (the systemd stand's `ta3` has none while `ta2`'s local MediaMTX owns its own
  ports). In the same stand, pointing VmsCfg's `media_mtx_server` host at an unresolvable external
  name did not delay Node readiness: `tavms-ta3.target` became active with `vms`/`vmsfs` running
  and the Dapr healthz operation answering `204` in about 3.5 s, with no failed units and no DNS
  or connection errors in `vms`. No camera was assigned, and nothing in the Node startup path waits
  for a MediaMTX API or DNS answer.
- **Cold start after reboot.** After rebooting the three-slot systemd VM (Site `ta1`, two Nodes
  `ta2`/`ta3`, one installation PostgreSQL/RabbitMQ), systemd brought up the infrastructure, all
  three targets and every service with zero failed units; `web_vms` `/api/health` returned 200,
  `db-prepare` succeeded with the existing databases reported as already present, each slot's
  SQLite resolver existed and the `site_id` in `ta_cfg.deployment` persisted. Local Dapr
  invocation/state/pub-sub and the real `VmsOnvifActors` PTZ path without a scheduler were checked
  on the same stand earlier in this follow-up (see the 47abc follow-up results).
- **Measurements vs legacy.** On the idle systemd stand (Site + two Nodes + installation
  PostgreSQL/RabbitMQ, no cameras) the installation had 88 processes and about 2.43 GiB summed PSS
  (Site 1.18 GiB, Node `ta2` 0.57 GiB, Node `ta3` 0.49 GiB, infrastructure 0.20 GiB), about 21% of
  one CPU over 10 s, 216 MB installation root, 879 MB shared install prefix and 92 MB of
  databases. The legacy dev stack on this host (single combined core/node stack, one video node
  pair plus dev-only `vmsbacnet`/`vmstestsensor`/`roitrc`, 30 app+sidecar processes, external
  Keycloak container) measured about 2.12 GiB PSS and 30% of one CPU, with container RSS about
  140 MiB PostgreSQL + 157 MiB RabbitMQ + 35 MiB MediaMTX + 600 MiB Keycloak. The legacy stack is
  not an equal-function deployment (one combined stack and one node pair, debug binaries), so this
  is a recorded baseline, not a strict like-for-like comparison; the systemd stand uses one
  PostgreSQL/RabbitMQ pair per installation and placement only on the Node slots. An
  equal-function legacy deployment for a strict metric comparison has not been built on this
  stand, so that comparison remains a recorded limitation.

### Reverse path clients, observations and commands (plan 47g §3)

Site services address a linked Node through an explicit `ServiceTarget` (contour, service kind,
pinned member and app id); the cache key includes all four, so a local Site service and a Node
service with the same app id (for example both `vmslogger`) never share an invoker, and a Node
target on a link-enabled Site is always resolved through the gateway — a missing or inactive
route is refused rather than falling back to a same-named Site service. `VMS_LINK_FORWARD_APP_ID`
alone selects the gateway app id; the old static remote app-id list is gone. The Site's
`web_srv` registry, ONVIF/PTZ/device-I/O and analytics routers, `VmsMap` clients, PTZ tracking
and integration clients use this routing; code inside Site `VmsSingleton` calls the `SiteLink`
module directly (`ISiteLinkFsClient`/`ISiteLinkMethodClient`) instead of its own Dapr sidecar.
Calls stay gRPC streams (live device I/O, detections, events and archive/export transfers are
not polled); archive and frame requests carry the clip UID and only the owning Node resolves a
file path. The Site and Node gateways apply the member scope to request identities and to every
response row (including streamed rows and nested repeated lists); a large transfer has a byte
limit and explicit ranges.

Site log fan-out keeps a target per contour/member even when a Site logger and a Node logger share
`vmslogger`; per-logger failures are returned separately in `unavailableSources` instead of being
silently merged away. Node-side integration adapters register and heartbeat against the Node's
local VmsCfg; the local registry records an `integration_observation` (canonical manifest, version,
registration and last-seen times) and the link task `NodeIntegrationObservationLink` delivers it to
the Site over the authenticated session (`LinkControl/ReportIntegrationObservations`). Site VmsCfg
accepts it through `ReportIntegrationObservation` (refused on a Node profile) only for an instance
already defined and placed on that Node and only when the observed manifest matches the Site's
declared manifest; it updates runtime version/last-seen and never creates declarations or device
assignments. Integration commands/health route to the instance's placement node; the Node admits a
dynamic integration app id only after verifying its local placement. `ResolveIntegrationRoute`
reports the placement node alongside the app id.

Device commands require a `request_id`; the Map journals operation, object, destination, placement,
timeout and outcome. Idempotent commands may be retried with the same id after a timeout/error;
a non-idempotent (physical change) command whose outcome is unknown is journalled as `unknown` with
an instruction to reconcile state rather than blindly repeat, and a caller cancellation is
journalled without undoing any action already performed. Interactive PTZ/relay commands are not
queued while offline. A PTZ command carries its deadline and the actor re-checks the deadline and
current camera assignment when it leaves the serialized `CameraActor` queue; continuous moves carry
a bounded ONVIF timeout so the device stops on its own, with explicit Stop calls remaining safe.

### Live through the assigned MediaMTX (plan 47g §4)

MediaMTX catalog rows distinguish a dedicated, installation-managed server from an external server
registered by the operator and from a server shared between Sites. A shared server must be external
and must carry its own non-empty publish and read accounts; VmsCfg assigns the Site's durable
`site_id` as its path prefix (`site_prefix`), and every physical path on it is
`<site_id>/<camera_id>/<stream_name>`. The external MediaMTX must scope each Site's accounts to
that prefix with path permissions (for example `authInternalUsers` entries whose `permissions`
allow `publish` and `read`/`playback` only for `~^<site_id>/.*`), and grant those Site accounts no
`api` permission: a prefix on our side is not an access control. A dedicated server keeps
`<camera_id>/<stream_name>`.
The single path rule lives in `VmsLog.MediaMtxPaths` and its C++ twin in
`video_srv/interfaces/web_rtc_utils.h`; `video_srv` publishes, `VmsUtils` resolves `(camera_id,
stream_name)` lookups to that physical path, and the WHEP owner builds the same path. A shared
server's `/v3/paths/list` cannot be scoped to one Site, and an external server's admin credentials
are not distributed, so neither ever calls the Control API: VmsUtils reports
`viewer_count_unavailable_reason` (`external_server`, `shared_server_api_not_isolated`, `no_api`)
and `mediamtx_monitor` keeps allowed WebRTC streams published permanently with the push cost
logged explicitly. The monitor also reads the same no-API condition directly from the local VmsCfg
MediaMTX row (`external`, `shared_across_sites`, or no API port), so a Node without a local
VmsUtils selects the always-on path and logs the reason without calling VmsUtils and without ever
reading a shared `/v3/paths/list`. A camera with no assignment still publishes nothing.

WHEP signaling is bounded by the assigned server and the physical path built on the owner side.
The browser address names only `(camera_id, stream_name)`; Site `WhepController` checks `view_live`
by camera first, then `WhepProxyService` verifies the stream is WebRTC-enabled. In the linked Site
profile the call goes over the authenticated 47c link (`LinkMethodCatalog` kind `live`, service
`LiveSessionService`) to the camera owner Node's `VmsSingleton`. The Node's `LiveSessionExecutor`
writes a pending lease through its local VmsCfg before POSTing the offer with the local read
account, verifies that MediaMTX's `Location` is present, relative to the same origin and inside
the camera's physical path, reads the complete answer, and only then records the open lease with
the verified Location, origin, MediaMTX id, path and assignment revision. It returns SDP and an
opaque session id; the read password and source URL never cross to the Site. A missing or
unverified `Location` returns no SDP and sends no DELETE; a failure to persist the verified binding
closes that exact session at once.

`live_session` in the Node's local `ta_cfg` holds `pending`, `open`, `closing`, `closed` and
`close_unconfirmed` rows. Renewal (`POST /api/live/whep/session/{token}/renew`, every 30 s from the
player) rechecks rights freshly without the rights cache and the camera's current assignment on
both sides, and extends the 55 s lease only while owner, revision, MediaMTX destination and stream
match. A denied renewal, changed assignment, revocation or a lease that stops renewing closes the
specific session with WHEP DELETE to its stored `Location` and origin; the Node's
`NodeLiveSessionJanitor` closes expired leases and retries `close_unconfirmed` rows until the
source confirms them, never listing or stopping a shared MediaMTX. A pending lease that expired
without a verified Location cannot be addressed that way and is reported as `close_unconfirmed`
rather than presented as stopped. The direct local proxy remains only for the dev/legacy contours
without a linked owner Node; it applies the same path-prefix and Location verification rules.

## Node configuration ownership, storage and generations (plan 47d, in progress)

A Site storage row keeps the logical `storage_id` used by camera assignments and the UI, the
physical owner `owner_server_id`, and the mapping `local_storage_id` to the UUID the owning node
uses for the volume; the node's local configuration is the authority for the canonical path and
physical limits. Migration `0018` scopes storage root uniqueness to the physical owner and checks
overlap (equal or nested, normalized and case-insensitive) on that host the same way the installer
checks host path reservations: two nodes may each use `/data/media_storage`, while one node cannot
register equal or nested roots. The local UUID is assigned once, preserved across updates and
never regenerated for an existing disk; legacy rows keep their historical storage UUID, and a
volume stays with its owner when its last camera leaves instead of being reassigned. Storage
assignment and default assignment validate the explicit owner, not inferred camera usage. The
storage form picks the owning node and browses through its allowed storage base: VmsFs restricts
`ListDirectories` with `storage_base_only` to `VMS_STORAGE_BASE_PATH` through the shared local
check (`StorageRootPath`: it canonicalizes the base and every component of the requested root,
honours directory boundaries and the host's path case rules, and refuses symbolic links/junctions
inside the base; an unverifiable path is refused before any writability probe), the Site reaches it
through the allowlisted typed link request, and `AddStorage`/a changed root is confirmed by the
node's writable answer with the canonical path before the Site stores it. Disabling or re-reserving an existing storage stays possible while its
node is offline.

The Site's VmsCfg keeps a declarative configuration generation per addressable node `server_id`
(`node_config_generation`, migration `0019`). Every write that changes what a node must apply
appends one generation row in the same transaction as the declaration through database triggers:
camera creation/update/move/delete (a move bumps both the new and the previous owner), streams,
recording profiles and schedules, storage assignments/catalog changes, MediaMTX assignments and
server rows, ONVIF/PTZ/device settings, device enable/disable/trash/delete, integration manifests,
instances and placements, and the effective `armed` application. Shared dependencies resolve the
affected nodes through indexed reverse references (`camera_stream(recording_profile_id,
override_profile_id)`, `camera_schedule(schedule_id)`, `camera_setup(media_mtx_server_id)`,
`camera_storage(storage_id)`, and the device integration/instance index); a rollback removes the
generation rows with the declaration. `GetNodeConfigGeneration` exposes the current count for a
node. `device-config-version` remains an invalidation key with a meaningless value, not this
numeric generation. The link transport reports the node's applied generation in hello and
heartbeats and the Site's authority generation in the welcome and heartbeats; both sides record
lag in `LinkDirectionStatus`/`NodeLinkStatus`, the Site checks it at handshake and every minute
(`LinkOptions.GenerationCheckInterval`, default 60 s) even when no configuration-change signal
arrives, and the node refreshes its applied generation on heartbeats so a later apply converges
without reconnecting. Until the slice application of §2 records the applied Site generation on the
Node, a Node truthfully reports applied generation 0.

MediaMTX destinations follow one declarative rule on the Site (plan 47d §1): an explicit
`camera_setup.media_mtx_server_id` override, otherwise the video node's
`media_server_node.media_mtx_server_id` default, otherwise no live destination — a missing or
unavailable server is never substituted. `media_mtx_server.server_id` remains only the allowed-node
restriction (NULL = shared in the Site), not a default selector. Writes and camera moves validate
the selected server against the camera's node and the server's allowed-node scope; changing that
scope while references remain is refused until the administrator replaces them. The legacy seed
and first enrollment propose the locally created server as the node default once; old camera
assignments are preserved by migration.

Resolution is read-only: `GetCameraMediaMtxServer` (used by `VmsUtils`'s cache, `web_srv` and
`CameraManager`) never writes an inherited result over NULL, and `CameraSetup`/`CameraSetupDto`
carry explicit `media_mtx_server_id` and effective `effective_media_mtx_server_id` separately (the
effective media router's STUN URL follows the effective choice). Changing the node default moves
the config revisions of inheriting cameras only and announces those cameras by container; an
independent override is untouched; returning a camera to inheritance is an ordinary camera write,
and moving a camera names both the old and the new node. Changing a MediaMTX row's address or
credentials moves every effective consumer (explicit overrides plus cameras inheriting a node
default that names it) and announces only the affected cameras, raising `device-config-version`;
node generations are bumped in the same transactions by the triggers. Deletion or scope narrowing
while a camera override or a node default still names the server is refused; migration `0022`
makes both foreign keys `RESTRICT` so an implicit `ON DELETE SET NULL` can never clear a remaining
reference. The Site UI exposes the allowed-node scope in the server catalog, the node default
picker in Deployment, and inheritance/override plus the resulting destination and its external
network dependency in the camera form.

Node configuration artifacts (plan 47d §1) are built by `NodeConfigArtifactService` from one
`REPEATABLE READ` snapshot of the Site's `ta_cfg` for an active node and its active link
membership. The canonical JSON payload contains only that node's declarative slice — pair and
assignments, active devices/parts and `device_config`, cameras with ONVIF/RTSP, MediaMTX explicit
and effective destinations, streams, manual override, effective `armed`, ONVIF filters and
subscription, schedules with timezone and windows, owned storages and assignments, watches, PTZ,
recording profiles, placed integration adapters/manifests and the needed MediaMTX publish and read
credentials — never computed `schedule_active`, alarm override deadlines, integration heartbeats or
another node's secrets. The read account is needed only on the owner Node, which executes WHEP
signaling and closes sessions at their stored source Location (plan 47g §4); the artifact is
encrypted for exactly that node and the Site web never uses the read account for a linked session.
Migration `0021` stores only the envelope:
`link_membership.recipient_public_key` wraps a random AES-256-GCM data key with RSA-OAEP-SHA256,
and the encrypted payload is bound by associated data to authority, membership, server, generation,
schema, length and plaintext SHA-256. One `(authority, membership, server, generation)` slot holds
one immutable byte set via CAS; `PrepareNodeConfigArtifact` returns its descriptor (never
plaintext) and `FetchNodeConfigArtifact` streams the ciphertext in at most 1 MiB chunks while the
membership is active. Until plan 47h provisions real join keys, membership rows and recipient keys
are written by test provisioning.

Executable map slices for node rules (plan 47d §1, contract in `proto/vms_map.proto`) have a
versioned VmsMap API: `GetNodeExecutableSlice` takes the node and VmsCfg input versions and returns
an immutable `(revision, confirmed inputs, length, sha256)` descriptor; `FetchNodeExecutableSlice`
streams that revision's bytes in at most 1 MiB chunks. VmsMap's `node_executable_slice` table
(restricted to one saved byte set per `(server_id, revision)` through CAS, with older revisions
pruned on publish) is owned by `NodeExecutableSliceService`; the real arming/rules assembler is
connected in 47e, while 47d tests it with a revision fixture. The Site stores only the reference in
`node_map_slice_reference` and raises the node's declarative generation in the same transaction
when a new revision arrives. Artifact assembly reads VmsCfg input versions (device config
revisions, effective camera armed flags and parts), asks VmsMap for a slice built for exactly
those versions, downloads parts outside any database transaction under a reserved staging budget,
then rechecks the inputs in a fresh repeatable-read snapshot under the map-reference lock before
saving the reference and materializing/publishing the artifact through CAS. A changed input
retries the build; a revision that disappears while being fetched restarts with the newer
revision. A periodic revision comparison (`NodeMapSliceRefreshService`) catches missed map-config
signals; `DAPR_MAP_APP_ID` is the optional VmsCfg source switch until 47e makes the map assembly
and its installation wiring mandatory.

Manual stream overrides and local alarm leases are separate (plan 47d §1):
`camera_stream.override_profile_id` is the Site-owned manual intent and `override_revision`
advances only when that intent actually changes — including an explicit `ClearStreamOverride`,
which is a real command with NULL profile — while a repeated Set/Clear or an unrelated base
profile change (`SetStreamRecordingProfile`, `SetCameraContinuousRecording`) keeps the revision and
does not touch `alarm_override_until`. The artifact carries the manual profile and its revision
(the local alarm deadline is not serialized); a local runtime clears its alarm lease only when it
applies a newer manual revision, so a repeated artifact or unrelated edit cannot cancel an alarm.
The Site's legacy alarm deadline is independent of the manual column and never overwrites or
clears it.

Applying a node configuration slice on the Node (plan 47d §2): migration `0025` adds
`node_config_copy` (immutable encrypted artifact envelopes kept for recovery) and a single
`node_config_state` row. `NodeConfigApplyService` verifies the descriptor (addressee, schema,
length, hash, ciphertext size), decrypts with the Node's private key (`VMS_NODE_CONFIG_PRIVATE_KEY_FILE`
until 47h provisions it), and validates the decrypted slice before any write: exact authority,
membership, server and generation; the node's own pair from `MEDIA_SERVER_PAIRS`; complete
profile/schedule/storage/MediaMTX/device/integration references; schedule timezones and windows;
storage identity, the same local base-membership check as the picker, overlap over physical
(canonical) paths and enabled-root writability through `INodeStorageAccessProbe`; the
MediaMTX explicit → node default → none rule; well-formed secrets (no NUL); and map-slice
length/hash. The apply holds a per-server advisory transaction lock, rechecks the artifact
membership active (`FOR SHARE`) and the active state row (`FOR UPDATE`), refuses a stale
generation, returns the already saved copy for an identical generation and rejects a different
byte set for the same generation. Immediately before commit the same storage checks are repeated
under the lock — base membership, physical-path overlaps and active-volume availability — so a
root or volume changed after validation rejects the artifact without changing the active slice;
identical roots on different nodes remain allowed because these checks are local and per node.
One transaction saves the immutable copy, materializes only
declarative columns of existing `ta_cfg` tables through `NodeConfigMaterializer`, moves the active
pointer and clears the Site generation trigger rows on the Node. Runtime/pending fields survive:
`camera_stream.alarm_override_until` is cleared only when a newer manual `override_revision`
arrives; `camera_storage_assignment_pending`, `alarm_override_expiry_pending`, adapter
`version`/`last_seen_at`, `device.created_at`, `media_server_node` `enrolled_at`/`configured`
and membership rows are not overwritten. A camera absent from the full
slice loses its local declaration while archive tables and other databases are untouched. Startup
`InspectAsync` reports `unprovisioned` for a fresh Node and `corrupt` when the active copy is
missing or mismatched; old copies stay stored but are never selected automatically. A rejected
artifact leaves the active copy in place and records the reason in `node_config_state.detail`.
The Node's VmsSingleton downloads the artifact over its active mTLS link session into bounded
staging and streams the frozen descriptor and ciphertext to the Node's local VmsCfg through the
Node-only `ApplyNodeConfigArtifact` client-streaming RPC (`proto/vms_cfg.proto`). The RPC is
allowed by `NodeProfileWriteGuard` only on a Node, checks that the caller is the local
VmsSingleton on loopback and that the artifact's link session is still the membership's accepted
session under the apply lock before commit. The private key stays in VmsCfg
(`VMS_NODE_CONFIG_PRIVATE_KEY_FILE`); the paired public key is provisioned into the membership
row by test provisioning until plan 47h adds join. A lost apply response is recovered by
re-reading the local applied generation; the download itself is never reported as applied.

Durable invalidation of the applied slice (plan 47d §2): the same apply transaction writes
`node_config_invalidation_job` rows (migration `0026`) derived from the EF-tracked changes —
local `device-config-version` and `schedule-version` keys, addressed `device-config-changed`
events (kind/integration groups plus removed ids, integration and node row changes scoped by
`container_ids`), `storage-config-changed` / `camera-storage-changed`, `recording-schedule-changed`,
`camera-runtime-changed` for cameras touched by schedule definitions or assignments,
`analytics-watch-changed` and `camera-state-changed`. After commit the apply service reloads the
in-process schedule cache and calls `NodeConfigInvalidationDispatcher`, which delivers jobs in
order (version key write or pub/sub publish) and marks each completed only after the call returned.
A failure leaves the job pending with its error; a failed pass keeps order, and the hosted
`NodeConfigInvalidationWorker` retries pending jobs every few seconds, including jobs left by a
restart or a lost response. A session advisory lock keeps the post-commit attempt and the worker
from sending the same job concurrently. `GetNodeConfigGeneration` on a Node returns the applied
generation from `node_config_state` (0 when unprovisioned or corrupt), not the Site trigger rows
that materialization clears, so consumers and the link heartbeat read what this Node actually
applied.
`NodeProfileWriteGuard` keeps the Node's VmsCfg read-only except reads and the narrow runtime
calls (`ActivateAlarmOverride`, `RecordLinkSession`, `RegisterIntegration`, `Heartbeat`); it
refuses administrative writes, enrollment/session reservation and Site artifact assembly.

Local adapter registration on a Node (plan 47d §2): `IntegrationRegistry.RegisterAsync` still
requires the `dapr-caller-app-id` match and a valid canonical manifest, then treats registration
only as an observation of the applied slice. Under the same per-server apply lock it checks that
the integration manifest exists locally with the same API version and canonical content and that
the instance is placed on this Node; it updates only `version` and `last_seen_at`, without
creating manifests or instances and without assigning any device. An absent manifest or
unplaced instance answers `NOT_FOUND`, so an adapter starting on an unprovisioned Node keeps
retrying instead of exiting; a manifest conflict remains `FAILED_PRECONDITION`. The applied
definition still serves `GetIntegrationInstanceConfig`, and `ListDevices` by the adapter's own
`instance_app_id` reads the applied assignments unchanged. The adapter SDK treats
transport-shaped Dapr statuses (`Unavailable`, `DeadlineExceeded`, `Unknown`, `Internal`,
`Aborted`) and the Node's `NOT_FOUND` as retryable and returns cleanly when the host stops, so
an unavailable Site does not terminate an adapter.

Local runtime decisions on a Node (plan 47e §1): the Node's own VmsSingleton hosts the
single schedule ticker, alarm-override expiry sweep and `ClockSyncMonitor` against its local
VmsCfg (a manifest Site runs none; the legacy shared contour keeps one copy for the store).
At startup the sweep restores active `alarm_override_until` leases through
`GetActiveAlarmOverrides` and expires overdue rows with the existing compare-and-swap and
durable pending generations. `VmsCfg` computes each stream's effective recording decision
(`recordable=false` → off, open schedule window → continuous, then the override profile
including the local alarm lease, then the base profile; a manual override is never displaced)
and a monotonic `recording_decision_version` of `(assignment_revision, generation,
runtime_counter)` stored on `camera_stream`; `video_srv` applies the announced decision and
accepts both `SetCameraState` and config reconcile only when the version is newer (or the same
policy), so a delayed old result cannot overwrite a newer one even after a restart. Live and
recording control are separate: `CameraState.recording_mode` is optional and the web server
sends only `web_rtc`. `RetainEvent` writes a durable local `alarm_recording_jobs` row in the
same transaction as the episode and its outbox fact, capturing the fact-time assignment and
manual-override revisions; the handler raises the lease with those revision checks, re-reads
the current per-stream decision and completes the job only after the media server acknowledged
every target stream, with a background retry from `ta_fs`. `camera-runtime-changed` has its own
recovery key `camera-runtime-version` separate from `device-config-version`; `VmsFs`, `VmsOnvif`
(invalidating `CameraArmedCache` and the other ONVIF caches) and `video_srv` poll it, and
`video_srv`'s resync compares the per-camera `DeviceSummary.runtime_version` separately from
`config_revision`. Local decisions travel upward only as replaceable-state observations of kind
`runtime.decision` (effective mode, activation reason, change time, assignment revision,
generation, runtime counter), shown on the Node card together with the applied configuration
time, never applied back as commands.

Each contour reads its own VmsCfg: the manifest materializer binds every service's
`DAPR_CFG_APP_ID` to the `vmscfg` service planned inside that instance, never to a shared legacy
value, so a Node's services resolve the Node's local VmsCfg through its contour's Dapr resolver.
That local VmsCfg serves the read contract from the materialized tables — `ListDevices` /
`GetDevice`, `ListMediaServers`, `GetCamState` / `GetCamStates`, `StorageService` and the recording
schedules — while `NodeProfileWriteGuard` refuses administrative writes. `VmsFs` finds its node
by matching its `APP_ID` (the paired `fs_id`) against `media_server_node.fs_id`, not against the
video server id; `VmsOnvif` and `VmsAnalytics` match `OWN_SERVER_ID` against `server_id`. Blocking
starts (`video_srv`, `VmsOnvif`'s pair registry, `VmsFs`'s own-node resolver, `VmsAnalytics`'s
pair refresh) retry while the Node is unprovisioned and proceed once a slice is applied, and the
fact writes a Node may make (`ActivateAlarmOverride`, `RegisterIntegration`, `Heartbeat`,
`RecordLinkSession`) change only runtime/observation columns.

Consumer confirmations and Site reporting of the applied slice (plan 47d §2): migration `0027`
adds `node_config_consumer` on the Node and `node_config_report` /
`node_config_report_consumer` on the Site. After reconciling its part of the applied slice, a
consumer reports the generation it stayed on and an optional execution error through
`ReportNodeConfigConsumer` (a narrow Node runtime write in `NodeProfileWriteGuard`). The local
`node_config_consumer` row is monotonic per `consumer_id`: an older-generation report is ignored
and cannot lower the confirmation or replace a newer execution error. `NodeConfigConsumerTracker`
(new process first reads the generation from the local VmsCfg database) brackets every reconcile
with generation reads, repeats when the generation moved between them, confirms only after a
stable reconcile and reports the last confirmed generation with the error when reconciliation
fails. `video_srv` confirms its full/partial/periodic reconciles. A new applied generation on a Node
always runs the full local reconcile before the ack, including dropping `fs_client`'s cached
storage assignments, whether the triggering event was addressed to one camera or all of them; the
partial path serves only the already confirmed generation. When the generation moves during a
reconcile, the full reconcile repeats and only the stable later generation is confirmed. A
configuration read failure — camera list, device read, MediaMTX list, assignment-stop or device-
purge list, or generation read — reports the last confirmed generation with the error and never
confirms a new one. A failure to configure one camera after a complete read is an execution error:
the generation is confirmed with that error attached, and a later clean reconcile clears it.
`VmsFs` treats the invalidation of all its configuration caches as its reconciliation group;
`VmsOnvif` confirms its subscription/pair reconcile; `VmsAnalytics` confirms its watch reconcile
(or its pair refresh when no analytics workers are configured). Confirmation tracking is active
only in a `TAVMS_ROLE=node` process; on a Site the same services reconcile without confirmation
writes. `GetNodeConfigApplyState` serves the applied copy state, SHA-256 and consumer
confirmations from the local database, so the apply report survives a lost response; repeating
the same artifact still returns `AlreadyApplied`. `GetNodeConfigCommandAdmission` admits a
command for a required generation only after every named consumer group confirmed at least that
generation, leaving other groups and cameras independent. The media server's `SetCameraState` and
`StartEdgeImport` check it on a Node before execution, requiring only the media server's own
consumer group at the `required_generation` carried by the command (the current applied
generation when the sender leaves it 0); the same check reads the camera's current assignment
revision from local VmsCfg and refuses a zero or stale revision instead of trusting only the
in-memory map. `VmsFs` stamps its confirmed generation and the camera revision on alarm
recording and edge-import commands; `web_srv` stamps the node configuration generation and
assignment revision it read from VmsCfg. Independent consumer groups and other cameras are not
blocked.

The link heartbeat and hello carry the Node's apply state and consumer confirmations in
`NodeConfigExecutionState`; the Node's `ILinkConfigGeneration` reads the local VmsCfg's applied
generation rather than a static placeholder. Site `VmsSingleton` persists the latest snapshot
through `ReportNodeConfigStatus` in the Site's VmsCfg, which refuses the call on a Node profile.
`ListNodes` exposes the Site's desired generation and the last observed status, applied
generation and consumer rows; the Deployment panel shows configuration lag (Site desired versus
Node applied and confirmed generations) separately from execution errors (for example a consumer
reporting an unreachable camera while its snapshot generation is confirmed). A heartbeat replaces
the whole consumer snapshot and an unregistered node cannot be reported.

Local backup and restore on a Node (plan 47d §3, full contract in
[site-backup.md](site-backup.md#node-local-backup-and-restore-plan-47d-3)): each Node's VmsSingleton
runs a local backup schedule driven by its own VmsCfg (no wait for Site, no maintenance pause),
proving consistency through coordinated owner marks — the applied configuration copy and storage
bindings (must not move during the export), the `ta_fs` transactional change journal (snapshot
mark plus a tail part replayed on restore), replaceable `state`/`analytics`, volume roots and the
`.fs_ingest_outbox.jsonl` / `.fs_ingest_permanent_failures.jsonl` tails read once at the Node
storage base, independent of the volume list; the tails are captured before the final VmsFs mark
and the journal then collected, with configuration generation and bindings checked again. A gap
or changed mark aborts the backup without stopping recording. The Site owns per-node desired settings (`node_backup_settings`), carried in the node
artifact and materialized locally; the Node verifies the target through the local installer task
and reports executor/target/last-run state over the link (`NodeConfigExecutionState.node_backup`),
which the Deployment UI shows. Restore runs through `ta-install restore --role node` (auto-detected
for Node-only manifests), replays the journal tail, verifies disks/clips/ingest tails and reports
missing files, and keeps `restore.pending` plus a separate read-only write-admission state
(`node_write_admission`) until `ta-install restore-admit --confirm-isolation --confirm-assignments`.
A single Node gate requires an explicit `admitted` admission and a valid `applied` copy:
`GetNodeConfigApplyState` verifies the stored copy's bytes (descriptor, decryption, length and
SHA-256) without rematerializing it and reports damage as `corrupt`, a missing admission row on a
Node is a refusal, and an unavailable local VmsCfg RPC holds writers without confirming a
generation. While refused, artifact apply is rejected, VmsFs ingestion answers retryable (outbox
keeps the clip), `EdgeImportScheduler` claims no work, and `video_srv`'s reload, addressed update
and resync share one gate before configuring: a refusal stops running cameras, an unavailable RPC
starts no new ones, and Site loss alone is not a refusal. `video_srv`'s ingest outbox persists
closed clips before the first attempt and retries the identical path until acknowledged; VmsFs
performs a startup storage reconciliation (unindexed files matched by storage and relative path,
unclosed segments, missing volumes, outbox/permanent-failure tails once at the Node storage base)
and blocks both clip cleaners until the scan completed and the Node write gate confirms an
admitted, validly applied configuration.

Camera move operations and assignment fencing (plan 47d §3): moving a camera between nodes is a
Site operation (`camera_move_operation`, migration `0028`), not a direct `UpdateDevice` write —
under the explicit new Site profile (`TAVMS_ROLE=site`) the camera write paths refuse a server
change with `BeginCameraMove`, and `BeginCameraMove` itself refuses any other profile. Until 47i
the shared-configuration contours (the dev stack without `TAVMS_ROLE`, legacy `standalone`/`core`)
keep the baseline operations and never wait for an autonomous Node: `ChangeCameraParent` updates
the camera's `server_id` through the ordinary camera write and asks the old media server to remove
the camera best-effort, and `CameraStorage` keeps the baseline volume check (refusing a storage
shared with a camera of another node) instead of the Site's owner check. The mode is chosen by the
explicit profile, never by whether a link is configured or reachable. Each camera carries a
monotonic `camera_setup.assignment_revision`; a move validates the active camera, target node, a
compatible target storage (chosen by the Site or named explicitly), node-local PTZ/MediaMTX
dependencies and, for a bound camera, an integration-matching instance placed on the target before
allocating the next revision and entering `stopping_old`. It repeats the same check under the
camera and storage ownership locks before changing the owner; a failure after the stop is committed
leaves the operation `failed` with a stated reason, keeps the source node the sole writer and can
be cancelled at a newer revision. The camera assignment is switched only to a target-placed
instance, so a slice never names a foreign `instance_app_id`. Trashing a camera shares
`StorageLocks.AcquireCameraAsync` with the move (under the device-assignment lock in the same
order as camera updates): an active `preparing`/`stopping_old` operation refuses the trash before
the status changes, so the stop and the excluded camera can never diverge and invalidate the
whole node slice. The old Node's artifact then carries an
`assignment_stop` at that revision and the camera stays declared but hidden from its read
contract. Node-local `node_camera_assignment_fence` and `node_camera_assignment_stop` rows are
durable across restarts: an old revision snapshot is rejected, and `node_camera_assignment_tail`
records the actual previous local assignment revision whenever an applied slice changes or removes
the camera setup (a newer declaration with skipped generations, a stopped move, or trash). Tail
admission accepts only final closed-clip facts of that recorded revision, never arbitrary old
numbers or open-segment notifications, and a purge tombstone takes priority over it. The Node
keeps waiting across restarts until the media server confirms no queued, in-flight or outbox clip
fact for the camera remains (`ReportCameraAssignmentTailDrained`), and an active stop closes its
tails once every required executor confirmed; after that the old fact is rejected. Executors
(`vms`, `vmsfs`, `vmsonvif`, `vmsanalytics`) reconcile the hidden camera, stop their work and report
through `ReportCameraAssignmentStop`; the Node reports the aggregate over the link heartbeat. The
Site switches `camera_setup.server_id`, target `camera_storage` rows and the new node generation
only after every required executor's empty-error confirmation is stored; there is no timeout that
releases the barrier. A newer camera declaration or a new move cancels an unfinished operation
after inspecting its phase and advances the revision again so the old Node can resume safely.
`camera_assignment_interval` keeps ownership by revision range (node, `fs_id`) without moving the
physical archive; old storages, `fs_id`, policy snapshots and clips remain on the old Node. The
control command and FS ingest fact carry the assignment revision, and clip rows persist it;
ownership is fenced by revision rather than wall-clock timestamps, so a late edge import into an
older time range is accepted under the current assignment. Web `ChangeCameraParent` starts the
operation and the camera form shows the pending phase or `failed` reason with a cancel action;
cancelling a failed move advances the revision and leaves the source node the writer. The C++ runtime
compares a camera's assignment revision before replacing it: a skipped generation closes the open
old segment exactly once with its old revision and recreates the stream writer with the new
revision even when the URL is unchanged (a same-second segment gets a distinct path rather than
truncating the closed clip). It removes the stopped camera, closes its segment, cancels/blocks edge
imports, waits for the camera's queued/in-flight/outbox ingest tail to drain and only then reports;
VmsFs admits facts through the Node's `AdmitCameraAssignmentFact`, passing whether the clip is
final, and its edge-job queue is cancelled or held back before confirming. Old clip files are
never renamed and their stored assignment revision is never rewritten. The full metadata/ROI/log
barrier and cross-owner deletion barriers remain for 47f/47i and plan 37.

Device history purge barrier (plan 47d §3): permanent deletion stays in `deleting` until every
known owner of the device's intervals and queues has stopped history writing. On the Site,
`BeginDevicePurge` writes `device_purge_barrier` and `device_purge_owner` rows in the same
transaction (migration `0029`): required owners are derived from `camera_assignment_interval` and
the node pair (`server_id`, interval `fs_id`, `onvif_id`, `analytics_id`), carrying the highest
revision each server owned. An active node confirms through its local VmsCfg and the link
heartbeat (`DevicePurgeBarrierState`); an unreachable active node leaves the device deleting and
the barrier incomplete. A node that permanently left the deployment (no active
`media_server_node` row) cannot report: an administrator records `archive_deleted` /
`archive_retained` / `archive_transferred` through `ConfirmDevicePurgeCarrier`, and only that
disposition satisfies its owners. `CompleteDevicePurge` re-checks the barrier under its
transaction; moving, trashing or removing a node never creates a barrier or starts a purge.
The barrier belongs to the explicit new Site profile: in the shared-configuration contours until
47i `BeginDevicePurge` creates no barrier, `ListDevicesPendingPurge` and the trash list report the
device ready, and `CompleteDevicePurge` deletes the registry row directly. `DeviceHistoryPurgeService`
still obeys the reported `BarrierReady` field — it never treats a missing link or a Site with an
unreachable Node as permission to bypass the barrier; legacy readiness comes from VmsCfg's
profile, not from link availability.

The Node side keeps a durable tombstone (`node_device_purge_tombstone`, `node_device_purge_stop`).
Its artifact carries `device_purges` for devices whose deleting barrier lists the node; the apply
transaction writes the tombstone before local device rows disappear, hides the device from the
local read contract, rejects a reissued old snapshot carrying the same device generation, and
rejects delayed assignment facts for the purged camera. Only a genuinely new incarnation (a
different device generation) lifts the barrier. Local services (`VmsFs`, `VmsOnvif`,
`VmsAnalytics`, `video_srv`) stop their work, drain the camera ingest tail where applicable and
report through `ReportDevicePurgeStop`; those confirmations travel to the Site over the link.
`VmsSingleton`'s `DeviceHistoryPurgeService` waits for the Site barrier before asking the map and
analytics owners to purge: `VmsMap` already sets a durable tombstone before deleting its subject
and gates late events; `VmsAnalytics` writes `device_history_tombstone` before deleting and drops
delayed detections until a new watch starts. Archive segments, the FS index and retention remain
with the current recording policy (plans 37/49) — the purge deletes map and analytics history only.
The trash UI lists the waiting owners and offers the carrier disposition for retired nodes.

Local arming plan and reactions ingress (plan 47e §2). The map slice a Node receives contains only
the computed arming plan — the initial effective `armed` of each armable part and the ordered
boundaries at which an own or ancestor `bypass_until` changes it under its `restore_mode` — never
the map tree. The local `VmsCfg` materializes it into `node_arming_plan_state`,
`node_arming_subject`, `node_arming_transition` and `node_arming_execution` (migration
`0003_node_arming_plan.sql`): due boundaries are applied in the apply transaction and later
through `ApplyDueNodeArmingBoundaries`, and the per-subject execution watermark lives in `ta_cfg`,
so a restart or a clock rollback never restores an expired exclusion. `VmsSingleton` on the Node
(`NodeArmingRuntime`) drives the boundaries on a timer and before the local reactions handler
accepts a fact; every applied boundary updates `camera_states.armed` and announces the ordinary
`camera-state-changed` / `camera-runtime-changed` signals so caches and watches reload. The last
executed boundary per subject is published upward as the replaceable `arming.execution` state
observation; Site never writes the mode back from it.

A Node's local rule handler (`VmsSingleton` in Node mode) owns its own database,
`POSTGRES_REACTIONS_DB` (migration `0000_init.sql` under `VmsSingleton/Grpc/migrations`), in the
same PostgreSQL as the Node's other databases; it never opens the map database. `AcceptFact`
atomically records the ingress fact, the condition state, its transition, an evaluation job and a
47g outbox row (`reaction.fact`, routed to the Site's map owner, where history and current state
are projected). `AcceptRetention`
does the same for an operation an adapter is about to send: `VmsOnvif` records the proposed
`RetainEvent` with a stable `delivery_key` (one per start and one per renewal), the episode UUID,
`LastSentAt` and the decision before sending, retries the same request on a lost/retryable
response, and completes the job with the outcome. Every write is idempotent by `delivery_key`; a
database failure answers `Unavailable` so the source retries the same key, and events are
processed in arrival order per camera so a clearing edge is never overtaken by a parallel start.
`VmsMap` projects `reaction.fact` into `reaction_history` always, and updates the current
condition (`reaction_condition`), alarm rows and journal events only for a fresh live-session fact
(`source_session_number == delivery_session_number` and the 47g session still live). A late
transition by sequence never overwrites a live contact, and a repeat leaves an operator's
acknowledgement in place; historical replay and an undefined freshness write history only and run
no physical reaction. A fresh device fact becomes a journal event (`sensor`, `relay` or
`device_state`) carrying its original event time and a deterministic id from the delivery key; a
fresh `alarm.fact` raises or clears the alarm through `AlarmStore`, and the projection derives no
second retention from the mirror. The `vmsreactions` outbox reaches the Site over 47g: the Node's
`VmsSingleton` serves it in-process to `NodeOutboundJournalLink` from the reactions database
(`ReactionsOutboundJournalSource`, same barrier/pull/ack semantics as the FS source) and the Site
gateway accepts the `vmsreactions` producer. VmsCfg marks each subscription's execution scope:
`local` only when the event, conditions and every action are computable on a Node and its targets
stay on that same node (`node:<server_id>` or `any_node`), otherwise `site_only` with an explicit
reason (relay/map action, cross-node, map-bound selector, unassigned camera, analytics
confidence, or the legacy layout); the mark is recomputed from current camera assignments. In the
manifest Site profile `EventRouter` skips `local` subscriptions because the Node's rule handler
already executed and recorded their actions; the admin GUI shows the scope and reason. Device
facts enter that journal before the bus: on a Node the integration SDK's
publisher commits every `device-event` and every snapshot part through `AcceptFact` before
publishing, and `VmsOnvif` assigns the epoch and per-part sequence before recording a transition,
recording it before it marks the transition published or hands it to its bounded queue. The
condition state keeps the key `(source, device, part_kind, token)`, its last contact and state,
and retires an old epoch on change instead of ordering epoch UUIDs; snapshots carry a separate
`snapshot_revision` and never duplicate a transition the event stream already recorded. BACnet
panels publish only snapshots, so `PanelPoller` compares each accepted snapshot with the stable
previous zone condition and emits the fire transition (`NORM`, `FIRE_ALARM`, `FIRE_PREALARM`,
`FIRE_FAULT`) before the snapshot; an unknown state or a vanished zone keeps the previous
condition and changes nothing.
