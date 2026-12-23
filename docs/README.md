# Documentation

What lives where, and which file to read for which task. Each file stands on its own, so a task
reads the one it needs and not the rest.

Start with [`../CLAUDE.md`](../CLAUDE.md): the architecture rules that apply to every change. The
files here are the rest — the statements that matter only when you touch their area, and the
runbooks for doing something rather than changing something.

## The system

| File | Read it when |
|---|---|
| [maps-and-plans.md](maps-and-plans.md) | the map model — spaces, placements, the tree, coordinates, events; the index of the map files below |
| [architecture/device-model.md](architecture/device-model.md) | device kinds and integrations: core, specialist subsystems and adapters; who owns `camera`, what `features` mean |
| [maps/devices.md](maps/devices.md) | a camera reporting its own relays, inputs or mounted device; detections drawn on the map |
| [maps/tracks.md](maps/tracks.md) | recorded observations of moving objects: detector `track_id`, `store_tracks`, the live track layer, retention |
| [maps/control.md](maps/control.md) | the operator's Control tab and the action each kind of object answers with |
| [maps/states-and-alarms.md](maps/states-and-alarms.md) | states, the journal, rights on tree nodes, alarms and their rings |
| [maps/locks.md](maps/locks.md) | the map's advisory locks: the one acquisition order and the operation → lock matrix |
| [maps/demo.md](maps/demo.md) | the optional demo world and how it is installed |
| [maps/calibration.md](maps/calibration.md) | PTZ landmark calibration, fixed-camera ground calibration, master/slave aiming, the algorithms |
| [../dotnet/integrations/templates/ta-vms-integration/README.md](../dotnet/integrations/templates/ta-vms-integration/README.md) | writing a device integration: the adapter template, its contract, local run and deployment |
| [architecture/distributed.md](architecture/distributed.md) | scaling a service, adding a node, anything that crosses machines |
| [architecture/ta-deps.md](architecture/ta-deps.md) | changing the C++ base image, its packages or its ffmpeg build |
| [architecture/roi-encoder-boundary.md](architecture/roi-encoder-boundary.md) | touching `roitrc`, live transcoding, `ta_roienc` or `video_a`'s worker |
| [architecture/login.md](architecture/login.md) | authentication, Keycloak, roles and rights |
| [architecture/database.md](architecture/database.md) | adding a database |
| [architecture/debug-entity-state.md](architecture/debug-entity-state.md) | the entity-state debug registry and its tab |
| [ui-glossary.md](ui-glossary.md) | the English terms the interface uses for the product's entities, and the words it must not use for them |

## Operating

| File | Read it when |
|---|---|
| [docker-bringup.md](docker-bringup.md) | building and bringing the stack up, dev or prod |
| [windows-build.md](windows-build.md) | building on Windows |
| [test-camera-from-file.md](test-camera-from-file.md) | exercising the pipeline on footage instead of a camera |
| [archive-gap-recovery-testing.md](archive-gap-recovery-testing.md) | testing archive gaps and the camera-side recovery |
| [browser-video-compatibility.md](browser-video-compatibility.md) | HLS archive playback in a particular browser |

## Work in progress

