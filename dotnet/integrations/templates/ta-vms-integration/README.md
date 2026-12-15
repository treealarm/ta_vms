# Writing a device integration adapter

This directory is a `dotnet new` template for a ta_vms device integration. It generates a working
adapter — a manifest, the `DeviceIntegration` contract, a sample poller that publishes snapshots and
answers commands, a Dockerfile, a Dapr run file and contract tests — and leaves the protocol code to
you.

The paths below assume the template is installed from this checkout and the adapter is generated
under `dotnet/integrations/`, next to the other adapters. That keeps the SDK project references valid. Building
an adapter outside this checkout needs packaged SDK assemblies; that distribution is not part of D6
(see `docs/future_plans/41-integration-sdk-distribution.md`).

## What an integration is

- **`integration_id`** names the way you connect: `onvif`, `bacnet`, or your own `acme`. One adapter
  declares one integration, though it may declare several kinds.
- **`kind`** names the device in the domain: `camera`, `fire_panel`, `acme_sensor`. A kind is not a
  protocol; the same kind may be served by two integrations.
- **An instance** is the pair `(integration_id, app_id)`: one Dapr address serving a set of devices.
  Replicas of one process share the `app_id`; different `app_id`s are different instances. VmsCfg
  assigns each device to an instance and routes commands there.
- **VmsCfg** owns identity, configuration and the lifecycle. **VmsMap** owns the node, its parts,
  states, alarms, rights and placement. **The adapter** owns the connection to the equipment: it
  reads the configuration, polls the device, publishes snapshots and executes commands. It never
  touches a database, the map or rights.

## Local development

### 1. What you need

- .NET 10 SDK.
- Docker with the ta_vms dev stack, or the services started by `scripts/dev-up.sh`.
- Dapr CLI (`dapr init` once), for a sidecar next to the adapter.
- This checkout, with the template directory present.

### 2. Generate the adapter

From the repository root:

```sh
dotnet new install dotnet/integrations/templates/ta-vms-integration

dotnet new ta-vms-integration \
  -n Acme.Integration \
  -o dotnet/integrations/Acme.Integration \
  --integration acme \
  --kind acme_sensor \
  --port 5160
```

| Option | Meaning |
|---|---|
| `-n`, `--name` | Project and namespace name; also the project file and assembly. |
| `--integration` | `integration.id` in the manifest and `IntegrationHost.IntegrationId`. |
| `--kind` | `kinds[0].kind` in the manifest and `IntegrationHost.Kind`. |
| `--port` | The app port in the generated `dapr.yaml`; the process still reads `INTEGRATION_PORT`. |
| `--sdkRoot` | Path from the service project to `dotnet/integrations/`; default `..` for `-o dotnet/integrations/<Name>`. |
| `--sdkRootTests` | The same for the `Tests` project; default `../..` (also `dotnet/integrations/`). |

Add both projects to the solution (the second one is inside `Tests/`):

```sh
dotnet sln dotnet/ta_vms.sln add \
  dotnet/integrations/Acme.Integration/Acme.Integration.csproj \
  dotnet/integrations/Acme.Integration/Tests/Acme.Integration.Tests.csproj
```

### 3. SDK references

The generated `.csproj` files use `ProjectReference` to:

- `dotnet/integrations/VmsIntegration.Contracts` — the SDK: `AddVmsIntegration`, `IntegrationDeviceSource`,
  `IDeviceStatePublisher`, the generated `DeviceIntegration` and `CfgService` clients;
- `dotnet/integrations/VmsIntegration.Testing` — in the test project only: `FakeCfgHost`,
  `AdapterContractTests` and `AdapterUnderTest`.

There is no NuGet package yet. If you copy the project to another checkout, point `--sdkRoot` and
`--sdkRootTests` at that checkout's `dotnet/integrations/` directory.

### 4. What was generated

