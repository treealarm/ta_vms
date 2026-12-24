# Инвентаризация зависимостей узла: контур записи (этап 1 плана 47)

**Начат 2026-12-24. Закрыт 2026-12-24.** Ветка `autonomous-nodes/dependency-inventory` от
свежего `master`. Это этап 1 плана
[`docs/future_plans/47-autonomous-nodes.md`](../../future_plans/47-autonomous-nodes.md); граница
автономности (этап 0) зафиксирована в самом плане 47. Этап 1 — только карта зависимостей,
кода нет.

Цель: по контуру записи — `VmsOnvif` (тревоги с оборудования) → `video_srv` (потоки и политика
записи) → `VmsFs` (сегменты, архив, хранилища) → медиасервер и диск узла — выписать, к чему
каждое звено обращается в рантайме, где это живёт сейчас, нужно ли для зафиксированной границы
автономности и что должно быть у узла.

Граница, относительно которой считаем: узел — слепой сервер, обслуживающий своё оборудование;
он пишет архив как при связи (постоянно — постоянно, по тревогам — по тревогам, по расписаниям),
после перезагрузки без Core поднимает из локальной копии конфигурации дерево своего
оборудования с настройками записи и расписаниями; интерактивных пользователей на узле нет.
Доступ клиента без Core — через `web_srv` уровня Site с его пользователями.

## Как запись устроена сегодня

### Постоянная запись

- `video_srv` на старте ждёт `VmsCfg`: `ListCameras`, затем `GetOwnNode` (`ListMediaServers`) —
  пару `fs_id` и `onvif_id` своего узла (`video_srv/main.cpp`). Без Core он не выходит из этих
  циклов.
- Камеры и их настройки `video_srv` читает из `VmsCfg` (`ListDevices`/`GetDevice`,
  `cfg_client`): RTSP-URL, профиль токена, учётные данные, профиль записи, `schedule_active`.
  Если RTSP-URL пуст, URL берётся через `GetStreamUri` у парного локального `VmsOnvif`
  (`reader/rtsp_reader.cpp`).
- `schedule_active` вычисляет сам `VmsCfg` (`ScheduleCache`, `GetDevice`), а не узел.
- Хранилища: `video_srv` спрашивает парный `VmsFs` (`GetCameraStorages`); `VmsFs` отвечает через
  `VmsCfg.StorageService` (`GetCameraStorages` + `ListStorages`, кэши с TTL 1 минута). Корень
  хранилища — локальный путь на диске.
- `video_srv` читает RTSP-поток с камеры напрямую (ffmpeg) и пишет fMP4-сегменты в файл на
  локальном диске узла. После закрытия сегмента он вызывает `IngestClip` у парного `VmsFs`;
  при недоступности `VmsFs` запрос кладётся в локальный outbox
  `.fs_ingest_outbox.jsonl` под базой хранилищ (`grpc_layer/fs_client.cpp`).
- `VmsFs` пишет метаданные клипа в `ta_fs.clips` (PostgreSQL на Core), вычисляет политику
  хранения через `CameraConfigCache` (то есть `VmsCfg`), ведёт очистку (`ClipCleaner`,
  `StorageSpaceCleaner`) по базе и диску.
- MediaMTX в путь записи на диск не входит: он нужен для живого просмотра/WebRTC и push
  аналитики (`webrtc.rtsp_push_url` из конфигурации камеры). `mediamtx_monitor` спрашивает
  число читателей у `VmsUtils`; если `VmsUtils` недоступен, монитор отключается и на запись
  это не влияет.

### Запись по расписанию

- Границы расписания считает `VmsSingleton.RecordingScheduleService` на Core: периодически
  спрашивает `VmsCfg.GetRecordingScheduleState` и вызывает `NotifyCameraRuntimeChanged`.
- `VmsCfg` публикует `camera-runtime-changed`; `video_srv` по событию перечитывает камеры
  (есть периодический resync раз в 5 минут как подстраховка для изменившейся ревизии
  конфигурации), `VmsFs` сбрасывает кэши.
