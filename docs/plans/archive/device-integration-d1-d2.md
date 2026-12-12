# D1–D2: камера на общем пути устройств — детальный план

> **Вехи D1–D2 закрыты и влиты в master; файл остаётся историей реализации.**
>
> Детализация вех D1 и D2 плана [device-integration.md](device-integration.md).
> Принятый план остаётся источником целей и границ; здесь — решения, конкретные файлы,
> миграции, порядок работ и проверки, нужные, чтобы вехи можно было начать и закончить.
>
> Ветки: **D1 — `device-integration/d1` от `master`**; после проверки результат показывается и
> ждётся мерж. **D2 — `device-integration/d2` от `master`**, после мержа D1. Одна веха — одна
> ветка, как D0. Каждый шаг — отдельный коммит; чекбоксы отмечаются сразу после проверки.
> **Пуш и мерж — только по просьбе пользователя.**
>
> Файл плана: `docs/plans/device-integration-d1-d2.md` (этот документ); ссылка — в
> `docs/README.md`.
>
> Поведение камеры и BACnet не меняется, прежние тесты зелёные. Обратной совместимости нет:
> старые камерные RPC/DTO и `CameraSetup.disabled` удаляются в том же изменении, без шимов и
> переходных форм. ONVIF-протокол, видеопотоки, архивы, PTZ, аналитика и ROI не трогаются;
> изменения в video_srv — только конфигурационная проводка (получение списка камер), не
> видеоконвейер.

## Что входит и что нет

| D1 | D2 |
|---|---|
| Реестр `device`, `device_config`, FK и перенос `camera_setup.disabled` | Универсальный путь VmsMap: каталог, подписка, ресинк, гейт, переводчики |
| `DeviceRegistryStorage`, `IDeviceLifecycleHandler`, `CameraLifecycleHandler`, `ManifestDeviceLifecycleHandler` | `IDeviceCatalog`/`VmsCfgDeviceCatalog`, `DeviceConfigSubscriber`, `DeviceResyncService` |
| Общий контракт `ListDevices`/`GetDevice`/`CreateDevice`/`UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice` | `DeviceSnapshotGate`, `GenericDeviceTranslator`, `CameraDeviceTranslator` |
| `device-config-changed` + `device-config-version`; переключение согласованных потребителей | `IDeviceRemovalHandler`, `IDevicePresenceSource`, `device_feature`, `device_node.generation` |
| `instance_app_id` и `ResolveIntegrationRoute` для устройства | Доказательство общего пути на `test_sensor` без специализированного кода VmsMap |
| Замена камерных RPC и переключение web_srv/фронтенда, VmsMap-каталога, VmsFs, VmsOnvif, PTZ/Analytics/VmsSingleton, video_srv | Перевод камеры через `CameraDeviceTranslator` без изменения поведения |
| Тесты VmsCfg с базой, фикстуры, документация | Тесты VmsMap, SDK, синтетический адаптер, стенд `all` |

**Не входит:** BACnet через контракт (D3), универсальный GUI и права на команды (D4),
`device_placement` и палитра (D5), шаблон/README/ревью (D6), ONVIF-протокол, видеопотоки,
архивы, PTZ, аналитика и ROI.

## Отправная точка

- **D0 слит в `master`.** Уже есть: `integration_manifest`/`integration_instance` (миграция
  `0001_integration_manifest.sql`), `IntegrationRegistry` (регистрация, heartbeat,
  `ListDeviceKinds`, `ListIntegrations`, `ResolveIntegrationRoute`), SDK
  `VmsIntegration.Contracts`, `VmsIntegration.Testing`, синтетический `VmsTestSensor`
  (регистрируется, но снимки не публикует), Admin → Integrations.
- **Нумерация миграций.** `0001` в VmsCfg занята D0. D1 использует
  `dotnet/VmsCfg/Grpc/migrations/0002_device.sql` и `0003_device_config.sql`. Планируемая в
  родительском плане нумерация `0001_device.sql`/`0002_device.sql` исправляется в его тексте.
- **Камерный путь в VmsCfg:** `dotnet/VmsCfg/Grpc/CameraStorage.cs` (1769 строк, raw SQL для
  `camera_setup` и потоков), `CameraConfigService.cs` (побочные эффекты записи),
  `CfgServiceImpl.cs` (RPC), `ConfigNotifier.cs` (`server-config-changed`),
  `DeviceStorage.cs` (настройки цифровых входов/реле; переименовывается).
- **Камерный путь в VmsMap:** `Clients/ICameraCatalog.cs`/`VmsCfgCameraCatalog.cs`,
  `Adapter/CameraChangeSubscriber.cs`, `Adapter/StartupResyncService.cs`,
  `Adapter/DeviceNodeService.cs` (`EnsureCameraAsync`/`RemoveCameraAsync`),
  `Adapter/DeviceEventReconciler.cs` (камерная и BACnet-ветки), `Adapter/DeviceEventTranslator.cs`,
  `Adapter/CameraPresenceService.cs`/`Sweep`, `Adapter/CameraGeoFollower.cs`.
- **Уже универсально:** `device_node` (`source_kind`/`source_id`/`part_kind`/`part_token`,
  `last_epoch`/`last_seq`/`last_observed_at`), `device_info`, `EnsureDeviceAsync` для BACnet,
  `ObjectStateWriter`, `EventsWriter`, `AlarmStore`, `DeviceFaultService`, `device_object_settings`.
- **Потребители камерных RPC:** web_srv `CameraManager`, VmsMap `VmsCfgCameraCatalog`, VmsFs
  (`CameraSetupCache`, `Grpc/CameraConfigCache`, `LivenessSweeper`, `EdgeImportScheduler`),
  VmsOnvif (`CameraConnCache`, `OnvifMetadataGateCache`, `OnvifEventSubscriptionService`,
  `DeviceIoDiscoveryService`), VmsPtzTrackingSingleton (`CameraPtzRouter`, `TrackSettingsCache`),
  VmsAnalyticsSingleton (`CameraServerCache`, `WatchReconciler`), VmsSingleton
  (`EventRouting/MediaServerRegistry`), video_srv (`grpc_layer/cfg_client.cpp`).
- **`server-config-changed`** публикуется `ConfigNotifier` и потребляется VmsFs, VmsOnvif, VmsMap,
  VmsUtils, VmsPtzTrackingSingleton, VmsAnalyticsSingleton, video_srv. В D1 на
  `device-config-changed` для конфигурации переходят VmsFs, VmsOnvif, VmsMap и кэши web_srv;
  VmsFs дополнительно сохраняет `server-config-changed` для runtime/расписания; остальные
  четверо остаются на старом событии (см. решение 6).
- **Тестовые фикстуры** вставляют `camera_setup` напрямую: `CameraStateTests`,
  `DeviceSettingsTests`, `EventSubscriptionStorageTests`, демо-тесты. После FK на `device` они
  обязаны вставлять и строку `device`; это минимальная правка фикстур, не поведения.
- **PostgreSQL.** `postgis/postgis:latest` (PG 17) поддерживает `ON DELETE SET NULL (column)`;
  составной FK на `integration_instance` использует это. Если установка окажется на PG < 15,
  миграция обязана остановиться с внятной ошибкой, а не молча ослабить FK.

## Решения

### 1. Границы вех и исправление родительского плана

Родительский план дублирует переключение потребителей в пункте 4 «Миграции камеры» и в D1/D2.
Фиксируется однозначно:

- **D1** — реестр устройств, конфигурационный контракт, новое событие, миграция камеры и
  переключение **согласованного набора потребителей** (VmsFs, VmsOnvif, VmsMap, кэши web_srv) и
  всех потребителей удаляемых камерных RPC (включая PTZ/Analytics/VmsSingleton/video_srv).
- **D2** — универсальный путь VmsMap: каталог, подписка, ресинк, гейт, переводчики, удаление,
  presence, features и доказательство на синтетическом виде. D2 **не** меняет события и не
  расширяет набор потребителей.

Этим же изменением исправляются:

- `docs/plans/device-integration.md`: убрать дублирование пункта 4 и D1/D2; заменить критерий
  «ни один сервис не читает камерную конфигурацию через `server-config-changed`» на
  **«все потребители, включённые в объём D1/D2, читают её через `device-config-changed`;
  video_srv, VmsPtzTrackingSingleton, VmsAnalyticsSingleton и VmsUtils остаются вне объёма и
  перечислены в `docs/future_plans/`»**; исправить номера миграций.
- `docs/future_plans/35-camera-config-event-consumers.md` — что осталось на
  `server-config-changed`, почему и когда переводить; строка в `docs/future_plans/README.md`.
- `docs/README.md` — ссылка на новый план.

`server-config-changed` сохраняется для серверов, MediaMTX и перечисленных четырёх
потребителей; он **не** становится вторым способом конфигурирования новых видов устройств.
Новые виды получают конфигурацию только через `device-config-changed`.

### 2. Назначение экземпляру: `device.instance_app_id`

Принятое в D0 решение «устройство явно назначается экземпляру, назначение сохраняется,
появление второго экземпляра не перераспределяет устройства» без сохранения невыполнимо.
Поэтому `device` получает nullable-колонку `instance_app_id` и составной FK:

```sql
instance_app_id text NULL,
FOREIGN KEY (integration, instance_app_id)
  REFERENCES integration_instance (integration_id, app_id)
  ON DELETE SET NULL (instance_app_id)
```

- `app_id` — Dapr-адрес экземпляра; в `DeviceSummary`, `Device`, `ListDevices` и браузер не
  попадает. Это внутренний deployment-факт. Исключение — admin-only список экземпляров для выбора
  назначения при создании устройства (D4); свободного ввода нет, значение проверяет VmsCfg.
- Назначение ставится при создании, регистрации экземпляра или явной правке; `ResolveIntegrationRoute`
  только читает.