| File | Change it? |
|---|---|
| `Program.cs` | Rarely. It requires `APP_ID`, `INTEGRATION_PORT`, `DAPR_CFG_APP_ID`, `PUBSUB_NAME` and stops without one. |
| `IntegrationHost.cs` | Rarely. Kestrel, gRPC, DI, the manifest path and the SDK options. |
| `IntegrationService.cs` | Yes. `ValidateConfig` follows your manifest; the `Execute` switch is where your commands go. Keep the deduplication around it. |
| `SampleDeviceRegistry.cs` | Yes. Replace the sample model with your protocol's device model; keep `Apply`, `Snapshot` and `Part` semantics — or replace them and the poller together. |
| `SamplePoller.cs` | Yes. Replace the timer read with your protocol poll; keep the envelope, the per-device snapshot and the event-then-snapshot change. |
| `manifest.yml` | Yes. It is the contract with VmsCfg, the GUI and the map. |
| `Dockerfile` | Rarely. It builds from the checkout root; adjust the `COPY` paths if you move the project. |
| `dapr.yaml` | For local runs. Sidecar ports are examples; keep them unique if you run several adapters. |
| `Tests/ContractTests.cs` | Keep. It is the contract-wide test set. |
| `Tests/IntegrationServiceTests.cs` | Extend. It checks the sample's own semantics and the device-source outage. |

### 5. The manifest

`manifest.yml` is the only declaration of what your adapter offers. It carries no free text — only
i18n keys — and it cannot grant rights, raise alarms or place anything on the map.

- **`integration`** — `id`, `api_version`. `api_version` is the contract version between the core and
  independently built adapters; a removal or a semantic change needs a new one.
- **`kinds[]`** — `kind`, `title_key`, `icon`, `container`, `config_storage`,
  `config_schema_version`, `connection_loss_state`, `identity`, `config`, `features`,
  `capabilities`, `extensions`, `states`, `object_types`, `map`, `commands`.
- **`identity`** — `server` (VmsCfg generates an id), `caller` (the client supplies it; the camera
  path), or `uuid5` (VmsCfg derives it from the listed config fields with a fixed namespace). Fields
  listed there are immutable on update.
- **`config`** — `name`, `type` (`string`, `integer`, `boolean`, `enum`), `required`,
  `default_value`, `enum_values`, `editable_on_update`, `pattern`, `min`, `max`. VmsCfg rejects
  unknown fields, wrong types, patterns and ranges; it does not interpret your semantics.
- **`states`** — a code and a class (`normal`, `info`, `warning`, `alarm`). The class is the only
  thing you say about alarm-ness; VmsMap assigns the colour and aggregation. Do not declare the
  common connection states: the core owns `UNKNOWN`, `CONNECTED`, `DISCONNECTED`, `OFFLINE`,
  `DISABLED`. A kind chooses only `connection_loss_state`.
- **`object_types`** — the part kinds under the device. `parent_token` in a snapshot nests a part
  under another (`fire_panel → zone → loop`); without it the part is a child of the device.
- **`commands`** — `id`, `title_key`, `idempotent`, typed `params`, `timeout_seconds`. Only declare
  commands you can execute; the GUI draws them from this descriptor.
- **`capabilities`** — optional contract modules (`ptz`, `video_stream`, `analytics`, `discovery`,
  …) with a version. Declare only what you implement. An unknown capability does not break
  registration, but it gives no functionality.
- **`extensions`** — your own data channels (`radar.tracking`, …). The core stores the declaration
  and does not interpret the data; you need your own handler.
- **`map`** — `placeable`; `children_placeable` is accepted but not used by the palette yet.
- **`config_storage`** — `generic` writes `device_config` (a JSON object checked against `config`);
  `typed` exists only for a core-owned kind and is rejected for a new one.

### 6. The contract

`DeviceIntegration` has six RPCs. The adapter answers five of them for every registered kind;
`Discover` is required only when the manifest declares the `discovery` capability.

| Method | What it means |
|---|---|
| `ValidateConfig` | A diagnostic check of a configuration, not a gate. VmsCfg's descriptor check decides whether the configuration can be saved; an unavailable adapter must not block creation. |
| `ProbeDevice` | An on-demand read for diagnostics and reconciliation. It does not replace snapshots. |
| `GetObjects` | The part hierarchy when there is no snapshot. |
| `ExecuteCommand` | Run a command after the core has checked rights. |
| `Discover` | Candidates for creation; fields only, never an id. Only with the capability. |
| `Health` | Liveness of the process, active devices, the last error and invalid configurations. |