- Без `VmsCfg`, `VmsSingleton` и брокера границы расписания не переключаются; периодический
  resync `video_srv` видит только ревизию конфигурации и не заменяет собой тикер границ.

### Запись по тревогам

Два источника тревог уже доходят до локального `VmsFs` вызовом `RetainEvent`:

1. **ONVIF-событие камеры.** `VmsOnvif` (`OnvifEventSubscriptionService`) сопоставляет событие с
   фильтром и проверяет arming камеры (`GetCamState` в `VmsCfg`, кэш `CameraArmedCache`), затем
   зовёт `RetainEvent` у парного `VmsFs`. Параллельно `VmsOnvif` публикует `device-event` /
   `device-snapshot` в шину.
2. **Детекция аналитики.** `VmsAnalytics` в `DetectionStreamConsumer`/`DetectionSaveService`
   сохраняет детекцию (журнал доставки и строки в `ta_analytics` на Core) и через
   `FsRetainEventSender` зовёт `RetainEvent` у парного `VmsFs`.

Дальше в `VmsFs` (`FsServiceImpl.RetainEvent`, `AlarmRecordingService`):

- `RetainEventAsync` пишет `retention_events`, `retention_event_deliveries` и помечает клипы
  `retained` в `ta_fs`; pre/post-секунды берёт из `CameraConfigCache` (`VmsCfg`);
- при применении изменения `AlarmRecordingService.TryActivateAsync` вызывает
  `VmsCfg.ActivateAlarmOverride` (состояние override хранится в `ta_cfg` на Core) и затем
  `SetCameraState` (`RecordingContinuous`) на `video_srv` камеры через Dapr invocation;
- истечение override — глобальная периодическая работа `VmsSingleton.AlarmOverrideExpiryService`
  на Core: она вызывает `VmsCfg.ExpireAlarmOverrides`, тот снимает override и публикует
  `camera-runtime-changed`, `VmsFs` и `video_srv` применяют снятие;
- `VmsFs` публикует `retention-event-created` — его читает `VmsMap` на Core и превращает в
  тревогу и запись журнала.

Тревоги другого оборудования (например, `bacnet`): интеграция публикует `device-event` /
`device-snapshot` через `DeviceStatePublisher`, их потребляет только `VmsMap` на Core
(`DeviceEventSubscriber`, `SensorAlarmService`). Локального пути «событие оборудования →
`RetainEvent` → alarm override → запись» для таких источников сегодня нет.

### Служебное

- `video_srv` раз в период шлёт `ReportSourceLiveness` парному `VmsFs`; `VmsFs` ведёт
  `source_outages` в `ta_fs` и публикует `camera-video-changed`.
- `video_srv` пишет heartbeat и `stream-stats` в Dapr state store (`ta_state` на Core) — это
  наблюдаемость, не запись.
- `VmsOnvif` хранит `onvif-observed-topics-*` в том же Dapr state store (диагностика, TTL 10
  дней) и регистрируется/шлёт heartbeat в `VmsCfg` (`IntegrationRegistrationService`).
- На старте `VmsOnvif` блокируется на `ServerPairRegistry.InitAsync` (ждёт `VmsCfg`
  `ListMediaServers`), `VmsFs` в фоне вечно повторяет `ResolveOwnNodeAsync` (`ListMediaServers`),
  `video_srv` ждёт `ListCameras` и `GetOwnNode`.

## Карта зависимостей по сервисам

### `video_srv` (`vms`)