- Камера: если `camera_setup.server_id` известен, `instance_app_id = media_server_node.onvif_id`
  **только при наличии строки `integration_instance (onvif, onvif_id)`**; иначе NULL, и первая
  регистрация `VmsOnvif` назначит камеру. Это сохраняет холодный старт без зарегистрированного
  адаптера.
- Manifest-driven вид: при создании — явно переданный `instance_app_id` (внутреннее поле
  запроса, web_srv его не заполняет), иначе единственный зарегистрированный экземпляр
  интеграции; при нескольких экземплярах без явного выбора — `FAILED_PRECONDITION`; при нуле —
  NULL (устройство создаётся и ждёт адаптера).
- Регистрация экземпляра (`IntegrationRegistry.RegisterAsync`, в той же транзакции под
  `hashtext('device_integration_registration')`) назначает не назначенные устройства:
  - камеры, чей `server_id` ведёт к `onvif_id = app_id`;
  - все устройства интеграции, если это её **единственный** экземпляр.
  Второй экземпляр, появившийся позже, ничего не перераспределяет.
- `ON DELETE SET NULL (instance_app_id)` очищает назначение при ручном удалении манифеста
  (процедура D0), не ломая `device.integration`; следующая регистрация назначит заново.
- Индекс `(integration, instance_app_id) WHERE instance_app_id IS NOT NULL` обслуживает FK и
  поиск назначения.
- **Конкурентность назначения.** Все операции, влияющие на `instance_app_id`, берут
  transaction-level advisory lock **на `integration_id`** до чтения числа экземпляров:
  `pg_advisory_xact_lock(hashtext('device_assignment'), hashtext($integration_id))`.
  Это `RegisterAsync`, `CreateDevice`, явное назначение/снятие в `UpdateDevice` и удаление
  экземпляра/манифеста. `RegisterAsync` берёт сначала общий lock регистрации
  (`device_integration_registration`), затем lock назначения — один порядок для всех, чтобы
  не было взаимоблокировки. Без этого создание устройства и первая регистрация экземпляра
  могут разойтись: устройство останется без назначения, хотя единственный экземпляр уже есть.
  Тесты: одновременные create + register, explicit assign + register; ровно одно назначение,
  ни одного «потерянного» NULL. Ручное удаление манифеста/экземпляра по процедуре D0
  выполняется одной транзакцией под тем же lock (`SELECT pg_advisory_xact_lock(...)` до
  `DELETE`), иначе create может назначить устройство на удаляемый экземпляр.
- `ResolveIntegrationRoute`:
  - неизвестный `device_id`, несовпадение `device.integration` с `request.integration_id` —
    `NOT_FOUND`;
  - назначенный экземпляр — его `app_id` и `available` по свежести; недоступный экземпляр не
    уступает устройства другому;
  - NULL при нескольких экземплярах — `FAILED_PRECONDITION`; NULL при одном — единственный
    экземпляр (временное состояние до назначения регистрацией, в лог — предупреждение);
  - NULL при нуле экземпляров — `app_id=""`, `available=false` (встроенный вид).

Миграционное назначение камер best-effort: `media_server_node` может быть ещё не засеян
(`NodeRegistry` регистрирует настроенные пары после миграции), поэтому `UPDATE` миграции
оставляет NULL, а `RegisterIntegration`/`UpdateDevice` назначают позже. При изменении
`onvif_id` узла (`NodeRegistry`, повторный pairing) или удалении узла назначение камер этого
узла очищается под тем же per-integration lock, чтобы маршрут не остался на снятом
экземпляре; новая регистрация назначит заново.

`instance_app_id` не двигает `config_revision`: это маршрутизация, а не декларативная
конфигурация.

### 3. Контракт конфигурации

Новые сообщения — в `proto/vms_cfg.proto`, рядом с D0-дескрипторами:

```proto
message DeviceSummary {
  string id = 1;
  string kind = 2;
  string integration = 3;
  string name = 4;
  bool   enabled = 5;
  string generation = 6;
  uint64 config_revision = 7;
  google.protobuf.Timestamp created_at = 8;
  string container_id = 9;   // камера: server_id; manifest-driven: пусто
}

message Device {
  DeviceSummary summary = 1;
  oneof config {
    CameraSetup camera = 2;
    GenericConfig generic = 3;
  }
}

message GenericConfig { google.protobuf.Struct fields = 1; }
```

Запросы:

```proto
message ListDevicesRequest {
  string kind = 1;
  string integration = 2;
  int32  page_size = 3;      // 0 -> 100, максимум 500
  string page_token = 4;     // keyset по (name, id) или id, см. order_by
  string container_id = 5;   // камера: server_id; пусто — любой
  string order_by = 6;       // name (по умолчанию, UI) | id (стабильный полный обход)
}
message ListDevicesResponse {
  repeated DeviceSummary devices = 1;
  string next_page_token = 2;
}

message GetDeviceRequest { string id = 1; }
message GetDeviceResponse { bool found = 1; Device device = 2; }

message CreateDeviceRequest {
  string id = 1;                       // caller — UUID клиента; server/uuid5 — пусто
  string kind = 2;
  string integration = 3;
  string name = 4;
  optional bool enabled = 5;           // отсутствует -> true
  oneof config { CameraSetup camera = 6; GenericConfig generic = 7; }
  optional string instance_app_id = 8; // внутреннее; web_srv не заполняет
}
message CreateDeviceResponse { Device device = 1; }

message UpdateDeviceRequest {
  string id = 1;
  optional string name = 2;
  optional bool enabled = 3;
  oneof config { CameraSetup camera = 4; GenericConfig generic = 5; }
  optional string instance_app_id = 6; // явное назначение; отсутствует -> не менять
  bool clear_instance_assignment = 7;  // true -> снять назначение (instance_app_id должен быть пуст)
}
message UpdateDeviceResponse { Device device = 1; }

message SetDeviceEnabledRequest { string id = 1; bool enabled = 2; }
message DeleteDeviceRequest { string id = 1; }
```

RPC в `CfgService`: `ListDevices`, `GetDevice`, `CreateDevice`, `UpdateDevice`,
`SetDeviceEnabled`, `DeleteDevice`.

**Удаляется:** `ListCameras`, `SetupCamera`, `RemoveCamera`, `GetCamera`, сообщения
`ListCamerasRequest`, `ListCamerasResponse`, `GetCameraResponse` и поле
`CameraSetup.disabled = 14`. `SourceRequest` и остальные камерные RPC (потоки, хранилища,
расписания, мониторы, ONVIF, PTZ, состояния) остаются. `CameraSetup.camera_id` и `name`
остаются в сообщении, но при чтении заполняются из summary, при записи игнорируются; summary
авторитетен.

**Семантика:**

| Метод | Что делает |
|---|---|
| `ListDevices` | Страница summary; фильтры `kind`, `integration`, `container_id`; keyset `(name, id)`; конфигурации нет |
| `GetDevice` | Summary + конфигурация (`CameraSetup` или `GenericConfig`); `found=false` для неизвестного id |
| `CreateDevice` | Валидирует пару `kind`/`integration` по реестру, identity по манифесту, конфигурацию; пишет `device` + деталь в одной транзакции; `ALREADY_EXISTS` при занятом id |
| `UpdateDevice` | `id` обязателен; `kind`/`integration` и identity неизменяемы; `name`/`enabled`/конфигурация — декларативны; no-op не двигает `config_revision`. Назначение меняется только явно: `instance_app_id` задаёт, `clear_instance_assignment=true` снимает (NULL); оба одновременно, пустая строка в `instance_app_id` — `INVALID_ARGUMENT` |
| `SetDeviceEnabled` | Только `device.enabled`; без записи конфигурации; bump ревизии и событие |
| `DeleteDevice` | Полное удаление: `device` (каскад в `camera_setup`/`camera_stream`/… или `device_config`) в одной транзакции |

**Идентичность:** `caller` — `id` обязателен и UUID (камера); `server` — `id` должен быть пуст,
VmsCfg генерирует UUID; `uuid5` — `id` пуст, UUIDv5 считается по правилу манифеста (реализация
из `VmsIntegration.Manifest`; для BACnet в D3 она станет единственной копией). Попытка сменить
identity-поле при `editable_on_update: false` — `INVALID_ARGUMENT`.

**Коды ошибок:**

| Код | Когда |
|---|---|
| `INVALID_ARGUMENT` | неизвестная пара `kind`/`integration`; невалидная конфигурация; неверный UUID; неизвестный `server_id`; `typed`/`generic` не соответствует виду |
| `NOT_FOUND` | неизвестный `device_id`; назначенный `instance_app_id` не зарегистрирован |
| `ALREADY_EXISTS` | `CreateDevice` с занятым `id` |
| `FAILED_PRECONDITION` | несколько экземпляров без явного назначения; попытка изменить identity; неизменяемое поле |

**Пара `kind`/`integration`** берётся из `ListDeviceKinds` (descriptor); неизвестная пара —
`INVALID_ARGUMENT`. `config_storage: typed` допускается только для core-owned вида (`camera`),
`generic` — для остальных; несовпадение варианта `oneof` с дескриптором — `INVALID_ARGUMENT`.

### 4. Камера — core-owned вид; одна транзакция

`CameraLifecycleHandler` — обёртка над существующим `CameraConfigService`, а не новая запись
камеры:

- `CameraConfigService.ConfigureCameraAsync` сохраняет все побочные эффекты: проверку
  `server_id`, хранилище по умолчанию, инвалидацию кэша, уведомление старого узла при смене
  сервера. `BumpCamNodeVersionAsync`/ключ `cam-node-version` удаляются: версию
  `device-config-version` пишет `DeviceConfigNotifier` на каждую камерную запись.