**Deduplication is part of `ExecuteCommand`.** Store the answer for at least five minutes keyed by
`(device_id, request_id)`; a retry with the same id returns the stored answer and does not perform
the action again, even if the parameters differ. An adapter that cannot do this does not declare
commands. `request_id` identifies the attempt; the command and its parameters do not. An empty
`request_id` is refused: without it the adapter cannot tell a retry from a new command, so it must
not perform the action unguarded. The sample uses `TimeProvider` and a five-minute window; replace
the clock only in tests.

### 7. Reading devices

`IntegrationDeviceSource` (registered by `AddVmsIntegration`) is the read side:

- it pages `ListDevices` with `integration = <integration id>` and `instance_app_id = <APP_ID>`, then
  reads each `GetDevice`; a device is visible only to the instance it is assigned to;
- it subscribes to `device-config-changed` with the same name; the event is only a signal, so the
  source re-reads the registry;
- it polls on `DevicePollInterval` as the backstop for a lost message;
- `IntegrationDevice` carries the `DeviceSummary` (`Enabled`, `Generation`, `ConfigRevision`,
  `Name`, `ContainerId`) and the generic configuration `Struct`.

If VmsCfg is unreachable, the last successful set stays current, `Changed` is not raised and an
empty or partial answer is never applied. This is a preserved state, not a claim that the
configuration is fresh: keep publishing your hardware readings with the last known
`Generation`/`ConfigRevision`, and let VmsMap's gate compare the revision with its catalog. A device
is removed only when a successful read no longer lists it.

A disabled device (`Enabled = false`) is not polled and its commands are refused.

### 8. Publishing snapshots and events

`IDeviceStatePublisher` sends two topics in the envelope VmsMap reads:

- **`device-snapshot`** — `{ kind, device_id, reachable, observed_at, epoch, generation,
  config_revision, features, parts[] }`, where each part has `kind`, `token`, `name`, `state`,
  `parent_token` and `present`. Publish the whole device on every poll (`reachable = false` when it
  does not answer); a snapshot is how corrupted or missed events are repaired.
- **`device-event`** — one transition on one part, with `seq` inside the publisher's epoch. The
  publisher assigns the epoch and the sequence; `observed_at` is your time.

Rules the map relies on:

- **A snapshot never creates a device.** The node comes from VmsCfg's registry; a snapshot for an
  unknown device, a disabled one, an old generation or a revision older than the catalog's is
  dropped. Publish only devices the registry listed.
- **Do not infer deletion from a failed read.** Losing the connection is `connection_loss_state`
  (`OFFLINE`/`DISCONNECTED`), not a removal.
- **Parts are static.** A part that disappears from the snapshot is marked absent and gets a fault
  alarm; its history stays. Dynamic things (radar tracks, access-control cards) belong in an
  extension channel, not in `parts`.
- **Features** are the actual set this device reports, not the kind's promise.
- **A transition is captured when the command runs.** `IntegrationService` raises `StateChanged`
  with an immutable `DeviceTransition` (state, `Generation`, `ConfigRevision`) while its command
  gate is held; `SamplePoller` only queues it and publishes the queue in order. Reading the
  device's state again at publication time would let the next command rewrite the transition and
  lose an alarm. Keep publishers out of the `StateChanged` handler.
- **A failed event stays queued.** The poller removes a transition only after its `device-event`
  was published. A failure leaves it at the head of the queue, retries after a short pause, and
  later transitions wait behind it, so ordering is preserved. Cancellation during that pause stops
  the poller without publishing or dropping the transition.

### 9. The sample flow

1. VmsCfg registers `acme`/`acme_sensor`; `ListDeviceKinds` and Admin → Integrations show it.
2. You create a device in Admin → Devices (`label`, `value`). The registry assigns it to the
   adapter instance; the map creates the canonical node on the next resync.
