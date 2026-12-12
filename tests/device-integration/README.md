# device-integration bench

The `test_sensor` proof of D2: a manifest-driven kind created through the ordinary registry
contract appears on the map, moves through its declared states, raises an alarm, answers an
idempotent command through its adapter and is removed again — **without any kind-specific code in
VmsMap**.

## Running

From the repository root:

```bash
docker compose --profile app --profile test up -d
docker compose wait devicebench   # exits with the bench's own status
docker compose logs devicebench
```

The bench waits for VmsCfg to declare `test_sensor`, so it can start with the rest of the stack.
It needs `vmscfg`, `vmsmap` and `vmstestsensor` (with their Dapr sidecars), and speaks to them
only through its own sidecar's service invocation.

## What it checks

1. `ListDeviceKinds` declares `test_sensor`.
2. `CreateDevice` writes the device through VmsCfg's registry.
3. The canonical node appears in VmsMap, under the root, named after the device.
4. The `probe` part appears under it with `TEST_SENSOR_OK`.
5. The palette's three sources know the device: `ListDevices` returns it, `ListDeviceKinds`
   declares the kind `placeable`, and `GetDeviceNodes` finds the canonical node.
6. A placement is created and read back: `ListDevicePlacements` names the right device and space,
   `node_id` is the replica, `device_node_id` is the canonical node, and the row has no **camera**
   geometry (`height_m`, `heading_deg`, `hfov_deg`, `range_m`); `lat`/`lon` are the placement's own
   coordinates. `RemoveDevicePlacement` removes the row; a second placement stays until the device
   is deleted, which proves the cascade.
7. `ResolveIntegrationRoute` gives the adapter, and `set_value` moves the state to
   `TEST_SENSOR_OPEN`; repeating the same `request_id` returns the first result without
   re-executing.
8. `set_value` at the alarm threshold moves the part to `TEST_SENSOR_ALARM` and the canonical
   node into the aggregated `ALARM`.
9. `DeleteDevice` removes the subtree, the remaining placement and its space.

The bench passes a caller with `unrestricted = true`, so a rights mode that hides the tree from
anonymous callers does not turn the check into a false negative.