- Внутри него `CameraStorage.SetupCameraAsync` пишет `device` и `camera_setup` (+ `camera_stream`)
  **в одной транзакции**. Шов — один `VmsCfgDbContext`: `device` через LINQ, камера через
  `db.Database.ExecuteSqlRawAsync` на том же `GetDbConnection()`/`GetDbTransaction()`;
  `CameraStorage` получает перегрузку с явным соединением/транзакцией, вместо того чтобы
  открывать свои. `TransactionScope`/DTC не вводятся. Raw SQL остаётся допустимым исключением:
  это существующий bulk-upsert камеры, а не новый запрос. Тесты хранилища — только на Postgres
  (`IsRelational`), InMemory — для чистых правил; InMemory транзакций не поддерживает.
- `CameraStorage.RemoveCameraAsync` заменяется удалением строки `device` (каскад FK уносит
  `camera_setup` и все дочерние таблицы) в одной транзакции; для тестов на InMemory допустимо
  явное удаление `camera_setup` + `device` в той же транзакции.
- `camera_setup.disabled` удаляется миграцией; чтение `disabled` в
  `CameraStorage.ReadCameraSetup`/`ListCamerasAsync`/`GetCameraAsync` заменяется на
  `device.enabled`. `camera_stream.disabled` остаётся.
- `camera_setup.name` остаётся и синхронизируется с `device.name` при записи; summary —
  авторитетен. `GetDevice` заполняет `CameraSetup.name`/`camera_id` из summary.
- `CameraConfigService` получает seam для тестов: `IConfigNotifier` (камерные сигналы) и
  `IDeviceConfigNotifier` (новое событие). `ConfigNotifier`/`DeviceConfigNotifier` реализуют
  интерфейсы; это позволяет тестам утверждать «старый узел уведомлён», не поднимая Dapr.
  `ConfigureCameraAsync` — конфигурационная запись и публикует оба сигнала; runtime-методы
  `CfgServiceImpl` публикуют только `server-config-changed`/свои события.
- `SetDeviceEnabled`/`DeleteDevice` для камеры переиспользуют уведомления
  `CameraConfigService`; отдельного пути записи `camera_setup` нет. Они публикуют оба сигнала
  явно: `server-config-changed` (исключённые потребители) и `device-config-changed`
  (переключённые); `DeleteDevice` вычисляет `container_ids` до удаления.
- Демо-установщик (`DemoCameras` → `CameraConfigService.ConfigureCameraAsync`) продолжает
  работать без изменений поведения.

### 5. `config_revision`

Правила — из родительского плана; D1 их реализует и проверяет:

- растёт один раз за транзакцию, если изменилось хотя бы одно декларативное поле `device` или
  типовой/manifest-driven конфигурации; сравнение — до записи; no-op не двигает;
- не растёт от runtime: `camera_states`, alarm/manual overrides, `schedule_active`,
  `effective_webrtc_stun_url`, stream stats;
- не растёт от чужой конфигурации: назначение storage/archive, placement, `instance_app_id`;
- `CreateDevice` — 1; `SetDeviceEnabled` — да; `name` — да.

Классификация пишущих камерных RPC (таблица обязательна в тестах):

| Запись | Ревизия |
|---|---|
| `CreateDevice`/`UpdateDevice` (камера): server, onvif_conn, cred, media_mtx, poll/filter, ROI/edge, streams, recordable, declared sizes, базовый recording profile | да |
| `SetDeviceEnabled`, смена `name` | да |
| `SetStreamOverride`/`ClearStreamOverride`/`SetStreamRecordingProfile`/`SetCameraContinuousRecording` | да (конфигурация потока) |
| `GetOrAssignMediaMtxServer` (назначение MediaMTX камере) | да |
| `SetCameraSchedules` (набор расписаний камеры) | да |
| `SetOnvifSubscribed`/`SetOnvifPollConfig`/`UpsertOnvifAlarmFilter`/`RemoveOnvifAlarmFilter` | да |
| `ActivateAlarmOverride`/`ExpireAlarmOverrides`, `schedule_active` | нет (runtime) |
| `SetCamState`/`SetCamArmMode`/`SetCamArmed`, `SetDeviceSettings` (имена частей) | нет (runtime/карта) |
| Назначение storage/archive, `UpsertPtzTrackingPolicy`/`UpsertPtzSlaveBinding`, `UpsertPtzCalibration`, analytics watch | нет (свои владельцы/события) |
| `instance_app_id` | нет (маршрутизация) |

Сравнение камеры — `CameraConfigFingerprint` (детерминированная сериализация декларативных
полей; runtime-поля вычищаются). Он обязан пережить «absent means no opinion»: отсутствующий
`store_tracks`, `declared_width/height = 0`, переставленные потоки и `stream.disabled` не
считаются изменением. Сравнение — под `SELECT FOR UPDATE` (или в той же транзакции записи),
иначе два одновременных сохранения могут посчитать ревизию дважды/ни разу. Сравнение
generic-конфигурации — канонический JSON (`DeviceConfigCanonicalizer`, сортировка ключей
рекурсивно). Тест: повторная запись тех же значений не двигает ревизию; изменение любого
декларативного поля двигает ровно на 1; отсутствующий `store_tracks` и нулевые declared-размеры
не двигают.

### 6. События: `device-config-changed` и `server-config-changed`

**Граница: конфигурация/маршрутизация — отдельно, runtime — отдельно.**

`device-config-changed` публикуется **только** при изменении декларативной конфигурации или
маршрутизации устройства:

- `CreateDevice`/`UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice`;
- конфигурационные камерные записи из таблицы ревизий: потоки, MediaMTX-назначение, расписания
  камеры, ONVIF poll/filter;
- `EnrollNode`/`RemoveNode`/повторный pairing — маршрутизация камер (пустой payload = «всё»).

Runtime-изменения (`SetCamState`/`SetCamArmed`, alarm/manual overrides, `schedule_active`,
stream stats, `device_settings`, PTZ policy, analytics watch) **не** публикуют
`device-config-changed` и не двигают ревизию; они идут по своим существующим событиям:
`camera-state-changed`, `device-settings-changed`, `analytics-watch-changed`,
`recording-schedule-changed`, `server-config-changed`. В частности,
`ConfigNotifier.InvalidateFsCache`/`NotifyCameraChanged` остаются сигналом
`server-config-changed` и **не** становятся точкой публикации нового события; новое событие
публикуют явно только классифицированные конфигурационные пути (`IDeviceConfigNotifier`).

`DeviceConfigNotifier` (по образцу `DeviceSettingsNotifier`):

- пишет `device-config-version` в state store (новый GUID) и публикует
  `device-config-changed`;
- payload (snake_case, явные `JsonPropertyName`):
  `{ "kind": "...", "integration": "...", "device_ids": [...], "container_ids": [...] }`;
  `device_ids` пуст — «всё этого вида/интеграции», весь payload пуст — «всё»;
  `container_ids` — **адресация**, не состояние: камера → `server_id`, manifest → пусто;
  `container_id` — непрозрачный контейнер развёртывания, сегодня `server_id` камеры; код не
  должен предполагать, что это всегда media server;
- `container_ids` вычисляются **до** удаления/записи; при переносе камеры между узлами
  перечисляются старый и новый `container_id` (старый узел иначе не отпустит камеру до sweep);
- событие — только сигнал: подписчик перечитывает `ListDevices`/`GetDevice`.

`device-config-version` в D1 читается `OnvifRouter` (кэш маршрутизации), в D2 — ресинком
VmsMap; ключ не «висит без читателя».

**Отказоустойчивость публикации.** Запись в PostgreSQL — источник истины; версия и событие
публикуются **после commit** и best-effort. Ошибка записи версии или публикации не откатывает
уже сохранённую конфигурацию и логируется. Восстановление:

- `device-config-version` — обнаружение пропущенного события: VmsMap-ресинк (D2) и
  `OnvifRouter` (D1) читают ключ;
- периодическая полная сверка — **в D1** `StartupResyncService` получает повторяющийся проход
  (5 минут), а не только стартовый; `RemoveUnknownAsync` идёт по `id` и идемпотентен;
- у VmsFs кэши не имеют TTL, поэтому `CameraConfigSubscriber` получает fallback
  `InvalidateAll` раз в 5 минут; у VmsOnvif уже есть минутный fallback; web_srv читает
  `device-config-version`;
- повторное событие безопасно: подписчик только перечитывает конфигурацию, запись идемпотентна.

Transactional outbox не вводится: при текущем объёме версия + периодический resync достаточны,
но отказ публикации проверяется тестом (fake notifier бросает — строка конфигурации остаётся,
следующий проход её видит).

`server-config-changed`:

- остаётся для серверов/MediaMTX, runtime-изменений и четырёх исключённых потребителей;
- VmsFs подписывается на **оба**: `device-config-changed` — конфигурация, `server-config-changed`
  — runtime/расписание (границы записи);
- VmsOnvif и VmsMap от `server-config-changed` отписываются: их runtime-сигналы —
  `camera-state-changed` и `device-settings-changed`;
- расписание (`NotifyCamerasChangedAsync`) публикует только `server-config-changed` — это
  runtime, не конфигурация;
- когда четыре исключённых потребителя перейдут (future_plans), камерная часть
  `server-config-changed` удаляется; новых видов это не касается.

Ключ `cam-node-version` удаляется: `OnvifRouter` в web_srv читает `device-config-version`,
который пишется на каждую конфигурационную/маршрутную камерную запись. Зачисление/удаление
узла и повторный pairing (`EnrollNode`/`RemoveNode`/`NodeRegistry`) публикуют
`device-config-changed` с пустым payload («всё»), потому что меняется маршрутизация камер;
одного ключа достаточно. Разделение версий под маршрут и под конфигурацию — оптимизация
позже, если появится реальная нагрузка.

### 7. Generic-конфигурация и `device_config`

- Все manifest-driven виды (включая `test_sensor`, будущие BACnet/радар) хранят значения в
  `device_config`; таблицы на вид нет.
