# VmsTestSensor

A synthetic device integration and the reference example of `VmsIntegration.Contracts`. It
registers an instance of the `test` integration with VmsCfg, sends heartbeats, and answers the
device contract with in-memory behaviour: one `probe` part per device, `ping` and
`set_threshold` commands, and two fixed discovery candidates.

It is a development and test fixture, not a product:

- it is not part of `../ta_install`, the Windows `services.json`, or any `treealarm/*` image;
- in the dev compose it runs behind the `test` profile, so
  `docker compose --profile app up` does not start it;
- it publishes no `device-snapshot` and reads no devices. Registration, heartbeat and direct
  gRPC answers are its whole scope in D0.

## Running

The dev compose profile starts it with the rest of the stack:

```sh
docker compose --profile app --profile test up -d
```

Environment (all required, the process stops without one):

| Variable | Value in dev |
|---|---|
| `APP_ID` | `vmstestsensor` |
| `TEST_SENSOR_PORT` | `5153` |
| `DAPR_CFG_APP_ID` | `vmscfg` |

A second instance, used to check the multi-instance model by hand, is the same process with
`APP_ID=vmstestsensor-b` and `TEST_SENSOR_PORT=5154` behind its own sidecar. There is no second
compose service.

## Manifest

`manifest.yml` declares integration `test` and kind `test_sensor`. The app id and the build
version are instance facts and are supplied through the options, not through the manifest.