| Зависимость | Где живёт сейчас | Нужна для границы | Что должно быть у узла |
|---|---|---|---|
| `VmsCfg.ListCameras` / `ListDevices` / `GetDevice` — настройки камер, RTSP, профили записи, расписание | Core, `VmsCfg` + `ta_cfg` | да | Локальная рабочая копия конфигурации камер узла, профилей записи и расписаний; старт и запись из неё без Core |
| `VmsCfg.ListMediaServers` / `GetOwnNode` — пара `fs_id`/`onvif_id` узла | Core, `VmsCfg` | да | Локальная копия записей реестра своего узла и пар |
| `VmsCfg.StorageService` через парный `VmsFs` — назначения и корни хранилищ | Core `VmsCfg`, отвечает локальный `VmsFs` | да | Локальная копия списка и назначений хранилищ; корни — локальный диск |
| `VmsFs.IngestClip`, `ReportSourceLiveness` | Локальный `VmsFs`, app id из `VmsCfg` | да | Локальный `VmsFs` и локальная БД архива; локальный outbox уже есть |
| `VmsOnvif.GetStreamUri` — если RTSP-URL камеры не задан | Локальный `VmsOnvif` | да для ONVIF-камер без URL | Локальный `VmsOnvif` и локальная конфигурация камеры |
| Pub/sub: `device-config-changed`, `camera-runtime-changed`, `storage-config-changed` | RabbitMQ на Core | да — своевременная реакция на расписание, тревогу и конфигурацию | Локальный брокер; события расписаний и тревог не должны зависеть от чужой машины (решение 11 плана 47) |
| `schedule_active` и границы расписания | `VmsCfg.ScheduleCache` + `VmsSingleton.RecordingScheduleService` на Core | да | Локальная оценка расписаний и локальный тикер границ (или перенос этой логики на узел/Site) |
| Alarm override: активация и истечение | `VmsCfg` (`ta_cfg`) + `VmsSingleton.AlarmOverrideExpiryService` на Core | да | Локальное состояние override и локальное истечение |
| Dapr state store: heartbeat, `stream-stats` | PostgreSQL `ta_state` на Core | нет (наблюдаемость) | Локальный state store либо мягкий пропуск записи офлайн |
| `VmsUtils.GetMediaMtxPaths` (`mediamtx_monitor`) | Core `VmsUtils` + MediaMTX | нет, если живой просмотр не нужен офлайн | Отключаемо; для живого просмотра офлайн — локальные `VmsUtils`/MediaMTX |
| Sidecar: Sentry, Consul/mDNS, брокер | Core (Sentry, Consul, RabbitMQ) или локально на одной машине | да для Dapr-связи на узле | Локальное доверие и разрешение имён внутри узла/площадки |

### `VmsFs` (`vmsfs`)

| Зависимость | Где живёт сейчас | Нужна для границы | Что должно быть у узла |
|---|---|---|---|
| PostgreSQL `ta_fs`: `clips`, `retention_events`, `retention_event_deliveries`, `source_outages`, `edge_import_jobs`, `clip_metadata_chunks`; миграции `VmsDbMigrator` на старте | PostgreSQL на Core | да — индекс архива, политика хранения, учёт тревог и обрывов | Локальная или отказоустойчивая БД узла с этими таблицами и миграциями без Core |
| `VmsCfg.ListDevices` / `GetDevice` (`CameraConfigCache`, `CameraSetupCache`) | Core, `VmsCfg` | да — политика записи, pre/post для тревог, retention | Локальная рабочая копия конфигурации; локальная оценка политики |
| `VmsCfg.StorageService` — `ListStorages`, `GetCameraStorages`; `ListMediaServers` на старте | Core, `VmsCfg` | да | Локальная копия хранилищ, назначений и пар |
| Pub/sub: подписки `device-config-changed`, `camera-runtime-changed`, `camera-storage-changed`, `storage-config-changed`; публикации `retention-event-created`, `camera-video-changed` | RabbitMQ на Core | да — свежесть кэшей и тревоги | Локальный брокер; исходящие события к Core — через очередь/outbox этапа 5 |
| Dapr invocation: `SetCameraState` на `video_srv`, вызовы `VmsOnvif`/`VmsAnalytics`/`roi` | Локальные сервисы узла | да | Локальное разрешение имён |
| Локальный диск: корни хранилищ, база экспорта | Локально | да | Локальный диск узла |
| Keycloak / пользователи | — | нет | Не используется |