- Валидация при записи — по `DeviceFieldDescriptor`: обязательность, тип
  (`string|integer|boolean|enum`), `pattern` (`\A(?:…)\z`, таймаут 100 мс), `min`/`max`,
  `enum_values`, неизвестные поля отклоняются. `secret` пока не принимается (как в D0).
- Отсутствующие необязательные поля заполняются `default_value` при создании, чтобы адаптер
  получил полный объект; при обновлении — тот же нормализатор.
- `device_config.schema_version` = `config_schema_version` вида на момент записи.
- Валидатор/канонизатор — в `VmsIntegration.Manifest` (VmsCfg уже ссылается на эту библиотеку),
  чтобы VmsCfg и будущий SDK не расходились. Файлы: `DeviceConfigValidator.cs`,
  `JsonCanonicalizer.cs`.

### 8. `ListDevices` и потребители

- Список — только `DeviceSummary`; полная конфигурация — `GetDevice`. Это контракт, а не
  временное ограничение.
- Для узловых потребителей (`VmsFs`, `VmsOnvif`, video_srv, VmsMap) `ListDevices` принимает
  `container_id` (камера — `server_id`), иначе они получали бы весь парк на 100 000 камер и
  фильтровали клиентом.
- Keyset-пагинация: `order_by=name` (по умолчанию) — `(name, id)` для UI; `order_by=id` —
  только `id` для полного обхода. `page_size` 0 → 100, максимум 500; `next_page_token`
  непрозрачен и зависит от порядка. **Полный resync и `RemoveUnknownAsync` идут по `id`**:
  `name` изменяем, и переименование между страницами могло бы пропустить устройство, которое
  resync затем удалил бы как «неизвестное». UI читает по имени. Тест: переименование между
  страницами не пропускает и не дублирует запись при `order_by=id`.
- Индекс на `camera_setup (server_id, camera_id)` добавляется: фильтр по узлу — существующий
  сценарий, а индекса не было. Для обхода по `id` с фильтром `kind` — `(kind, id)`.
- **N+1 осознан.** `CameraInfo` карты и видеоконвейера требует потоков и ONVIF-полей, которых в
  summary нет. В D1 `VmsCfgCameraCatalog` делает `ListDevices` страницами + `GetDevice` на
  камеру с ограниченной параллельностью. **Страницы листаются до пустого `next_page_token`**:
  `StartupResyncService.RemoveUnknownAsync`, `OnvifEventSubscriptionService.RefreshAllCamerasAsync`,
  `VmsFs/LivenessSweeper`, `EdgeImportScheduler` и `video_srv` считают полученный набор полным и
  иначе удалят/не увидят камеры за первой страницей. Тест — число камер больше `page_size` и
  отсутствие удалений. Все «list all» потребители (`VmsCfgCameraCatalog.ListAsync`, VmsFs,
  VmsOnvif, video_srv) листают с `order_by=id`; UI — по имени. D2 оставляет `CameraInfo`
  камерным адаптером (потоки/ONVIF/geo) и разделяет в `IDeviceCatalog` «список summary» и
  «конфигурация одной камеры», чтобы стартовый ресинк карты не тянул конфигурацию всего парка,
  а presence/geo читали её по требованию.

### 9. Универсальный путь VmsMap (D2)

Модуль внутри VmsMap; внешние адаптеры не меняются при возможном выносе.

| Компонент | Замена | Ответственность |
|---|---|---|
| `IDeviceCatalog` / `VmsCfgDeviceCatalog` | общий путь VmsMap | `ListDevices`/`GetDevice`/`ListDeviceKinds`/`ResolveIntegrationRoute`; дескрипторы с TTL; `device-config-version` |
| `ICameraCatalog` / `VmsCfgCameraCatalog` | остаётся камерным адаптером над `IDeviceCatalog` | `CameraInfo` (потоки, ONVIF, geo) для геометрии, presence, диаграмм, настроек и демо; общий путь его не использует |
| `DeviceConfigSubscriber` | `CameraChangeSubscriber` (конфиг) | `device-config-changed` → сигнал `DeviceResyncService`; payload — адресация |
| `DeviceResyncService` | `StartupResyncService` + камерный resync | один сериализованный проход: старт, событие, тик, смена версии; сигналы схлопываются |
| `DeviceSnapshotGate` | камерный гейт в подписчике | устройство известно и включено, `generation` совпадает, `config_revision` не старше; снимок не создаёт устройство |
| `IDeviceTranslator` + `GenericDeviceTranslator` + `CameraDeviceTranslator` | камерная ветка `DeviceEventReconciler` | `(kind, integration)` → узлы, части, состояния, тревоги, features |
| `IDeviceRemovalHandler` + `GenericDeviceRemovalHandler` + `CameraDeviceRemovalHandler` | `DeviceNodeService.RemoveCameraAsync` | поддерево, реплики, диаграммы, `device_node`; камера дополнительно наблюдения |
| `IDevicePresenceSource` + `GenericPresenceSweep` | `CameraPresenceSweep` (для не-камер) | живость manifest-видов по последнему снимку; камера сохраняет свой sweep |
| `DeviceFeatureStore`, `DeviceStateDictionary` | — | `device_feature`, материализация состояний из дескрипторов |
| `CameraStateSubscriber` | часть `CameraChangeSubscriber` | `camera-state-changed` (arming/alarms) остаётся камерным |

**Поток:** `device-config-changed` → каталог → `EnsureDeviceAsync`/`EnsurePartsAsync` →
снимок → `DeviceSnapshotGate` → переводчик → состояние/тревога/журнал → реплики/диаграмма.

`DeviceNodeService` теряет камерные методы: `EnsureDeviceAsync(kind, id, name, containerId,
parts, generation)`, `EnsurePartsAsync`, `RemoveDeviceAsync(kind, id, handler)`. Родитель —
`ServerNodeId.For(containerId)` для непустого контейнера (камера), иначе корень (manifest).
Камерный переводчик вызывает те же общие методы; `EnsureCameraAsync`/`RemoveCameraAsync`
исчезают.

`DeviceEventReconciler` становится диспетчером: `camera` → `CameraDeviceTranslator`, `bacnet` →
существующая ветка **без изменения поведения** (D3 сделает `FirePanelTranslator`), остальные →
`GenericDeviceTranslator`. `DeviceEventSubscriber` перестаёт отбрасывать не-камерные события и
передаёт их диспетчеру.

**Гейт и поколение.** `device_node.generation` — новая **nullable** колонка (не
`NOT NULL DEFAULT gen_random_uuid()`: случайное значение не совпадёт с каталогом и отбросит все
снимки). Снимок/событие применяется, только если `(kind, device_id)` известно каталогу,
устройство включено, `generation` совпадает (NULL-поколение первая запись штампует, отсутствие
`generation`/`config_revision` или `config_revision = 0` у отправителя — не проверять) и
`config_revision` не старше известного. Новое поколение сбрасывает
`last_epoch`/`last_seq`/`last_observed_at`, доменные состояния и тревоги канонического узла
(журнал сохраняется). Снимок неизвестного устройства отбрасывается и логируется. Для BACnet в
D2 старый путь сохраняется: его снимки пока не несут `generation`; гейт включает D3, когда
`VmsBacnet` начнёт их присылать. Это осознанная поэтапность, а не шим. `VmsOnvif` получает
`generation`/`config_revision`/`features` из `GetDevice` в том же изменении D2; иначе гейт
отбросит камерные снимки.

**Generic-переводчик.** Читает дескриптор вида:

- материализует `StateDescriptor` в `object_state_descriptions`: класс `alarm` → красный и
  `alarm=true`, `warning` → янтарный, `info` → синий, `normal` → зелёный; `alarm`-класс даёт
  агрегацию тревоги штатным `StatesUpdateService`, отдельного `AlarmSource` не вводится;
- части — по `object_types` (kind, `parent`, глубина), `parent_token` задаёт вложенность;
  части создаются в порядке «родитель до ребёнка»;
- состояние части — `part.State` из снимка/события; неизвестный код логируется, остальные части
  применяются, узел показывает `UNKNOWN` (warning, без тревоги);
- `present=false` → `DeviceFaultService` (существующий fault), узел и история остаются;
- `features` снимка заменяют строки `device_feature` канонического узла;
- `reachable=false` → `connection_loss_state` вида на каноническом узле; возврат → `CONNECTED`
  и снятие состояния потери.

**Синтетический вид.** `test_sensor` проходит путь без специализированного кода VmsMap:
создание через `CreateDevice` → узел → часть `probe` → состояние `TEST_SENSOR_OPEN` →
alarm-класс (см. ниже) → команда через адаптер → `DeleteDevice` → поддерево удалено.
- `manifest.yml` добавляет поле `alarm_threshold` (по умолчанию 500, 0..1000), состояния
  `TEST_SENSOR_OK` (normal), `TEST_SENSOR_OPEN` (warning) и `TEST_SENSOR_ALARM` (alarm) и
  команду `set_value`. **Это изменение делается ещё в D1**, до долгоживущей регистрации
  экземпляра: иначе манифест с экземпляром заморожен и потребует ручной процедуры D0. В dev
  строка `integration_manifest` для `test` удаляется один раз; тестовая БД пересоздаётся.
  Коды состояний глобально уникальны (`EnsureNoStateClassConflictAsync`).

**Снимок и события (wire).** В конверт добавляются:

- `generation`, `config_revision`;
- `features`;
- `parts[].parent_token`, `parts[].state`;
- у `device-event` — `state` (для generic) и существующие `epoch`/`seq`/`observed_at`;
- `reachable` уже есть.

`VmsOnvif.DeviceEventPublisher`/`DeviceIoDiscoveryService` начинают присылать
`generation`/`config_revision`/`features` (из `GetDevice`), `parent_token` не нужен камере.
Это конфигурационная проводка, а не изменение ONVIF-протокола. `VmsTestSensor` публикует тот
же конверт сам.

