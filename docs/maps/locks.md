# Locks on the map

> Part of [Maps & plans](../maps-and-plans.md): the model and where things live are there.

The map's writers use PostgreSQL **transaction-scoped advisory locks**: a key is held until the
transaction commits or rolls back, is re-entrant inside its own transaction, and protects nothing
outside one. This file is the matrix behind them: which operation takes which key, which invariant
the key holds, and what the schema already holds on its own. It is the reference `MapLocks` points
at; a change that writes `ta_map` without landing here is incomplete.

## The locks and the order

All keys are taken in one total order:

```
device-node:{sourceKind}:{sourceId} → camera-state → device-placement:{deviceId} → alarm →
device-diagram:{sourceKind}:{sourceId} → hierarchy
```

The order is a correctness rule, not a convention. Advisory locks on different keys do not
conflict, so a writer that takes two of them in the reverse order of another writer deadlocks; the
total order makes every path that shares a prefix safe. Not every pair is taken together today, but
the order answers the question for any pair without a separate argument. `MapLockTests` enforces the
structure: raw `pg_advisory_xact_lock` appears only in `MapLocks`, every method takes the keys it
uses in this order, `hierarchy` is taken only in `MapDb`, and `DemoSeeder` takes the map locks before
its first map write.

| Lock | Scope | Invariant it protects | Owner | Guarded by |
|---|---|---|---|---|
| `ta_map_device_node:{sourceKind}:{sourceId}` | one device | The cursor a snapshot or event is compared against and the rows it writes are one step: two messages of one device cannot overtake each other, so the older observation never lands last. It is also the history barrier: removal records the device's nodes in `device_history_subject` and deletes them under this lock, and `DeviceHistoryGate` rejects history writes when the device has no live node. The history purge takes the same lock and waits while a live node remains, so no writer can add a row during or after the purge. | `GenericDeviceTranslator` (snapshot and event), `DeviceHistoryGate` (all history writers and removal), `PurgeDeviceHistoryBatch` | `DeviceSnapshotRacePostgresTests.AnOlderSnapshotWaitsForTheDeviceLockAndIsDropped`; `DeviceNodeTests.RemovingADeviceRecordsAndAccumulatesItsHistorySubject`; `DeviceNodeTests.AHistoryWriterDropsEventsAndAlarmsForADeviceInTheTrash`; `DeviceHistoryPurgePostgresTests.PurgeWaitsUntilTheDeviceNodeIsRemoved` |
| `ta_map_camera_state` | whole deployment | An object's state set is read and replaced as one value; a state transition plus its counters are ordered; a node with `owner_id` is not created while the removal of that owner is reading what it owns. | `ObjectStateWriter.MutateAsync`; `AlarmStore.BeginAsync` takes it for a transition; `SpatialDb.UpsertPlacementAsync` for the picture it creates | `MapLockTests`; `PostgresTests.AnAlarmOnALeafReachesTheRootAndClearsAgain`; `PlacementRacePostgresTests.APictureCreatedWhileItsOwnerIsRemovedWaitsForTheCameraStateLock` |
| `ta_map_device_placement:{deviceId}` | one device | One picture of a device per canvas (the canvas is derived, so the schema cannot say it); the reference picture and, for a camera, its bearing change together; a device-reported move writes the picture that is the reference at the time. | `SpatialDb.UpsertPlacementAsync` (after `camera-state`), `RemovePlacementAsync`, `MoveReferencePointAsync` | `MapConcurrencyPostgresTests.TwoPlacementsOnOneCanvasLeaveOnePicture`; `PlacementRacePostgresTests.ADeviceReportedMoveWaitsForThePlacementsOwnLock` |
| `ta_map_alarm` | whole deployment | Recomputing `alarm_states` over the ancestors' closure is not interleaved with a state write or a tree write. | `StatesUpdateService` (the aggregation) | `AlarmStorePostgresTests.TwoReplicasRaisingTheSameConditionMakeOneRow`; `PostgresTests.RepeatingTheSameStateKeepsTheCounters` |
| `ta_map_device_diagram:{sourceKind}:{sourceId}` | one device | Reconciliation, placement, binding and removal of one device's diagrams exclude each other; a diagram never outlives the device. | `DeviceDiagramService` | `DeviceDiagramServiceTests.RemovingTheCameraTakesTheDiagramWithIt`; `DeviceDiagramServiceTests.BindingTheSameDiagramAgainChangesNothing` |
| `ta_map_hierarchy` | whole deployment | The tree is read and written as one: no cycle, an existing parent and owner, one move at a time. | `MapDb.UpdateHierarchyAsync` | `MapConcurrencyPostgresTests.TwoOppositeMovesCannotCloseACycle` |
| `DemoInstallKey` (`0x74615f64656d6f31`, `"ta_demo1"`) | whole deployment | Installing or removing the demo world happens once for the whole deployment. **Not one of the five map locks**; it is a one-time install gate, not an integrity lock of the map. | `DemoSeeder` | `MapLockTests.TheDemoSeederTakesTheMapLocksBeforeItWrites`; `DemoSeederPostgresTests.TheInstallDerivesTheFlagOnlyFromTheCommittedWorld` |
| `node_executable_slice` with `hashtext(serverId)` | one node | The revision check and the insert of an immutable executable slice are one step: two replicas publishing the same revision never hand out different bytes. **Not one of the five map locks**; it guards a per-node CAS slot of the 47d slice API. | `NodeExecutableSlice.PublishAsync` | `NodeExecutableSlicePostgresTests` |