### `VmsOnvif` (`vmsonvif`)

| Зависимость | Где живёт сейчас | Нужна для границы | Что должно быть у узла |
|---|---|---|---|
| `VmsCfg.ListMediaServers` — пара `fs_id`/`analytics_id` | Core, `VmsCfg` | да | Локальная копия записи узла; старт без Core |
| `VmsCfg.ListDevices` / `GetDevice` — ONVIF-подключения, камеры, настройки | Core, `VmsCfg` | да — опрос камер, события, тревоги | Локальная рабочая копия конфигурации камер узла |
| `VmsCfg.GetCamState` — arming камеры (`CameraArmedCache`) | Core, `VmsCfg` | да — arming гейтит `RetainEvent` | Локальная копия arming-состояния |
| Фильтры событий (`OnvifFilterCache`), настройки метаданных | Core, `VmsCfg` | да для тревожной записи и метаданных | Локальная копия |
| `VmsFs.RetainEvent` у парного `VmsFs` | Локальный `VmsFs` | да | Локальный `VmsFs` |
| `VmsAnalytics` (метаданные, живые события) | Локальный парный `VmsAnalytics` | нет, опционально | Не обязательно для записи |
| Pub/sub: подписка `device-config-changed`; публикации `device-event`, `device-snapshot` | RabbitMQ на Core; потребитель — `VmsMap` на Core | `device-event` нужен локальному потребителю, если тревоги другого оборудования должны вести в запись; сейчас тревожная запись ONVIF идёт через `RetainEvent`, а не через `device-event` | Локальный брокер и локальная обработка тревог оборудования в рамках модели Site/узла |
| Dapr state store: `onvif-observed-topics-*` | PostgreSQL `ta_state` на Core | нет (диагностика) | Локально или не критично |
| Dapr actors/placement (`VmsOnvifActors`, PTZ) | Core placement | нет для записи; нужно для PTZ офлайн | Локальный placement для PTZ-функций |
| Регистрация и heartbeat интеграции в `VmsCfg` | Core, `VmsCfg` | нет | Ретраи, не блокируют работу |
| Keycloak / пользователи | — | нет | Не используется |

### `VmsAnalytics` (`vmsanalytics`)

| Зависимость | Где живёт сейчас | Нужна для границы | Что должно быть у узла |
|---|---|---|---|
| PostgreSQL `ta_analytics`: детекции, сессии объектов, журнал доставки, идентичность | PostgreSQL на Core | да для аналитической тревожной записи (журнал доставки и `RetainEvent`); поиск и общая идентичность — нет | Локальная БД/локальный буфер доставки; общая часть — тема плана 15 |
| `VmsCfg` — watches, узел камеры, хранилища | Core, `VmsCfg` | да | Локальная рабочая копия |
| Воркеры аналитики | На узле, Dapr invocation | да, если аналитика включена | Локально |
| `VmsFs.RetainEvent` у парного `VmsFs` | Локальный `VmsFs` | да | Локально |
| Pub/sub: подписки `device-config-changed`, `analytics-watch-changed`, `camera-state-changed`, `storage-config-changed`; публикация `analytics-event` | RabbitMQ на Core | да для watches и исходящих событий | Локальный брокер |
| Keycloak / пользователи | — | нет | Не используется |

### Общая инфраструктура и сервисы Core в этом контуре