**Presence.** Камера сохраняет `CameraPresenceService`/`Sweep` (видео + probe + enabled) и
реализует `IDevicePresenceSource` как адаптер. Для manifest-видов `GenericPresenceSweep` раз в
30 с смотрит канонические узлы с `last_observed_at` старше константы (90 с), ставит
`connection_loss_state`; возврат снимка снимает его. Отключённое устройство получает
`DISABLED` и не участвует в опросе. Индекс `device_node (last_observed_at) WHERE
part_kind='device'` — для sweep, а не для UI.

**Удаление.** `GenericDeviceRemovalHandler` повторяет существующий `RemoveCameraAsync` без
камерных таблиц: реплики `owner_id`, части, `device_node`, `device_diagram` и их реплики,
поддерево. `CameraDeviceRemovalHandler` дополнительно удаляет `camera_placement`,
`ptz_geo_observation`, `ground_observation` по `camera_id`. Удаление инициируется
`device-config-changed`; полная сверка — страховка от потерянного события.

### 10. Команды в D2

D2 доказывает **контракт команды и её выполнение адаптером**, а не пользовательский маршрут:

- bench/тест получает маршрут через `ResolveIntegrationRoute` (SDK/клиент),
  вызывает `DeviceIntegration.ExecuteCommand`, повторяет с тем же `request_id` и проверяет
  сохранённый результат и отсутствие повторного выполнения; при недоступном адаптере —
  `accepted=false`/`UNAVAILABLE`.
- Полный путь `web_srv → VmsMap → адаптер` с проверкой прав на узле и `CommandDescriptor` в
  GUI — **D4**. В D2 `ExecuteDeviceCommand` в VmsMap не добавляется. Критерий D2
  «узел → состояние → команда» читается как «команда проверена через адаптер», что и
  фиксируется в родительском плане.

### 11. Синтетический адаптер и SDK

Чтобы `test_sensor` был живым эталоном, а не полуфабрикатом:

- `VmsIntegration.Contracts` получает:
  - `IntegrationDeviceSource` — чтение `ListDevices`/`GetDevice`, подписка на
    `device-config-changed`, фильтр по `integration`, ретраи; интервал опроса — свойство options
    (production-значение 10 с, тесты уменьшают);
  - `DeviceStatePublisher` — публикация `device-snapshot`/`device-event` с `epoch`/`seq`,
    snake_case, тем же конвертом, что у VmsOnvif.
  Оба регистрируются в `AddVmsIntegration`; тесты SDK покрывают фильтр, ретраи, форму payload.
- `VmsTestSensor`:
  - читает свои устройства из VmsCfg; на создание/изменение публикует снимок;
  - части — `probe`; состояние — `TEST_SENSOR_OK` (normal) при `value < threshold`,
    `TEST_SENSOR_OPEN` (warning) при `value >= threshold`, `TEST_SENSOR_ALARM` (alarm) при
    `value >= alarm_threshold`; `features: [telemetry]`;
  - `set_value` (идемпотентная команда, параметр `value` 0..1000) меняет показание и публикует
    событие/снимок; `set_threshold` меняет порог; `ping` идемпотентен (существующая
    дедупликация `(device_id, request_id)`);
  - `Health`/`Discover` сохраняются.
- Стенд: `docker compose --profile app --profile test up -d`; bench создаёт `test_sensor`
  через `CreateDevice` (прямой gRPC), проверяет узел/часть/состояние/тревогу в VmsMap,
  команду через адаптер и удаление. Код VmsMap для `test_sensor` не пишется.

### 12. Фикстуры и миграционные последствия

- FK `camera_setup.camera_id → device(id)` ломает прямые вставки `camera_setup` в тестах.
  Минимальная правка: общий helper `InsertCameraAsync(dataSource, id, serverId, enabled, name)`
  в `VmsCfg.Tests` (вставляет `device`, затем `camera_setup`); используется в
  `CameraStateTests`, `DeviceSettingsTests`, `EventSubscriptionStorageTests`, демо-фикстурах.
  `CameraStoreTracksPostgresTests` продолжает вызывать `SetupCameraAsync`, который теперь пишет
  обе строки.
- `CameraStorage.ReadCameraSetup` больше не читает `disabled`; `ListCamerasAsync`/`GetCameraAsync`
  джойнят `device` за `enabled`/`name`, либо `enabled` отдаётся только summary. Внутренние
  потребители (`ScheduleDb`, `NodeRegistry`) продолжают работать на `camera_setup`.
- `ScheduleDb.ListCameraServersAsync` и `NodeRegistry` не меняются: `camera_setup` остаётся.
- `VmsMap.Tests` не затрагиваются FK (другая база); `PlacementRacePostgresTests` остаётся
  прежним.
- `VmsFs.Tests/RetentionRaiseAlarmPostgresTests` переопределяет `GetCameraAsync`; заменяется на
  `GetDeviceAsync` с тем же поведением.

## Контракт gRPC: сводка изменений

| Было | Стало |
|---|---|
| `ListCameras(ListCamerasRequest)` | `ListDevices(ListDevicesRequest)` |
| `GetCamera(SourceRequest)` | `GetDevice(GetDeviceRequest)` |
| `SetupCamera(CameraSetup)` | `CreateDevice(CreateDeviceRequest)` / `UpdateDevice(UpdateDeviceRequest)` |
| `RemoveCamera(SourceRequest)` | `DeleteDevice(DeleteDeviceRequest)` |
| `CameraSetup.disabled` | `DeviceSummary.enabled`; `SetDeviceEnabled` |
| — | `instance_app_id` (внутреннее, не в summary) |

Остальные камерные RPC не удаляются: они про потоки, хранилища, расписания, мониторы, ONVIF,
PTZ и состояния, а не про жизненный цикл устройства.

## Схема БД

### `dotnet/VmsCfg/Grpc/migrations/0002_device.sql`

```sql
CREATE TABLE device (
  id              uuid        PRIMARY KEY,
  kind            text        NOT NULL,
  integration     text        NOT NULL,
  name            text        NOT NULL DEFAULT '',
  enabled         boolean     NOT NULL DEFAULT true,
  generation      uuid        NOT NULL,
  config_revision bigint      NOT NULL DEFAULT 1,
  created_at      timestamptz NOT NULL DEFAULT now(),
  instance_app_id text        NULL,
  CHECK (kind ~ '^[a-z][a-z0-9_]*$'),
  CHECK (integration ~ '^[a-z][a-z0-9_]*$'),
  CHECK (config_revision > 0)
);

CREATE INDEX idx_device_kind_name ON device (kind, name, id);
CREATE INDEX idx_device_kind_id ON device (kind, id);
CREATE INDEX idx_device_integration ON device (integration, id);
CREATE INDEX idx_device_instance
  ON device (integration, instance_app_id) WHERE instance_app_id IS NOT NULL;

INSERT INTO device (id, kind, integration, name, enabled, generation)
SELECT camera_id, 'camera', 'onvif', name, NOT COALESCE(disabled, false), gen_random_uuid()
FROM camera_setup;

-- Сохранить назначение там, где экземпляр уже зарегистрирован.
UPDATE device d
SET instance_app_id = n.onvif_id
FROM camera_setup c
JOIN media_server_node n ON n.server_id = c.server_id
WHERE d.id = c.camera_id
  AND d.kind = 'camera'
  AND EXISTS (
    SELECT 1 FROM integration_instance i
    WHERE i.integration_id = 'onvif' AND i.app_id = n.onvif_id
  );

ALTER TABLE device
  ADD CONSTRAINT device_instance_fk
  FOREIGN KEY (integration, instance_app_id)
  REFERENCES integration_instance (integration_id, app_id)
  ON DELETE SET NULL (instance_app_id);

ALTER TABLE camera_setup
  ADD CONSTRAINT camera_setup_device_fk
  FOREIGN KEY (camera_id) REFERENCES device (id) ON DELETE CASCADE;

ALTER TABLE camera_setup DROP COLUMN disabled;

CREATE INDEX idx_camera_setup_server ON camera_setup (server_id, camera_id);
```

Порядок важен: устройство создаётся и заполняется до FK `camera_setup → device`; составной FK
добавляется после назначений. `created_at` существующих камер — момент миграции (реального
времени создания нигде нет); `generation` — новый UUID, `config_revision` — 1.

### `dotnet/VmsCfg/Grpc/migrations/0003_device_config.sql`

```sql
CREATE TABLE device_config (
  device_id      uuid    PRIMARY KEY REFERENCES device (id) ON DELETE CASCADE,
  schema_version integer NOT NULL,
  config         jsonb   NOT NULL,
  CHECK (jsonb_typeof(config) = 'object'),
  CHECK (schema_version > 0)
);
```

### `dotnet/VmsMap/Grpc/migrations/0001_device_states_features.sql`

```sql
ALTER TABLE device_node ADD COLUMN generation uuid NULL;

CREATE TABLE device_feature (
  node_id  uuid NOT NULL REFERENCES objects (id) ON DELETE CASCADE,
  feature  text NOT NULL,
  PRIMARY KEY (node_id, feature)
);

CREATE INDEX idx_device_node_stale
  ON device_node (last_observed_at) WHERE part_kind = 'device';

INSERT INTO object_state_descriptions (state, state_descr, state_color, alarm) VALUES
  ('UNKNOWN',  'Unknown',  '#808080', false),
  ('OFFLINE',  'Offline',  '#808080', false),
  ('DISABLED', 'Disabled', '#808080', false);
```

`DISCONNECTED` уже есть и остаётся агрегируемым; `UNKNOWN`/`OFFLINE`/`DISABLED` — не тревоги.
Доменные состояния новых видов (`TEST_SENSOR_OPEN`/`TEST_SENSOR_ALARM`) не требуют миграции:
их материализует каталог из манифеста.

## VmsCfg: файлы и типы D1

