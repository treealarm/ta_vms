# Durable command deduplication in adapters

Found during the D4 review (2026-12-11). The browser-side retry policy now respects the adapter's
five-minute window, but the window itself is not durable.

## What holds today

`DeviceIntegration.ExecuteCommand` must deduplicate by `(device_id, request_id)` for at least five
minutes (see [control.md](../maps/control.md#device-commands) and
`proto/device_integration.proto`). The reference adapter, `VmsTestSensor`, keeps the records in a
`ConcurrentDictionary` in memory and prunes them after five minutes.

The browser (`devices/commandRetry.ts`) reuses a `request_id` for an unresolved attempt only while
that window is open; after it, a repeat is a new command, and a non-idempotent one asks first.

## What is left open

The in-memory window dies with the adapter process. If the adapter restarts between a lost response
and the operator's retry, the repeat is accepted as a new command even though the first execution
may have happened. The browser cannot detect the restart, and the core cannot verify the adapter's
implementation — it only refuses an empty `request_id`.

Non-idempotent commands (`unlock_door`, `reboot`, `reset_alarm`) therefore still carry this
residual risk. D4's plan records it under Risks and deliberately does not add an
"adapter supports safe retry" flag.

## What would close it

- Persist the `(device_id, request_id)` result in each adapter that declares non-idempotent
  commands, so the guarantee is not tied to process lifetime; the reference adapter would need a
  small durable store (a file or the service's own database).
- Once an adapter can state a stronger guarantee, the contract and the browser window can follow;
  until then the UI must not promise more than five minutes.

No code is started for this: it is not part of the D4 review fixes.
