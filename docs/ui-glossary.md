# UI glossary

The English terms the interface uses for the product's entities, and what each one means.
Decided in [plan 36](plans/archive/36-ui-terminology.md), M1 (2026-12-18). The model itself is described
in the architecture and map documents linked below; this file is only the vocabulary the screen
puts on those entities.

A term here is mandatory in the English interface and its translations follow it. The column
**Not in the UI** lists words that must not be used for the same entity. Code, proto messages,
API paths, tables and logs keep their own names — this glossary does not rename them.

## Model entities

| Term | What it is | Where the model lives | Not in the UI |
|---|---|---|---|
| **Object** | A node of the map's object tree: a space (map or plan), a device, a part, a diagram, a landmark, a figure | [maps-and-plans.md](maps-and-plans.md) — the `objects` tree | `node` for a tree element; `finding` |
| **Space** | An object that is a map or a plan: a root with coordinates, or a nested plan with a footprint on its parent | [maps-and-plans.md](maps-and-plans.md) | `map` when the entity itself is meant (Maps is the section) |
| **Device** | A device of any kind in the platform's registry — created, enabled, deleted, configured | [architecture/device-model.md](architecture/device-model.md) | `camera` for a device of another kind (a camera is a device kind) |
| **Part** | A device's own part (a digital input, a relay, a probe, a zone) — a node of its own under the device | [maps/control.md](maps/control.md) | `component`, `point` |
| **Detection** | One video-analytics finding: a kind (person, face, vehicle, license plate), a box, a confidence and optionally a crop | [maps/tracks.md](maps/tracks.md) | `object` for what the detector saw |
| **Node** | One machine of a distributed installation: the core or a node. In the Deployment section the UI calls machines **nodes**, not servers | [architecture/distributed.md](architecture/distributed.md) | `server` for a deployment machine |
| **Media server** | A MediaMTX server instance: its API address, assigned cameras and streams | CLAUDE.md, MediaMTX API access | `media router`, `router` |
| **Storage** | The section and the capability of keeping recordings | VmsCfg storage configuration | `storages` as a section name |
| **Storage location** | One configured place recordings are kept in (a storage row assigned to cameras) | VmsCfg storage configuration | `storage` when one location is meant |
| **Integration** | A device integration: the kind and its protocol or vendor (ONVIF, BACnet, a template adapter) | [architecture/device-model.md](architecture/device-model.md) | `adapter` when the user-facing integration is meant |
| **Instance** | One administrator-defined deployment of an integration on a machine, serving its own devices | [architecture/device-model.md](architecture/device-model.md) | `connector` |
| **Event** | A recorded occurrence in the journal and the event routing (configuration changes, commands, analytics, detections) | [maps/states-and-alarms.md](maps/states-and-alarms.md) | `alarm` for a plain journal entry |
| **Alarm** | An active alarm condition on an object, with acknowledgement and zone rings | [maps/states-and-alarms.md](maps/states-and-alarms.md) | `event` for an active alarm |

## Operator and control terms

| Term | What it is | Notes | Not in the UI |
|---|---|---|---|
| **Armed** | The guard mode is on, from the object's own mode or inherited from a zone | The model and [maps/control.md](maps/control.md) already use `armed`/`disarmed`/`inherit` | `on guard`, `guarded` |
| **Disarmed** | The guard mode is off, from the object's own mode or inherited from a zone | | `not on guard`, `unguarded` for a state |
| **Inherited** | The object has no own mode and follows the zone above it | | `via zone` as the state name |
| **Arm** / **Disarm** | The operator's action that sets the object's own mode | | `guard on` / `guard off` as actions |
| **Guard** | The guarding mechanism as a concept; allowed only where it names the mechanism or a section heading | Not a state and not an action | `on guard` for Armed, `guard` for a mode |
| **Monitor** | A saved grid of camera slots: the administrator's shared monitor (`kind: wall`) or an operator's investigation board (`kind: investigation`) | One entity in the model; `monitors` is both kinds | `board` for a shared monitor; `video wall` for the same entity in the UI |
| **Video wall** | Not a separate entity in the current model — a shared monitor viewed by an operator | The operator views monitors read-only; the term is not used as a UI label for the entity | using `Video wall` and `Monitor` side by side for the same monitor |
| **Investigation board** | An operator-created monitor of `kind: investigation`: taken in playback, cameras from the whole system, created and thrown away by the operator | | `investigation monitor` |
| **Analytics configuration** | Per-camera configuration of what video analytics detects on a stream: classes, confidence, sample rate, retention timeout, embeddings; enabled or disabled | The model stores it per camera (`AnalyticsWatch` in the backend, not renamed). It has no condition or action, so it is not a "rule" | `watch`, `rule` in the UI |
| **Object search** | The archive section that searches detections by similarity (from a detection, an archive track or an uploaded image) | | `object findings`, `forensic` as a section name |
| **Search results** | The grouped appearances (one per camera track) that Object search returns | | `object findings` |

## Writing rules

- **Storage is uncountable.** The section is **Storage**; a configured place is a **Storage
  location**. An empty list says `No storage configured` or `No storage locations configured`,
  never `No storages`.
- **MediaMTX is a media server**, never a router: `Media servers`, `Media server`, `Add server`,
  `New server`, `Delete server`, `No servers configured`, `Select a server`.
- **Node means a machine of the deployment.** Map-tree elements are **objects**; the
  administrator's tree page is the **Logical tree**. In the Deployment section a machine is a
  **node**, and a MediaMTX server there is a **Media server** — two different things that were
  both called "server".
- **Armed / Disarmed are the states**, **Arm / Disarm the actions**, **Inherited** the mode that
  follows the zone. `Guard` stays only for the mechanism or a section heading.
- **Object and Detection are distinct.** An object is a node of the map's object tree; a
  detection is what video analytics saw. A detected thing is never an "object" in the UI.
  **Object search** is the section's name, not an Object: what it finds and shows is detections and
  search results.
- **Not every equal string is a duplicate.** A section name in the navigation and the page title
  (`nav.monitors` and `monitors.title`) stay separate keys with the same text.
- **Plural forms follow the locale.** English, German, Spanish, Russian and Chinese get the
  forms their CLDR plural rules require (`Intl.PluralRules`); `No match(es)` is replaced with
  real `_one`/`_other` keys. A count is never written with a `(s)`/`(n)` suffix: the count string
  has plural keys for every locale instead. `i18n/localeParity.test.ts` checks every locale against
  the English key set expanded by its plural categories (plus i18next's special `_zero` form when
  English defines one), and rejects duplicate JSON keys or empty values.
- **No stream configured and No video signal are different states.** `No stream configured`
  means the camera has no stream to play; `No video signal` means a stream is configured but no
  frames are arriving. Do not use one phrase for both.
- **One empty state for ONVIF panels.** The ONVIF connection, ONVIF settings and edge archive
  panels share the message `No cameras have an ONVIF connection configured.`