```
dotnet/VmsCfg/Grpc/
  DeviceRegistryStorage.cs        # EF: device, device_config; CRUD, list, revision
  DeviceLifecycle.cs              # DeviceDraft, IDeviceLifecycleHandler, dispatch
  CameraLifecycleHandler.cs       # поверх CameraConfigService
  ManifestDeviceLifecycleHandler.cs
  CameraConfigFingerprint.cs      # детерминированное сравнение декларативных полей
  DeviceConfigNotifier.cs         # тема + версионный ключ; реализует IDeviceConfigNotifier
  IDeviceConfigNotifier.cs        # seam для ConfigNotifier и ManifestDeviceLifecycleHandler
  IConfigNotifier.cs              # seam для CameraConfigService (server-config-changed)
  DeviceIdentity.cs               # caller/server/uuid5
  CameraDeviceSettingsStorage.cs  # переименованный DeviceStorage
  VmsCfgDbContext.cs              # DbDevice, DbDeviceConfig
```

`VmsIntegration.Manifest`:

```
DeviceConfigValidator.cs
JsonCanonicalizer.cs
```

`IntegrationRegistry`:

- `RegisterAsync` — после upsert экземпляра вызвать назначение не назначенных устройств (SQL
  выше) в той же транзакции;
- `ResolveRouteAsync` — реализовать маршрут по `device.instance_app_id` (решение 2).

`CfgServiceImpl`:

- реализует шесть новых RPC; старые четыре удаляются;
- `NotifyCamerasChangedAsync` — runtime-сигнал расписания: публикует только
  `server-config-changed` (VmsFs runtime + video_srv), не `device-config-changed`;
- камерные пишущие RPC классифицируются по таблице ревизий; для каждой записи — либо bump,
  либо явная runtime-классификация (тест).

`Program.cs`:

- `AddSingleton<IDeviceLifecycleHandler, ...>` или фабрика обработчиков;
- `AddSingleton<DeviceRegistryStorage>`, `DeviceConfigNotifier`, `IConfigNotifier`;
- `CameraDeviceSettingsStorage` вместо `DeviceStorage`;
- `CameraLifecycleHandler`, `ManifestDeviceLifecycleHandler`;
- регистрация интерфейсов для тестов.

`CameraStorage`:

- `SetupCameraAsync(CameraSetup, DeviceWrite, ct)` — общая транзакция с `device`;
- `RemoveCameraAsync` — удаление `device` (каскад) или обеих строк;
- чтение `enabled`/`name` из `device`, без `disabled`;
- `GetCameraAsync` остаётся внутренним помощником (`GetDevice`, `CameraConfigService`,
  `CameraConfigFingerprint`); `ListCamerasAsync` удаляется, если после переключения
  `CfgServiceImpl.ListCameras` вызовов не остаётся; RPC `ListCameras` больше нет.

## Потребители D1: конкретные файлы

| Файл | Изменение |
|---|---|
| `dotnet/web_srv.Server/Grpc/CameraManager.cs`, `ICameraManager.cs` | `Add` → Create/Update по существованию; `SetSetup` → Update; `Remove` → Delete; `List`/`Get` → List+GetDevice; `CameraSetupDto.Enabled` |
| `dotnet/web_srv.Server/Grpc/OnvifRouter.cs` | кэш маршрутизации читает `device-config-version` вместо `cam-node-version`; старый ключ удаляется |
| `dotnet/web_srv.Server/Controllers/LiveController.cs` | без смены маршрутов; DTO `Enabled` |
| `dotnet/web_srv.Types/Dto/CameraSetupDto.cs` | `Disabled` → `Enabled` |
| `dotnet/web_srv.client/src/dto/dtos.tsx`, `store/liveSlice.ts`, `components/CameraSetupPanel.tsx` | `disabled` → `enabled`; сохранение формы — Update/Create через web_srv |
| `dotnet/VmsMap/Clients/VmsCfgCameraCatalog.cs`, `ICameraCatalog.cs` | `GetDevice`/`ListDevices`; `CameraInfo.Disabled = !enabled` |
| `dotnet/VmsMap/Adapter/CameraChangeSubscriber.cs` | тема `device-config-changed` (конфигурация); `camera-state-changed` и `device-settings-changed` остаются; подписка на `server-config-changed` снимается |
| `dotnet/VmsFs/CameraConfigSubscriber.cs` | подписка на `device-config-changed` (конфигурация) **и** сохранение `server-config-changed` (runtime/расписание); fallback `InvalidateAll` раз в 5 минут; те же кэши |
| `dotnet/VmsFs/CameraSetupCache.cs`, `Grpc/CameraConfigCache.cs`, `LivenessSweeper.cs`, `EdgeImportScheduler.cs` | `GetDevice`/`ListDevices` + `GetDevice` по камере |
| `dotnet/VmsOnvif/CameraConfigSubscriber.cs` | тема `device-config-changed` (конфигурация); `camera-state-changed` остаётся; подписка на `server-config-changed` снимается |
| `dotnet/VmsOnvif/CameraConnCache.cs`, `OnvifMetadataGateCache.cs`, `OnvifEventSubscriptionService.cs`, `DeviceIoDiscoveryService.cs` | `GetDevice`/`ListDevices` |
| `dotnet/VmsPtzTrackingSingleton/CameraPtzRouter.cs`, `TrackSettingsCache.cs` | `GetDevice`; событие остаётся `server-config-changed` |
| `dotnet/VmsAnalyticsSingleton/CameraServerCache.cs`, `WatchReconciler.cs` | `GetDevice`; событие остаётся |
| `dotnet/VmsSingleton/EventRouting/MediaServerRegistry.cs` | `GetDevice` |
| `dotnet/VmsSingleton/RecordingScheduleService.cs` | без изменения: вызывает `NotifyCamerasChanged`, который в D1 публикует `server-config-changed` (runtime), не `device-config-changed` |
| `video_srv/grpc_layer/cfg_client.cpp` | `list_cameras` → `ListDevices(kind=camera, container_id=server)` + `GetDevice`; возвращает `{CameraSetup, enabled}` |
| `video_srv/config_subscriber.cpp` | событие остаётся `server-config-changed` (исключённый потребитель); `disabled` больше не читается из `CameraSetup`, а из summary |
| `dotnet/VmsUtils/MediaMtxConfigSubscriber.cs` | без изменения: не читает камерные RPC, остаётся на старом событии |

`VmsUtils` не вызывает `ListCameras`/`GetCamera`; его оставляем в покое.

## VmsMap D2: файлы и типы

```
dotnet/VmsMap/Clients/
  IDeviceCatalog.cs
  VmsCfgDeviceCatalog.cs
dotnet/VmsMap/Adapter/
  DeviceConfigSubscriber.cs
  CameraStateSubscriber.cs
  DeviceResyncService.cs
  DeviceSnapshotGate.cs
  IDeviceTranslator.cs
  GenericDeviceTranslator.cs
  CameraDeviceTranslator.cs
  IDeviceRemovalHandler.cs
  GenericDeviceRemovalHandler.cs
  CameraDeviceRemovalHandler.cs
  IDevicePresenceSource.cs
  GenericPresenceSweep.cs
  DeviceFeatureStore.cs
  DeviceStateDictionary.cs
  DeviceNodeService.cs        # только общие EnsureDeviceAsync/EnsurePartsAsync/RemoveDeviceAsync
  DeviceEventReconciler.cs    # диспетчер; BACnet-ветка без изменения поведения
  DeviceEventSubscriber.cs    # не-камерные события идут в диспетчер
  DeviceMessages.cs           # generation/config_revision/features/parent_token/state
dotnet/VmsMap/Db/Models/Spatial/DBDeviceNode.cs   # generation
dotnet/VmsMap/Db/Models/DBDeviceFeature.cs
dotnet/VmsMap/Program.cs
```

`DeviceSnapshotGate` возвращает `DeviceContext` (summary, descriptor, canonical node id,
generation) и применяет правила гейта. `CameraDeviceTranslator` переносит `ApplyCameraAsync`
один-в-один: те же транзакции, курсор, `DeviceEventTranslator`, `SensorAlarmService`,
`DeviceFaultService`, события; `features` снимка он пишет тем же `DeviceFeatureStore`, что и
generic-переводчик. `GenericDeviceTranslator` работает по дескриптору.

`DeviceResyncService` читает `device-config-version` раз в 5 с и делает полную сверку раз в
5 минут; сигнал события — основной путь, тик и версия — страховка для реплик и потерянных
событий. Полная сверка листает `ListDevices` с `order_by=id` до пустого токена.

`VmsOnvif` в D2: `DeviceIoDiscoveryService` читает `GetDevice` и передаёт
`generation`/`config_revision`/`features` в `DeviceSnapshotPayload`; `DeviceEventPublisher`
добавляет поля в wire. Поведение ONVIF не меняется.

## SDK и синтетический адаптер D2

```
dotnet/VmsIntegration.Contracts/
  IntegrationDeviceSource.cs
  DeviceStatePublisher.cs
  ServiceCollectionExtensions.cs   # регистрация обоих
dotnet/VmsTestSensor/
  TestSensorService.cs            # состояние/порог/alarm
  TestSensorHost.cs               # Dapr client, pubsub
  manifest.yml                    # уже обновлён в D1: OK/OPEN/ALARM, alarm_threshold, set_value
dotnet/VmsIntegration.Contracts.Tests/
dotnet/VmsTestSensor.Tests/
```

## Тесты

### D1

`dotnet/VmsCfg.Tests` (новые, с базой, пропуск без `VMS_CFG_TEST_DSN`):