Why each edge exists:

- **`device-node` first.** A device's rows are read — for the cursor the message is compared
  against — before the states it changes are written; both message paths take this key before
  `camera-state`, so a snapshot and an event of one device share one prefix.
- **`camera-state` next.** A transition changes the state set and then the alarm counters; taking
  the state key before the alarm key keeps that prefix identical in `ObjectStateWriter` and
  `AlarmStore`.
- **`device-placement` before `alarm`.** Removing a picture deletes a node and recomputes the alarms
  of the space it stood in, in the same transaction (`RemovePlacementAsync`).
- **`alarm` before `device-diagram` and `hierarchy`.** Diagram work creates and moves nodes and then
  recomputes alarms; tree writers (`MapUpdateService`) already hold `alarm` when they take
  `hierarchy`.
- **`hierarchy` last.** Only `MapDb.UpdateHierarchyAsync` takes it, and it may be reached from paths
  that already hold every earlier key. No writer takes it before any of them.

Keys are taken with `pg_advisory_xact_lock(hashtext(name))`: the one-argument `bigint` form
(`objsubid = 1` in `pg_locks`). `hashtext` is 32-bit, so an unrelated key can collide and serialise
two writers that did not need to wait; that costs throughput, never correctness. A key set is
acquired through `MapLocks` only, and a caller that joins an outer transaction may take the same key
again — it is the same lock. `MapLocks` refuses to take a key when no transaction is open: an
advisory transaction lock taken outside one is released by its own statement and protects nothing.

## Why the keys are not finer

A per-object `camera-state` would let independent objects stop waiting for each other. The writers
that hold it include the batch paths: `RemoveSubtreeAsync` computes the subtree plus the replicas it
owns, `AcknowledgeSubtreeAlarms` walks a subtree, and the device diagram lifecycle touches a
device's node, its parts and their replicas. In each, the set of objects is known only after a read,
and that read itself has to be serialised with the writers that can add to the set — that is what
the lock is for. Acquiring a per-object set "ahead" is therefore not possible without a second read
and a re-check, or a shared/exclusive gate over a dynamic set; both are more machinery than one key.

A mixed scheme does not help: advisory keys on different names do not conflict, so a batch path
holding the global key and a single-object path holding `ta_map_camera_state:{objectId}` exclude
nothing (`MapLockTransactionTests.TheGlobalCameraStateKeyDoesNotConflictWithAPerObjectKey`). The
global key therefore stays for every writer, not only for the batch ones.

A placement write is one of them: it creates a picture whose `owner_id` names the camera's node, and
that is the set a removal reads under `camera-state`, so `UpsertPlacementAsync` takes the global key
before the camera's own. The device-reported move does not — it moves a picture that already exists,
takes only the camera's key, and is the placement path that runs at device rate.

