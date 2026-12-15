# Device model: core, specialist subsystems and adapters

A camera is a **built-in device type of the platform**, not merely one of the equal integrations.
The platform keeps three levels of responsibility apart:

1. **Core VMS** — the universal device model: identity and lifecycle, create/delete/enable,
   configuration, states and events, placement on the map, rights, the common control surface,
   the integration registry and its instances.
2. **Specialist subsystems** — the camera subsystem (video pipeline, archive, PTZ, MediaMTX,
   stream profiles, recording/playback, camera analytics) and universal integrations (BACnet,
   alarms, radars, sensors, third-party devices). A specialist subsystem uses core infrastructure
   but does not duplicate core mechanisms, and is not required to fit inside the generic contract.
3. **Adapters and protocols** — ONVIF, RTSP, BACnet, Modbus and other ways to talk to hardware.

**The main principle.** ONVIF is one connection adapter, not the owner of the camera subsystem.
Video surveillance must not depend on whether a camera is connected over ONVIF, RTSP, a vendor API
or was added by hand. Universal infrastructure must not depend on camera specifics; specialist
subsystems must not duplicate core mechanisms. Camera RPCs, APIs and video specifics stay in the
camera subsystem and do not move into the generic contract just for uniformity.

## Who owns the `camera` kind

The definition of the `camera` kind belongs to the platform (the core), while `VmsOnvif` registers
the connection implementation for that kind over ONVIF. The manifest model currently keys a kind by
the pair `(kind, integration)` and cannot express "a platform kind description plus a connection
adapter" separately. So for now the `VmsOnvif` manifest is the **technical carrier** of the
`camera` kind description for integration `onvif`, not the owner of the camera model.

The camera model stays core-owned: `config_storage: typed`, `CameraLifecycleHandler` and the typed
camera configuration schema in VmsCfg. Its lifecycle is not bound to ONVIF. Adding a second camera
connection adapter needs an explicit platform decision — do not duplicate the kind description per
adapter. Rebuilding the manifest registry is a separate job.

The `builtin` manifest flag is a placeholder marker — a core-owned integration with no adapter
process to probe — not a statement that a camera belongs to the core. The first live registration
replaces the placeholder manifest (`builtin` becomes false) and turns the node's projected instance
into a `registered` fact; the camera type stays core-owned through typed configuration and its
lifecycle handler.

## What `features` mean

Manifest `features` are the baseline set the adapter/kind can handle. They are not a fact about a
particular device. Actual device capabilities are per-device facts: `ProbeDevice` and `GetObjects`
return only features confirmed for that device. The contract's `repeated string` has no "unknown"
versus "unsupported" distinction, so an empty list means **unconfirmed**, not unsupported. Do not
copy the kind's manifest feature list into a per-device answer; declaring `ptz` for a camera that
does not support it would be a false promise.

Current `VmsOnvif` note: `DeviceIdentityCache.Features` holds the kind's descriptor features, not
confirmed per-device capability, so the adapter's `ProbeDevice` and `GetObjects` return an empty
feature list until a real per-device source exists.

## Health and active devices

`HealthResponse.active_devices` in the current contract is the number of cameras known to the last
successful discovery sweep on this node (configured cameras), not the number reachable right now.
Losing one camera does not make the adapter unhealthy; `Health.Ok` describes the adapter process.
`DeviceIdentityCache.ForgetNotIn` drops cameras that are no longer configured.

## Boundaries in code

- The generic contract covers registration, configuration identity, states/events, placement,
  rights, commands and health. It does not carry video streams, archive, PTZ or analytics.
- Camera RPCs and the camera pipeline stay in the camera subsystem; do not move camera-specific
  APIs into the universal contract.
- `VmsOnvif` uses the SDK's registration-only extension (`AddVmsIntegrationRegistration`): its
  camera pipeline has its own configuration subscription and does not need the generic device
  source polling every device.