- `DeviceRegistryPostgresTests` — миграция заводит устройства из `camera_setup`; `enabled` из
  `disabled`; `disabled` удалён; FK; `ListDevices` фильтрует по `kind`/`container_id` и
  страницам; `order_by=id` не пропускает переименованную между страницами запись; `GetDevice`
  отдаёт конфигурацию; `CreateDevice`/`UpdateDevice` камеры сохраняют
  поведение (хранилище по умолчанию, уведомление старого узла — через fake `IConfigNotifier`);
  no-op не двигает `config_revision`, изменение двигает; runtime-запись не публикует
  `device-config-changed` и не двигает ревизию; `SetDeviceEnabled`; `DeleteDevice`
  каскадно удаляет камеру и дочерние строки; generic-вид создаётся и правится без таблицы;
  невалидная конфигурация отклоняется; identity `caller`/`server`/`uuid5`; неизменяемые поля;
  `instance_app_id`: единственный экземпляр назначается и сохраняется, второй не
  перераспределяет, камера получает `onvif_id` узла; `clear_instance_assignment` снимает
  назначение, пустая строка этого не делает; `ResolveIntegrationRoute`.
- `DeviceAssignmentConcurrencyPostgresTests` — два соединения: create + register, explicit
  assign + register; ровно одно назначение, ни одного потерянного NULL; блокировка берётся до
  чтения числа экземпляров.
- `DeviceConfigPublicationFailureTests` — fake `IDeviceConfigNotifier` бросает: строка
  конфигурации сохранена, ревизия выросла, ошибка залогирована; следующий полный проход
  (или `ListDevices`) видит новую конфигурацию; повторное событие идемпотентно.
- `IntegrationRegistryPostgresTests` — обновить: маршрут с непустым `device_id` теперь
  разрешается; регистрация назначает камеры; удаление экземпляра очищает `instance_app_id`;
  несовпадение `integration` — `NOT_FOUND`; устройство без назначения и с одним/несколькими
  экземплярами ведёт себя по решению 2.
- Фикстуры `CameraStateTests`, `DeviceSettingsTests`, `EventSubscriptionStorageTests`,
  демо-тесты — helper вставки `device` + `camera_setup`.
- `CameraStoreTracksPostgresTests` — без изменения сценария, зелёный.

`dotnet/VmsFs.Tests`, `dotnet/VmsOnvif.Tests`, `dotnet/VmsMap.Tests`, `dotnet/web_srv.Tests` —
обновить фейки `CfgServiceClient` на `GetDeviceAsync`/`ListDevicesAsync`.

**Компиляционные последствия, которые нельзя пропустить:**

- `CameraSetup.HasDisabled` читается в `web_srv.Server/Grpc/CameraManager.cs`,
  `VmsFs/LivenessSweeper.cs`, `VmsFs/EdgeImportScheduler.cs`,
  `VmsMap.Tests/CameraCatalogTests.cs` и `video_srv/config_subscriber.cpp` — все переходят на
  `DeviceSummary.enabled`;
- `VmsFs.Tests/RetentionRaiseAlarmPostgresTests` переопределяет `GetCameraAsync` — становится
  `GetDeviceAsync`;
- переименование `DeviceStorage` затрагивает `Program.cs`, `VmsCfg.Tests/DeviceSettingsTests.cs`
  и `Demo/DemoDevices.cs`;
- `ListDevices` листается до пустого токена во всех «list all» потребителях; тест с числом
  камер больше `page_size` доказывает, что `RemoveUnknownAsync` не удаляет камеры за страницей.

`dotnet build dotnet/ta_vms.sln`; `npm test`; `npm run build`; сборка video_srv (C++) — потому
что `cfg_client` меняет RPC.

### D2

`dotnet/VmsMap.Tests`:

- `DeviceCatalogTests` — `VmsCfgDeviceCatalog` страницы/фильтры/дескрипторы.
- `DeviceSnapshotGateTests` — неизвестное/отключённое устройство, чужое поколение, старая
  ревизия, NULL-поколение, сброс курсора и состояний при новом поколении.
- `GenericDeviceTests` — узел, часть с `parent_token`, состояние, alarm-класс и агрегация,
  features, неизвестное состояние, fault, удаление поддерева.
- `GenericPresenceTests` — OFFLINE после порога, CONNECTED при возврате, DISABLED.
- `CameraDeviceTranslatorTests` — перенос `ApplyCameraAsync` без изменения поведения;
  существующие `DeviceEventTests`/`CameraPresence*`/`DeviceNode*` остаются зелёными.
- `CameraCatalogTests` остаётся тестом камерного адаптера; добавляется `DeviceCatalogTests`;
  `DeviceNodeServiceTests` — общие методы, камерных нет.
- `MapPostgres` — миграция `0001`, `device_feature`, `generation`.
- **Жёсткие камерные ветки, которые надо развязать:** `DeviceEventReconciler.ApplyAsync`
  трактует `null` `SourceKind` как камеру и игнорирует неизвестные;
  `DeviceEventSubscriber.HandleEventAsync` отбрасывает не-камерные события;
  `DeviceNodeService.EnsureAsync`/`RemoveUnknownAsync` жёстко камерные. Все три становятся
  маршрутизацией по `(kind, integration)`; тесты с `SourceKind = test_sensor` доказывают, что
  событие доходит до generic-переводчика.
- Позиционные записи `DeviceSnapshotMessage`/`DeviceEventMessage`/`DeviceSnapshotPartMessage`
  получают новые поля **в конец** с значениями по умолчанию; существующие
  `DeviceEventTests`, `FirePanelReconcilerTests`, `FirePanelMirrorPostgresTests` компилируются и
  остаются зелёными.

`dotnet/VmsTestSensor.Tests`/`VmsIntegration.Contracts.Tests` — чтение конфигурации, фильтр по
`integration`, публикация снимка/события, команда с повторным `request_id`. Эталонные манифесты
в `IntegrationSdkTests` обновляются под `alarm_threshold`/`TEST_SENSOR_*`/`set_value`; локальная
валидация SDK и `ValidateConfig` адаптера принимают новые поля.

Стенд:

- `docker compose --profile app --profile test up -d`; создание `test_sensor` через `CreateDevice`;
  узел/часть/состояние/тревога; команда через адаптер; удаление.
- Камерная страница: создание, правка, отключение, удаление, состояние.
- Архив: `tests/fire-panel/...`? Нет — архив проверяется существующими сценариями/страницей.
- PTZ: существующие проверки.
- `python3 tests/fire-panel/fire_panel_bench.py all` — BACnet не сломан.
- `npm test`, `npm run build` — фронтенд не меняется, но прогоняется.

## Порядок работ

### D1 — ветка `device-integration/d1` от `master`

- [x] Ветка; сохранить этот документ как `docs/plans/device-integration-d1-d2.md`; исправить
      `docs/plans/device-integration.md` (границы, критерий D2, номера миграций), добавить
      `docs/future_plans/35-camera-config-event-consumers.md` и ссылку в `docs/README.md`.
- [x] `proto/vms_cfg.proto`: `DeviceSummary`/`Device`/`GenericConfig`, запросы, шесть RPC;
      пока оставить старые RPC, чтобы ветка собиралась.
- [x] `VmsIntegration.Manifest`: `DeviceConfigValidator`, `JsonCanonicalizer`; тесты без базы.
- [x] `VmsTestSensor/manifest.yml`: `alarm_threshold`, `TEST_SENSOR_OK`/`OPEN`/`ALARM`,
      `set_value`; `ValidateConfig`/тесты адаптера обновлены (публикации ещё нет).
- [x] Миграции `0002`/`0003`; `DbDevice`/`DbDeviceConfig`; `DeviceRegistryStorage`.
- [x] `DeviceIdentity`, `IDeviceLifecycleHandler`, `ManifestDeviceLifecycleHandler`,
      `CameraLifecycleHandler`, `CameraConfigFingerprint`; переименовать
      `DeviceStorage` → `CameraDeviceSettingsStorage`.
- [x] `CameraStorage`: общая транзакция device+camera, удаление через `device`, чтение
      `enabled`/`name`; `CameraConfigService` — seam `IConfigNotifier`.
- [x] `DeviceConfigNotifier`, `IDeviceConfigNotifier`, `IConfigNotifier`; публикация нового
      события **только** из классифицированных конфигурационных путей; runtime остаётся на
      `server-config-changed`/`camera-state-changed`/`device-settings-changed`;
      `StartupResyncService` получает повторяющийся проход (5 минут).
- [x] `CfgServiceImpl`: шесть новых RPC, классификация ревизий, удаление старых четырёх.
- [x] `IntegrationRegistry`: назначение при регистрации, `ResolveRouteAsync` по устройству.
- [x] web_srv: `CameraManager`, DTO, фронтенд `enabled`; REST-маршруты не меняются.
- [x] VmsMap: `VmsCfgCameraCatalog` на `GetDevice`/`ListDevices`; `CameraChangeSubscriber` на
      `device-config-changed`.
- [x] VmsFs/VmsOnvif: RPC + подписки (VmsFs — `device-config-changed` + runtime
      `server-config-changed` + fallback, VmsOnvif — только конфигурация + `camera-state-changed`);
      PTZ/Analytics/VmsSingleton/video_srv: RPC, событие остаётся.
- [x] Удалить старые proto-сообщения, `CameraSetup.disabled`, обновить фикстуры и фейки.
- [x] Тесты, `dotnet build`, C++ build, `npm test`/`npm run build`, dev-стек; коммиты по шагам.
      Проверено на стенде: миграция на живой БД с камерами, список/создание/переименование/
      отключение/удаление камеры через web_srv, `device-config-version`, реакция video_srv
      (`server-config-changed`) и VmsMap (`device-config-changed`), BACnet-узлы без ошибок.
- [x] Показать результат, дождаться мержа.

### D2 — ветка `device-integration/d2` от `master` после мержа D1

- [x] Ветка.
- [x] VmsMap миграция `0001_device_states_features.sql`, `DBDeviceNode.generation`,
      `DBDeviceFeature`, `DeviceFeatureStore`, `DeviceStateDictionary`; тесты Postgres.