| Where | What |
|---|---|
| [plans/](plans/) | where a plan is written, in Russian; a finished plan moves to [`plans/archive/`](plans/archive/) — history, not a task. The analytics worker protocol plan closed on 2026-12-23, [`analytics-worker-protocol.md`](plans/archive/analytics-worker-protocol.md) — этап 5 плана [`15-distributed-analytics.md`](future_plans/legacy/15-distributed-analytics.md), протокол воркера (`embedding` только при `embedding_is_fresh`, кропы только у кадров-кандидатов, `event_interval_sec`/`event_candidate`/`embedding_slot`, кэш последнего свежего вектора в `VmsAnalytics`). The per-node analytics plan closed on 2026-12-23, [`analytics-pg-per-node.md`](plans/archive/analytics-pg-per-node.md) — этап 4 плана [`15-distributed-analytics.md`](future_plans/legacy/15-distributed-analytics.md), аналитика на узел (`VmsAnalytics`, узловые app id и воркеры, фильтр `container_ids`, маршрутизация VmsOnvif/PTZ/web_srv, веер живых потоков, владение строками и кропами). The analytics detection grouping and idempotent save plan closed on 2026-12-23, [`analytics-pg-idempotency.md`](plans/archive/analytics-pg-idempotency.md) — этап 3 плана [`15-distributed-analytics.md`](future_plans/legacy/15-distributed-analytics.md), `ObjectSessionService` в PostgreSQL и идемпотентность сохранения детекции (ключ доставки, журнал этапов, кроп, идемпотентный `RetainEvent`, очистка). The analytics pgvector archive search plan closed on 2026-12-23, [`analytics-pg-search.md`](plans/archive/analytics-pg-search.md) — этап 2 плана [`15-distributed-analytics.md`](future_plans/legacy/15-distributed-analytics.md), поиск по архиву аналитики через pgvector (HNSW-индексы, SQL-поиск с фильтрами по времени и камерам, диверсификация, бюджет поиска, замер на 1 000 000 векторов). The analytics PostgreSQL identity plan closed on 2026-12-23, [`analytics-pg-identity.md`](plans/archive/analytics-pg-identity.md) — этап 1 плана [`15-distributed-analytics.md`](future_plans/legacy/15-distributed-analytics.md), идентичность объектов аналитики в PostgreSQL (pgvector, `object_merges`, внешний `uid` детекции, `PostgresObjectIdentityResolver`). The device trash and history retention plan closed on 2026-12-22, [`37-device-history-retention.md`](plans/archive/37-device-history-retention.md) — корзина устройств и окончательное удаление истории (статусы `active`/`trashed`/`deleting`, восстановление, барьер записи истории и `device_history_tombstone`, батчевая очистка VmsMap и аналитики, исправленный `CropJanitor`). The reserved-bytes clip eviction plan closed on 2026-12-22, [`40-reserved-bytes-clip-eviction.md`](plans/archive/40-reserved-bytes-clip-eviction.md) — удаление старых клипов по `reserved_bytes`. The Windows hardware encoders plan closed on 2026-12-21, [`10-windows-hardware-encoders.md`](plans/archive/10-windows-hardware-encoders.md) — аппаратное кодирование на Windows без NVIDIA (Media Foundation). The Windows service boot race plan closed on 2026-12-21, [`39-windows-service-boot-race.md`](plans/archive/39-windows-service-boot-race.md) — Windows: службы ядра стартуют раньше сети (RabbitMQ не биндится на ещё не выданный DHCP-адрес, PostgreSQL ядра слушает все интерфейсы). The virtual radar Profile M plan closed on 2026-12-19, [`38-onvifsim-virtual-radar-profile-m.md`](plans/archive/38-onvifsim-virtual-radar-profile-m.md) — виртуальный ONVIF-радар в OnvifSim, M8: соответствие Profile M (scope, discovery, SystemReboot, Add/RemoveConfiguration, модули аналитики, события, RTSP over HTTP/HTTPS). The virtual radar aircraft plan closed on 2026-12-19, [`37-onvifsim-virtual-radar-aircraft.md`](plans/archive/37-onvifsim-virtual-radar-aircraft.md) — виртуальный ONVIF-радар в OnvifSim, M7: БПЛА самолётного типа и квадрокоптер (модель, 3D-маршрут, ground truth, рендер, детектор, камеры на борту, редактор). The virtual radar plan closed on 2026-12-19, [`30-onvifsim-virtual-radar.md`](plans/archive/30-onvifsim-virtual-radar.md) — виртуальный ONVIF-радар в OnvifSim: отдельное устройство, метаданные в форме Profile M, синтетическое 2D-видео, редактор, документация и живой стенд (M0–M6; M7 — БПЛА — закрыт отдельным планом). The UI terminology and i18n dictionary plan closed on 2026-12-18, [`36-ui-terminology.md`](plans/archive/36-ui-terminology.md) — English UI glossary, term fixes, dead-key cleanup and locale parity test. The camera config and runtime events plan closed on 2026-12-18, [`35-camera-config-event-consumers.md`](plans/archive/35-camera-config-event-consumers.md) — unified `device-config-changed` and `camera-runtime-changed` events. The realm users plan closed on 2026-12-17, [`realm-users.md`](plans/archive/realm-users.md) — managing the current realm's users from the VMS admin UI. The ONVIF device contract plan closed on 2026-12-15, [`onvif-device-contract.md`](plans/archive/onvif-device-contract.md) — `VmsOnvif` on `DeviceIntegration`. The integration instances plan closed on 2026-12-13, [`integration-instances.md`](plans/archive/integration-instances.md) — integration instances, device ownership and their deployment. Recently finished: the device integration platform, [`device-integration.md`](plans/archive/device-integration.md), D0–D6 closed (D0 2026-12-10, D6 2026-12-12) — camera migration in [`device-integration-d1-d2.md`](plans/archive/device-integration-d1-d2.md), universal GUI in [`device-integration-d4.md`](plans/archive/device-integration-d4.md), placement and palette in [`device-integration-d5.md`](plans/archive/device-integration-d5.md), adapter template in [`device-integration-d6.md`](plans/archive/device-integration-d6.md), SDK in [`device-integration-d0.md`](plans/archive/device-integration-d0.md); the map lock audit, [`map-lock-audit.md`](plans/archive/map-lock-audit.md) (2026-12-07); moving objects' tracks on the map, [`object-tracks.md`](plans/archive/object-tracks.md) (2026-12-06); the operator's object workplace, [`operator-object-workplace.md`](plans/archive/operator-object-workplace.md) (2026-12-04). The map and events layer, [`square-merge.md`](plans/archive/square-merge.md), included (M5 closed 2026-11-18). |
| [future_plans/](future_plans/) | found while doing something else, needs doing, not next: one file per topic, in Russian, listed in [its README](future_plans/README.md). Closed topics stay in [`future_plans/legacy/`](future_plans/legacy/) as history. |
| [handoff.md](handoff.md) | a handover note of 2026-08-26 on the live-view freeze — history, not current state |

A session starts from the plan file of its task, so a plan that still carries the whole story of a
finished milestone costs that session more than the task itself. Cut it when the work lands.