3. `IntegrationDeviceSource` reads it; `SamplePoller` publishes a snapshot with one `sensor` part
   and `SAMPLE_OK`.
4. The `set_value` command changes the reading; `IntegrationService` raises `StateChanged` with the
   captured transition, and the poller publishes `device-event` from that transition, then a
   snapshot. At `value >= 500` the state is `SAMPLE_ALARM`.
5. `SampleDeviceRegistry` reads `value` from the configuration only when the device is first seen;
   later configuration updates keep the runtime value. A real adapter would read it from the device.

### 10. Run and debug locally

Export the four required variables (the sample values):

```sh
export APP_ID=acme-integration
export INTEGRATION_PORT=5160
export DAPR_CFG_APP_ID=vmscfg
export PUBSUB_NAME=orderpubsub
export DAPR_HOST_IP=127.0.0.1   # this machine has several interfaces; keep mDNS unambiguous
```

Start the sidecar and the app from the generated directory:

```sh
cd dotnet/integrations/Acme.Integration
dapr run -f .
```

`dapr.yaml` starts `dapr run` with `app-id acme-integration`, `app-port 5160`, `app-protocol grpc` and
the sidecar ports 3620/19047. If you run the adapter inside the ta_vms dev stack instead, declare
the sidecar in the root `dotnet/dapr.yaml` (see “Production deployment”) and start the app from the
debugger.

Check that it registered:

- `Admin → Integrations` lists `acme` with the instance `acme-integration`, its version and health;
- `Admin → Devices` → “+” offers `Acme sensor` (the key `deviceKind.acme_sensor` falls back to the
  id if you have not added translations);
- create a device, open it and run `ping` and `set_value` from its command cards;
- the log shows registration, the first poll and any publication errors.

Typical failures:

| Symptom | Cause |
|---|---|
| Process exits immediately | One of the four environment variables is missing. |
| Registration refused, process exits | The manifest is invalid, or `api_version` is not supported. Look at the log; the SDK does not retry a refused manifest. |
| Registration keeps retrying | VmsCfg is not reachable through Dapr; check the sidecar and `DAPR_CFG_APP_ID`. |
| Device is not polled | It is assigned to another instance, is disabled, or its `instance_app_id` filter differs. |
| `UNAVAILABLE` on a command | No live instance, or the route is unresolved; check Admin → Integrations. |
| A command is refused with `request_id is required` | An out-of-band caller reached the adapter without an id; web_srv always generates one, so the normal path does not. |
| A snapshot is ignored | The device is unknown to the map, disabled, or the snapshot's generation/revision is old. |

### 11. Contract tests

```sh
dotnet test dotnet/integrations/Acme.Integration/Tests/Acme.Integration.Tests.csproj
```

`ContractTests` inherits `AdapterContractTests` and checks registration, heartbeats, re-registration
after a lost `NotFound`, every required method's structure and `Discover` when declared. The sample's
own tests check deduplication (including the side effects), the refusal of an empty `request_id`,
the disabled device, the generation and revision in a snapshot, a VmsCfg outage, and that a
transition keeps the state it caused even when another command follows immediately. Extend them
with your protocol's semantics; do not weaken the contract set.

The smoke check of the template itself, from the repository root:

```sh
tests/device-integration/check-template.sh           # generate, build, test, clean up
tests/device-integration/check-template.sh --docker  # also build the image and remove it
```

## Production deployment

### 12. Compose: the service and its sidecar