- [x] `IDeviceCatalog`/`VmsCfgDeviceCatalog`; общий путь (`DeviceResyncService`,
      `DeviceConfigSubscriber`, generic-переводчик) переводится на него. `ICameraCatalog`
      остаётся **камерным адаптером** над `IDeviceCatalog` для геометрии, presence, диаграмм,
      настроек и демо: его `CameraInfo` (потоки, ONVIF, geo) нужен этим компонентам, и замена
      его summary-каталогом молча изменила бы решения presence.
- [x] `DeviceConfigSubscriber` + `CameraStateSubscriber`; `DeviceResyncService` с версионным
      ключом и схлопыванием сигналов. Камерный `server-config-changed` **не удаляется**: его
      по-прежнему читают video_srv/VmsPtzTrackingSingleton/VmsAnalyticsSingleton/VmsUtils.
- [x] `DeviceSnapshotGate`, wire-поля (`generation`, `config_revision`, `features`,
      `parent_token`, `state`), курсор и сброс поколения. Поля добавляются в конец позиционных
      записей с значениями по умолчанию: существующие `DeviceEventTests`,
      `FirePanelReconcilerTests`, `FirePanelMirrorPostgresTests` компилируются без переписывания.
- [x] `GenericDeviceTranslator`, материализация состояний, features, fault, presence.
- [x] SDK: `IntegrationDeviceSource`, `DeviceStatePublisher`, `FakeCfgService` с
      `ListDevices`/`GetDevice`/`ResolveIntegrationRoute`; `VmsTestSensor` читает конфигурацию,
      публикует снимки/события, alarm-состояние; тесты.
- [x] Доказательство `test_sensor` без кода VmsMap: создание → узел → часть → состояние →
      тревога → команда → удаление; bench.
- [x] `CameraDeviceTranslator`; `DeviceNodeService` без камерных методов; removal handlers;
      presence source; `DeviceEventReconciler`-диспетчер, BACnet-ветка без изменений.
- [x] `VmsOnvif`: `generation`/`config_revision`/`features` в снимке; поведение ONVIF не
      меняется.
- [x] Тесты VmsMap, SDK, адаптера; камерная страница, архив, PTZ, `fire_panel_bench.py all`.
- [x] Показать результат; документация.

## Готово, когда

### D1

- `dotnet build dotnet/ta_vms.sln`; тесты VmsCfg, VmsBacnet, VmsMap, web_srv; `VmsFs.Tests`,
  `VmsOnvif.Tests`; `CameraStoreTracksPostgresTests`, `PlacementRacePostgresTests`;
  `npm test`, `npm run build`; сборка video_srv — зелёные.
- Миграция применяется на БД с камерами: `device` заведён, `enabled = NOT disabled`,
  `camera_setup.disabled` удалён, FK работают; повторная миграция не требуется.
- `ListDevices(kind=camera, container_id)` отдаёт камеры страницами с `enabled`, `generation`,
  `config_revision`, `container_id`; `GetDevice` — их `CameraSetup`; `CreateDevice`/
  `UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice` работают с прежним поведением (хранилище по
  умолчанию, инвалидация кэша, уведомление старого узла).
- Синтетический вид с `config_storage: generic` создаётся и правится без таблицы на вид;
  `ListDeviceKinds` отдаёт дескриптор; невалидные поля отклоняются.
- `config_revision` растёт только на декларативных записях; no-op не двигает; классификация
  пишущих RPC покрыта тестом.
- `device-config-changed` публикуется **только** на конфигурацию/маршрутизацию и содержит
  `kind`/`integration`/`device_ids`/`container_ids`; `device-config-version` пишется; VmsFs
  (конфигурация + runtime), VmsOnvif и VmsMap (конфигурация) читают конфигурацию через новое
  событие, а кэш ONVIF-маршрутизации web_srv — через `device-config-version`;
  `cam-node-version` больше нет. Runtime-записи (arming, overrides, `schedule_active`, stats,
  device settings, PTZ/analytics) новое событие не публикуют. Тест payload проверяет snake_case,
  пустые `device_ids` (весь вид) и оба `container_id` при переносе камеры.
- Ошибка публикации не откатывает сохранённую конфигурацию: версия и событие — best-effort
  после commit; периодический полный проход VmsMap (5 минут), fallback VmsFs (5 минут),
  существующий fallback VmsOnvif (1 минута) и `device-config-version` восстанавливают
  подписчиков; повторное событие безопасно.
- `ListDevices` с `order_by=id` даёт стабильный полный обход: переименование между страницами не
  пропускает и не дублирует запись; полный resync и `RemoveUnknownAsync` используют только его.
- Исключённые video_srv/VmsPtzTrackingSingleton/VmsAnalyticsSingleton/VmsUtils продолжают
  работать на `server-config-changed`; критерий D2 в родительском плане исправлен, future_plans
  заведён.
- `instance_app_id`: единственный экземпляр назначается и сохраняется; второй экземпляр не
  перераспределяет; камера получает `onvif_id` своего узла; конкурентные create/register и
  assign/register не оставляют устройство без назначения; `clear_instance_assignment` явно
  снимает назначение; `ResolveIntegrationRoute` отдаёт `app_id` и `available`; `app_id` нет ни
  в summary, ни в DTO, ни в браузере.
- Старых `ListCameras`/`SetupCamera`/`RemoveCamera`/`GetCamera`, `ListCameras*`,
  `GetCameraResponse`, `CameraSetup.disabled` и `CameraSetupDto.Disabled` не осталось.
- Камерная страница, архив и PTZ работают; поведение BACnet не изменилось.

### D2

- `test_sensor` проходит создание → узел → часть `probe` → состояние → alarm-класс (агрегация)
  → команда через адаптер (идемпотентный повтор) → удаление поддерева, **без**
  специализированного кода VmsMap.
- Камера идёт через `CameraDeviceTranslator`; её страница, архив, PTZ и
  `fire_panel_bench.py all` зелёные; поведение не изменилось.
- В общем пути VmsMap не осталось `ICameraCatalog`, `CameraChangeSubscriber`,
  `EnsureCameraAsync`; `ICameraCatalog` остаётся только камерным адаптером для геометрии,
  presence, диаграмм, настроек и демо. Камерные геометрия (`camera_placement`), presence,
  переводчик и наблюдатели остаются.
- `DeviceSnapshotGate` отбрасывает неизвестное/отключённое устройство, чужое поколение и
  старую ревизию; снимок не создаёт устройство; новое поколение сбрасывает курсор и старые
  состояния, журнал сохраняется.
- `device_node.generation`, `device_feature`, `UNKNOWN`/`OFFLINE`/`DISABLED` заведены;
  доменные состояния `test_sensor` не потребовали миграции.
- `device-config-changed` с версионным ключом подхватывается ресинком; реплики VmsMap не
  остаются со старым каталогом.
- `VmsMap.Tests`, `VmsTestSensor.Tests`, `VmsIntegration.Contracts.Tests`; `dotnet build`;
  `npm test`/`npm run build`; стенд `all` — зелёные.
- BACnet-ветка в D2 не меняет поведение (гейт поколения включает D3).

## Ограничения D1–D2

- **Исключённые потребители.** video_srv, VmsPtzTrackingSingleton, VmsAnalyticsSingleton и
  VmsUtils остаются на `server-config-changed`. **D2 не удаляет камерную часть этого события**:
  иначе застынут сессии PTZ, маршрутизация аналитики, кэш MediaMTX и границы расписаний. Пока
  они там, камерная часть публикуется; она не используется новыми видами.
- **Команды.** Полный путь `web_srv → VmsMap → адаптер` с правами — D4. D2 проверяет команду
  через адаптер и `ResolveIntegrationRoute`.
- **N+1.** D1 `VmsCfgCameraCatalog` и узловые потребители делают `ListDevices` + `GetDevice` на
  камеру; D2 разделяет summary и конфигурацию в `IDeviceCatalog`, чтобы стартовый ресинк не
  тянул конфигурацию всего парка. Полноценный batch-контракт не вводится, пока нет требования.
- **`instance_app_id`** внутренний: GUI назначения и переноса — D4. В D1 явное назначение —
  `instance_app_id` в `UpdateDevice`, снятие — `clear_instance_assignment` (web_srv их не
  заполняет). В summary/браузер не отдаётся. Все операции назначения сериализованы
  per-integration advisory lock.
- **Согласованность событий.** PostgreSQL и Dapr не разделяют транзакцию: событие и версия
  публикуются best-effort после commit. Гарантия — версия + периодический полный проход;
  transactional outbox не вводится, пока объём этого не требует. Runtime-изменения не идут по
  `device-config-changed` и не двигают `config_revision`.
- **Пагинация.** UI читает по `name`; полный обход — только по `id`. Согласованного снимка
  «на момент времени» нет; resync — повторяемая идемпотентная сверка, а не snapshot.
- **Манифест `test`** меняется в D1, до долгоживущей регистрации экземпляра: добавляются
  `alarm_threshold`, состояния и `set_value`. Если строка `integration_manifest` для `test` уже
  есть в dev-БД, она удаляется один раз (процедура D0); в D2 манифест уже не меняется.
- **BACnet** в D2 не проходит новый гейт поколения: его снимки пока не несут `generation`;
  `fire_panel_bench.py all` доказывает, что старое поведение цело. D3 переводит BACnet на
  `fire_panel` и включает гейт.
- **`camera_placement`** остаётся до D5; `device_placement`/`camera_geometry` не вводятся.
- **`secret`** в generic-конфигурации по-прежнему не принимается; семантика не определена.
- **PostgreSQL 15+** требуется для `ON DELETE SET NULL (instance_app_id)`; более старый сервер
  должен остановить миграцию, а не ослабить FK.
- **`GetObjects`** в D2 не используется: части приходят снимком; синхронный опрос иерархии
  остаётся контрактным методом адаптера и будет задействован, когда появится сценарий «узла
  нет, а снимка ещё нет» (D3/D4).
- **Обратная совместимость** не поддерживается: старые RPC/DTO/поле удаляются в том же
  изменении; тестовые данные пересоздаются.