| Зависимость | Где живёт сейчас | Нужна для границы | Что должно быть у узла |
|---|---|---|---|
| PostgreSQL `ta_cfg`, `ta_fs`, `ta_analytics`, `ta_state` | Core | Критические данные узла — да; общие агрегаты — нет | Критические данные — на локальной/отказоустойчивой БД узла (решение 8 плана 47) |
| RabbitMQ | Core | Да для событий записи | Брокер в зоне отказа узла (решение 11 плана 47) |
| Dapr Sentry | Core (при нескольких машинах) | Да для доверия sidecar'ов | Локальная инфраструктура доверия |
| Dapr placement | Core | Для акторов (PTZ) — да; для записи — нет | Локальный placement |
| Consul | Core (при нескольких машинах) | Да для разрешения имён между сервисами машины | Локальное разрешение имён; связь площадки — по решению 5 плана 47 |
| `VmsSingleton`: `RecordingScheduleService`, `AlarmOverrideExpiryService` | Core | Да — расписания и истечение тревожных override | Локальные (узел/Site) аналоги; это ключевой пробел |
| `VmsCfg` | Core | Да — источник конфигурации и состояние override | Локальная рабочая копия + локальное состояние override |
| `VmsUtils` и MediaMTX | Core (MediaMTX также на узле, если установлен) | Нет для записи на диск; да для живого просмотра офлайн | Локальный MediaMTX/VmsUtils, если нужен живой просмотр без Core |
| Keycloak, `web_srv` | Core Keycloak; `web_srv` на каждой машине | Нет для записи; просмотр без Core — на уровне Site | Пользователи и вход Site (решение 2 и раздел «Пользователи: Core и Site» плана 47) |

## Итог: что должно быть у узла для зафиксированной границы

1. Локальная рабочая копия конфигурации узла: камеры и их ONVIF/RTSP, профили записи,
   расписания, хранилища и назначения, пары сервисов узла — с версией и стартом без Core.
2. Локальная оценка расписаний и локальный тикер границ (сейчас `VmsCfg.ScheduleCache` и
   `VmsSingleton.RecordingScheduleService` на Core).
3. Локальный путь тревожной записи: `RetainEvent` → состояние alarm override → его истечение →
   `SetCameraState` на `video_srv`; сейчас состояние и истечение override на Core (`VmsCfg`,
   `VmsSingleton`).
4. Локальная/отказоустойчивая БД с критическими таблицами `VmsFs` (`clips`, `retention_events`,
   `retention_event_deliveries`, `source_outages`; `edge_import_jobs` и `clip_metadata_chunks`
   — по решению о владении), с миграциями без Core.
5. Локальный брокер pub/sub в зоне отказа узла (решение 11 плана 47).
6. Локальная пара `VmsFs` и `VmsOnvif`, разрешение app id и пар без Core; локальный
   outbox `video_srv` → `VmsFs` уже есть, исходящих событий к Core — пока нет.
7. Локальное доверие sidecar'ов, разрешение имён и placement для акторов; для живого просмотра
   офлайн — локальные MediaMTX и `VmsUtils` (вне границы записи).
8. Для оборудования не-камерного типа (например, `bacnet`): локальный путь от `device-event`
   к тревожной записи; сейчас такие события потребляет только `VmsMap` на Core.

## Что не входит в этот срез

Живой просмотр и доступ к архиву через `web_srv`/Keycloak, `VmsLogger`, `VmsMap` (карта,
журнал, поиск), PTZ-акторы как функция, `VmsUtils`/MediaMTX для живого просмотра, обмен
событиями с Core и идемпотентная доставка накопленного (этап 5), трёхуровневая модель
конфигурации Core → Site → Node (этап 4), доверие и связь площадки (этап 6), автоматический
тест отключения (этап 7), распределённый доступ к видео и вычислениям (этап 8).

## Следующий шаг

По этой карте этап 2 (инфраструктура: локальная БД критических таблиц `VmsFs`, брокер в зоне
отказа узла, локальное доверие/разрешение имён) и этап 3 (данные `VmsFs` и старт `video_srv`
из локального снимка конфигурации) можно резать на конкретные работы. Ближайший разрыв,
который виден прямо из карты: расписания и alarm override считаются и истекают на Core
(`VmsCfg`/`VmsSingleton`), а не у узла; без переноса этой логики узел без Core запишет
постоянный архив, но не переключит расписание и не снимет тревожный override.