`alarm` and `hierarchy` have the same shape. The alarm aggregation is over the ancestors' closure,
which is a read of the tree; a cycle is a property of the whole tree. Both are event- or
configuration-rate paths, not per-camera hot paths, so one key is affordable. `device-diagram` is
device-scoped and stays: under the global `camera-state` it is redundant as a second guard, but it
is the key that would carry the device's exclusion if `camera-state` were ever narrowed, and it
costs one round trip per diagram change. The decision reopens with a concrete protocol, not by
adding half of one.

## The operations

`Read set` and `Write set` name the tables, not every column. `Database protection` says what the
schema holds without the advisory lock; an empty protection column means the application is the only
guard. `Transaction` describes where the lock is taken relative to the transaction; every lock is
taken inside one.

| Operation | Read set | Write set | Invariant | Database protection | Advisory lock | Transaction | Test |
|---|---|---|---|---|---|---|---|
| `UpdateObjects` (gRPC, web `MapAdmin`) → `MapUpdateService.UpdateObjects` | `objects` (current parents, tree rules) | `objects`, `alarm_states` | The tree has no cycles; a parent and an owner exist; the ancestors' counts are recomputed. | PK; `parent_id` and `owner_id` have no FK by design | `alarm` → `hierarchy` | gRPC opens one; the service opens one when called alone | `MapConcurrencyPostgresTests.TwoOppositeMovesCannotCloseACycle`; `PostgresTests.MovingAnAlarmedNodeRecomputesBothParents` |
| `UpdateProperties` | `objects`, `properties` | `objects` (parent, owner and name unchanged), `properties` | A property write never moves the node. | PK; `properties.object_id` FK cascade | `hierarchy` | gRPC opens one | — |
| `UpdateFigures` (web editor) → `MapUpdateService.UpdateFigures` | `objects` (tree rules) | `objects`, `properties`, `geo_objects`, `track_points`, `alarm_states` | A figure and its tree row describe one object; the ancestors' counts are recomputed. | PKs; geometry FKs cascade | `alarm` → `hierarchy` | gRPC opens one; the service opens one when called alone | `PostgresTests.MovingAnAlarmedNodeRecomputesBothParents` |
| `DeleteObjects` → `SpatialDb.RemoveSubtreeAsync` | Subtree CTE; replicas by `owner_id`; `device_placement`, `camera_geometry`, `landmark`, observations, `device_diagram*` | `objects` plus cascades: states, alarms, events, tracks, rights, geometry, diagrams, placements; `alarm_states` | Exactly the subtree plus the replicas it owns goes; no row keyed to a removed node survives. | `ON DELETE CASCADE` on every side table; `parent_id` and `owner_id` have no FK, so the set is computed in SQL | `camera-state` → `alarm`; `device-diagram` is not taken — covered today by the global `camera-state` (H8 in the plan) | Own transaction; locks before the first read, because the replica set is read after them | `MapRemovalPostgresTests.TheRemovalWaitsForTheMapLocksBeforeItReads`; `…ACopyCreatedWhileItsOwnerIsRemovedDoesNotOutliveIt`; `PostgresTests.DeletingANodeRemovesEverythingKeyedToIt` |
| `CreateReplica` | Owner and parent nodes, rights, replica names, the owner's properties and visual | `objects`, `properties`, `visual`, `alarm_states` | A replica exists only for a live owner and shows its values. | PK; `owner_id` has no FK | `camera-state` → `alarm` → `hierarchy` | Own transaction; locks before the reads | `MapRemovalPostgresTests.ACopyCreatedWhileItsOwnerIsRemovedDoesNotOutliveIt` |
| `UpdateStates` (gRPC) → `StatesUpdateService.UpdateStates` | Owner map, `object_states` and values, `object_state_descriptions`, `alarm_states` | `object_states`, `object_state_values`, `alarm_states` | The DTO is the full state set, not a delta; the counters reflect it. | PK on `object_states.id`; values cascade; no unique on `(object_id, state)` | `alarm` only; in-process writers hold `camera-state` through `ObjectStateWriter` | Own transaction unless an adapter already opened one | `StateContractPostgresTests.UpdateStatesReplacesTheFullSetAndTheCountersFollow`; `PostgresTests.AnAlarmOnALeafReachesTheRootAndClearsAgain` |
| `UpdateStateDescriptions` | `object_state_descriptions`, every `object_state_values` row, `alarm_states` | Descriptions, `alarm_states` | Changing the `alarm` flag changes which objects alarm and every affected count. | `state` UNIQUE | `alarm` | Own transaction, opened before the lock | `StateContractPostgresTests.ChangingTheAlarmFlagRecomputesTheCounters` |
| Alarm transitions (`Raise`/`Acknowledge`/`Close`/`AcknowledgeSubtree`) | The alarm row `FOR UPDATE`; states; `device_node`; `device_history_subject`; alarm definitions | `alarms`, `object_states` and values, `alarm_states`, `events`, `map_outbox` | One open alarm per `dedup_key`; the transition, state, journal and outbox commit together; a device in the trash admits no transition or history row. | PK; CHECKs on source and status; no unique on `(object_id, dedup_key, status)` — the lock and `FOR UPDATE` provide it | `device-node` (via `DeviceHistoryGate` for device objects) → `camera-state` → `alarm` → the alarm row `FOR UPDATE` | Own or joined; the locks are taken even when an outer transaction exists | `AlarmStorePostgresTests.TwoReplicasRaisingTheSameConditionMakeOneRow`; `…AnAckRacingARaiseKeepsTheAlarmRowAndItsState`; `…ARaiseWritesTheRowAndTheStateInOneTransaction`; `DeviceNodeTests.AHistoryWriterDropsEventsAndAlarmsForADeviceInTheTrash` |
| Device diagrams (`Attach`/`Bind`/`Unbind`, reconciliation) | `device_diagram`, types and their regions and parts, `objects`, `device_placement` | `objects`, `diagrams`, `device_diagram*`, `alarm_states` | One canonical diagram per device and slot; replicas follow the template; the diagram goes with the device. | `device_diagram` UNIQUE `(source_kind, source_id, slot)`; `device_diagram_parts` uniques; FKs cascade | `camera-state` → `alarm` → `device-diagram` | Own transaction unless joined; a settled reconciliation takes no lock | `DeviceDiagramServiceTests.RemovingTheCameraTakesTheDiagramWithIt`; `…BindingTheSameDiagramAgainChangesNothing`; `…ADeviceThatAlreadyHasADiagramForThisViewIsRefused` |
| A device is removed → `DeviceNodeService.RemoveDeviceAsync` | Markers by `owner_id`, `device_node`, `device_diagrams`, `device_placement`, observations; `device_history_subject` | The same rows, `objects`, `alarm_states`, `device_history_subject` | No row of the device survives in the tree: nodes, replicas, diagrams, placements, observations. Its object ids are accumulated in `device_history_subject` before the node rows go, so the journal and closed alarms stay readable and purgeable; no history writer can add a row once the device is gone. | FKs cascade; `owner_id` has no FK; subject PK `(source_kind, source_id, object_id)` | `device-node` → `camera-state` → `alarm` → `device-diagram` | Own transaction; locks before the reads and before the subject write | `DeviceNodeTests.DeletingACameraRemovesItsParts`; `DeviceNodeTests.RemovingADeviceRecordsAndAccumulatesItsHistorySubject`; `DeviceDiagramServiceTests.RemovingTheCameraTakesTheRepresentationsOfItsDiagram` |
| A camera is changed/ensured → `DeviceNodeService.EnsureCameraAsync` | `objects` (name, parent), `device_node` | `objects`, `device_node` | The canonical node stands under its server; its name is VmsCfg's. | PK; `device_node.object_id` FK cascade | `hierarchy`, only when the node actually changes | Own transaction when called alone | `SpatialPostgresTests.ANewCamerasNodeIsWrittenBeforeItsRegistryRow` |
| Spaces, plans and landmarks (`UpsertSpaceAsync`, `SavePlanAsync`, `SetPlanCornersAsync`, `RemovePlanAsync`, `UpsertLandmarkAsync`, `RemoveLandmarkAsync`, `SetObservationsAsync`) | `spaces`, `objects`, `files`, `geo_objects` | `spaces`, `space_plan`, `files`, `geo_objects`, `objects`; observations | One tree; a plan belongs to its space; elevation and coordinates follow the parent's view. | PKs; FKs cascade | `hierarchy` for node writes; a space or landmark removal goes through `camera-state` → `alarm`; plan and observation writes take no advisory lock | Own transaction | `SpatialPostgresTests.DeletingASpaceThroughTheGeneralPathDoesWhatRemovingTheSpaceDoes` |
| Placements (`UpsertPlacementAsync`, `MoveReferencePointAsync`, `RemovePlacementAsync`) | `device_placement`, `camera_geometry`, `spaces`, replica names, the device catalog and the camera catalog | `device_placement`, `camera_geometry`, `objects`, `geo_objects`, `alarm_states` | One reference per device; one picture per device per canvas; a camera's reference and its bearing agree; a device-reported move applies to the reference it read; a picture never names a removed owner. | Partial UNIQUE `(device_id) WHERE is_reference`; `device_placement.object_id` and `camera_geometry.object_id` FK cascade; per-canvas uniqueness is not expressible | `camera-state` → `device-placement` for `UpsertPlacementAsync`: it creates a node with `owner_id`, and a removal reads the pictures an owner has under `camera-state`. `device-placement` alone for `MoveReferencePointAsync` and `RemovePlacementAsync` — the move reads the reference inside the transaction, under the key | Own transaction; the locks are taken before the first read | `MapConcurrencyPostgresTests.TwoPlacementsOnOneCanvasLeaveOnePicture`; `SpatialPostgresTests.TheReferenceIndexAdmitsOneReferencePerCamera`; `PlacementRacePostgresTests.ADeviceReportedMoveWaitsForThePlacementsOwnLock`; `…APictureCreatedWhileItsOwnerIsRemovedWaitsForTheCameraStateLock` |
| Arming and bypass expiry → `NodeArmingService` | `objects`, `device_node`, `device_object_settings`, `object_arming`, device settings | Settings and arming rows, `events`, `map_outbox` | The operator's last decision is not overwritten by an expiry; a deadline exists only with `disarmed`; journal and outbox commit with it. | PK `(object_id)`; CHECKs on the mode; the sweep claims with `FOR UPDATE SKIP LOCKED`; the expiry clears the row with a conditional `UPDATE`/`DELETE` on the values it read | None — the conditional write closes the read-to-write window | Own transaction; the expiry reads before it and writes conditionally inside it | `ArmingBypassRacePostgresTests.AnOperatorExtensionIsNotOverwrittenByTheExpiryThatReadTheOldRow`; `ArmingBypassSweepTests.AnOperatorChangeLeavesNothingToExpire` |
| Diagram catalog (`UpdateDiagrams`, `DeleteDiagrams`, `UpdateDiagramTypes`, `DeleteDiagramTypes`) | `diagrams`, `objects`, `diagram_type_regions`, the children of a changed type | `diagrams`, `diagram_types*` | A child's region belongs to the type its parent is drawn from; a type changes only if it still describes its children. | FKs cascade; the region's validity is application-level (no FK from `diagrams.region_id`) | None — the validation reads without a lock; the TOCTOU is recorded in the plan | `UpdateDiagrams` opens a transaction; the type writes do not | `MapDiagramWritePostgresTests.ARefusedPlacementLeavesTheDiagramsContentUnchanged`; `…DeletingAFreeTypeTakesItsChildrenAndNothingElse` |
| Rights (`UpdateRights`, `DeleteRights`) | `rights`, the tree | `rights` | A right on a node is inherited downwards. | PK; FK cascade to `objects` | None | Per call | — |
| Events, values, tracks and files (`UpdateEvents`, `UpdateValues`, `DeleteValues`, `UpdateTracks`, `PutFile`) | The rows' tables; `device_node`, `device_history_subject` for device event targets | `events`, `db_values`, `track_points`, `files` | Append-only or ownership by an existing object; nothing is recomputed. An event for a device in the trash is dropped by `EventsWriter`'s gate. | PKs; FKs cascade to `objects` | `device-node` via `DeviceHistoryGate` when an event names a device node; none for ordinary map nodes | Per batch; the gate joins the writer's transaction | `DeviceNodeTests.AHistoryWriterDropsEventsAndAlarmsForADeviceInTheTrash` |
| Demo install and removal → `DemoSeeder` | Everything above | Everything above | The demo world is installed once for the deployment and is internally consistent. | `demo_config` row; the world's own FKs | `DemoInstallKey` → `camera-state` → `alarm` → `hierarchy`/`device-diagram` | Own transaction; locks before the first map write | `MapLockTests.TheDemoSeederTakesTheMapLocksBeforeItWrites`; `DemoSeederPostgresTests.AFailedInstallWritesNoFlag` |
| History purge → `PurgeDeviceHistoryBatch` | `device_node`, `device_history_subject`, `events`, `event_props`, `alarms`, `device_info` | `events` (with `event_props` cascade), closed `alarms`, `device_info`, `device_history_subject` | Only the target device's history is removed, in bounded batches; the subject goes last; nothing is removed while the device still has a live node. | PKs; `event_props.owner_id` FK cascade; `events`/`alarms` no FK to the removed node by design | `device-node` (refuses with `remaining=true` while a live `device_node` row exists) | Own transaction; lock before the first read | `DeviceHistoryPurgePostgresTests.PurgeRemovesOnlyThisDevicesHistoryInBatchesAndIsIdempotent`; `DeviceHistoryPurgePostgresTests.PurgeWaitsUntilTheDeviceNodeIsRemoved` |
| Background: presence sweep and subscriber → `CameraStateWriter` → `ObjectStateWriter` | States and placements | `object_states`, `object_state_values`, `alarm_states` | The state set is read-modify-written; a newer decision is not overwritten by a stale sweep. | PK; values cascade | `camera-state` → `alarm` | Own transaction per change | `CameraPresenceSweepTests.ASweepDoesNotOverwriteANewerDecision`; `CameraStateRacePostgresTests.TwoWritersOfOneObjectKeepBothStates` |
| Background: device events and snapshots → `DeviceEventWriter`, `DeviceEventReconciler`, `AlarmStore` | `device_node`, `device_history_subject`, states, alarms | `device_node`, states, `alarms`, `alarm_states`, `events` | The highest `(epoch, seq)` wins; a fault is not a condition alarm; an observation the cursor rejects changes nothing; a device in the trash admits neither a state write nor a history row. | Cursor columns on `device_node`; a live event takes the part's row `FOR UPDATE` | `device-node` (via `DeviceHistoryGate`; the device lock comes before `ObjectStateWriter` takes `camera-state`) → `camera-state` → `alarm`; one transaction covers the cursor check, the rows, the states and the alarm aggregation | `DeviceEventTests.AnOlderSequenceNumberIsDropped`; `…AFaultDoesNotLightTheNodeOrItsParents`; `DeviceSnapshotRacePostgresTests.AnOlderSnapshotWaitsForTheDeviceLockAndIsDropped`; `DeviceNodeTests.AHistoryWriterDropsEventsAndAlarmsForADeviceInTheTrash` |
| Background: event router and track recording | `events`, `track_points` | `events`, `track_points` | Append-only. | PKs; FK cascade to `objects` | None | Per batch | — |

## How the matrix is kept

1. **A new write to `ta_map` adds a row here**: read set, write set, invariant, database protection,
   advisory lock, transaction boundary, and the test that guards the invariant.
2. **A changed read or write set re-derives the invariant.** If the invariant is gone, the lock goes
   with a test that fails without the change; if a new one appears, the lock is added in the total
   order, not beside it.
3. **Raw `pg_advisory_xact_lock` lives only in `MapLocks`.** A new key is a method and a constant
   there, with its scope and owner written down in this file.
4. **A new key is placed in the total order** by proving the edge against every existing path that
   would take both. If no such path can be shown, it does not belong in this order yet.
5. **An unchanged lock needs no new test.** Its row here and the existing regression tests are its
   protection; a test is owed for a change, not for a lock that stays.

## Running the tests here

The race tests need a real PostgreSQL: they read `pg_locks`, open two connections and hold one
transaction while the other waits, so they return early when `VMS_MAP_TEST_DSN` is unset. The
`tests` workflow (`.github/workflows/tests.yml`) starts a PostGIS service, creates the scratch
database and sets the variable; a green run there is the evidence for these rows. A run without it
— the Windows job among them — proves only that the in-memory tests pass.