The adapter is an ordinary app-profile service. Add a pair to `docker-compose.yml` (or your
installation's compose), modelled on `vmstestsensor`:

```yaml
  acme-integration:
    profiles: [app]
    build:
      context: .
      dockerfile: dotnet/integrations/Acme.Integration/Dockerfile
    env_file:
      - .env
    environment:
      APP_ID: acme-integration
      INTEGRATION_PORT: ${ACME_INTEGRATION_PORT}

  acme-integration-dapr:
    profiles: [app]
    image: "daprio/daprd:latest"
    command:
      - "./daprd"
      - "-app-id"
      - "acme-integration"
      - "-app-port"
      - "${ACME_INTEGRATION_PORT}"
      - "-app-protocol"
      - "grpc"
      - "-dapr-http-port"
      - "3620"
      - "-dapr-grpc-port"
      - "19047"
      - "-dapr-internal-grpc-port"
      - "19048"
      - "-dapr-listen-addresses"
      - "0.0.0.0"
      - "-components-path"
      - "/components"
    volumes:
      - "./init_files/dapr_components/docker:/components"
    network_mode: "service:acme-integration"
```

Add `ACME_INTEGRATION_PORT` to `.env` (and to every launch configuration that starts the service).
The sidecar ports must be unique in the deployment.

### 13. Environment and ports

| Variable | Meaning |
|---|---|
| `APP_ID` | The instance's Dapr app id, e.g. `acme-integration`. It is part of the routing key with `integration_id`. |
| `INTEGRATION_PORT` | The adapter's gRPC port; the app listens on loopback only, the sidecar shares its network namespace. |
| `DAPR_CFG_APP_ID` | The Dapr app id of VmsCfg, normally `vmscfg`. |
| `PUBSUB_NAME` | The pub/sub component, normally `orderpubsub`. |
| `DAPR_HTTP_PORT`, `DAPR_GRPC_PORT` | Supplied by the sidecar; the SDK's Dapr client reads them. |

Every one is required and the process throws on startup without it. Do not add a silent default.

### 14. Profiles

- `profiles: [app]` — a product or development service that belongs to the normal stack.
- `profiles: [test]` — a dev fixture, like `vmstestsensor`, that must not start with
  `docker compose --profile app up`.

A product adapter belongs in the deployment's `.env` and compose; a fixture does not.

### 15. `.sln`, launch and tasks

For work inside this repository:

- add the service and its tests to `dotnet/ta_vms.sln`;
- add a `.vscode/launch.json` configuration with `APP_ID`, `INTEGRATION_PORT`, `DAPR_CFG_APP_ID`,
  `PUBSUB_NAME`, `DAPR_HTTP_PORT` and `DAPR_GRPC_PORT`, following `VmsTestSensor (.NET)`;
- add `prepare:<name>`, `dapr:<name>:start` and `dapr:<name>:stop` tasks to `.vscode/tasks.json`,
  following the `vmslogger` pattern;
- add the sidecar to `dotnet/dapr.yaml` with its ports.

A generated adapter outside this repository has its own `dapr.yaml` and needs no ta_vms launch
configuration.

### 16. A product adapter in `../ta_install`

The deployment repository is separate, and “no core changes” does not mean “no installation
changes”. For a product adapter:

- add the image-based service and its Dapr sidecar to `../ta_install/docker-compose.yml`;
- add the port and `APP_ID` to `../ta_install/.env`;
- add the image pair to `../ta_install/scripts/push-images.sh`;
- add the service to `../ta_install/windows/config/services.json` if it ships on Windows;
- add the service and sidecar ports to the Windows supervisor's manifest and, if it is a node
  service, to `docker-compose.distributed.yml`.

### 17. Product adapter versus dev fixture

| | Product adapter | Dev fixture |
|---|---|---|
| Image | `treealarm/<name>` | none, or a dev-only build |
| Compose profile | `app` | `test` |
| `ta_install` | yes | no |
| Windows `services.json` | yes, if it ships there | no |
| Registration | always, in every installation | only when the test profile is up |

## Limitations

- The SDK is a `ProjectReference` in this checkout, not a NuGet package; a new adapter is generated
  under `dotnet/`. Packaging the SDK and the template is `docs/future_plans/41`.
- `config_storage: typed` is for the core-owned camera only. Every other kind uses `generic`.
- The `secret` field type is declared but its semantics (write-only, return, encryption) are not
  defined; do not build a manifest-driven kind on it yet.
- `VmsOnvif` is the built-in camera adapter; it registers on `DeviceIntegration` through the SDK's
  registration-only extension and keeps its own camera pipeline and configuration subscription.
- Dynamic registration does not remove the deployment entries: a new adapter still needs its
  compose, `.env`, Dapr and (on Windows) supervisor rows.
