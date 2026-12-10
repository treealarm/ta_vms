# D0: SDK, контракт и реестр манифестов — детальный план

> Детализация вехи D0 плана [device-integration.md](device-integration.md). Принятый план
> остаётся источником целей и границ; здесь — решения, которые нужны, чтобы веху можно было
> начать и закончить, конкретные файлы, порядок работ и проверки.
>
> Ветка: `device-integration/d0` от `master`. Каждый шаг — отдельный коммит. Поведение
> существующих устройств не меняется: камера и BACnet продолжают работать по-старому, новых
> RPC для `device` в D0 нет.

## Что входит и что нет

| Входит | Не входит |
|---|---|
| `proto/device_integration.proto`: сервис адаптера | создание/правка устройств, `Device`/`DeviceSummary`, `device_config` (D1) |
| RPC реестра в `CfgService`: регистрация, heartbeat, маршрут, виды, список интеграций | `device-config-changed`, `DeviceConfigNotifier` (D1) |
| Схема манифеста, её проверка и встроенный манифест камеры | generic-конфигурация и её валидация при записи (D1) |
| `integration_manifest` в VmsCfg, регистрация, heartbeat, доступность | `device`, `device_placement`, миграция камеры (D1, D5) |
| SDK `VmsIntegration.Contracts`, контрактные тесты, синтетический адаптер | VmsMap: каталог, снимки, переводчики, гейт (D2) |
| Admin → Integrations, только чтение | универсальная страница устройств и действия (D4) |
| Документы и проверки D0 | BACnet через контракт (D3) |

## Отправная точка

- `proto/vms_cfg.proto` — единственный контракт VmsCfg; сервис `CfgService` уже большой, но
  новые RPC добавляются в него же. Пакет `vms.cfg`, C# namespace `Vms.Cfg`.
- `dotnet/VmsCfg/Program.cs` — старт: `MigrateAsync()` → `NodeRegistry.WarnIfEnrollmentOpenAsync`
  → `ScheduleCache.ReloadAsync` → `MapGrpcService`. Реестр интеграций и встроенный манифест
  встраиваются между миграцией и первым запросом.
- `dotnet/VmsCfg/Grpc/DbMigrator.cs` — общий `VmsDbMigrator` из `VmsDb`; baseline
  `0000_init.sql`, следующие файлы применяются по имени. Сейчас в VmsCfg только baseline.
- `dotnet/VmsCfg/Grpc/VmsCfgDbContext.cs` — EF Core, Npgsql, `IDbContextFactory`; jsonb-поля
  хранятся строкой с `HasColumnType("jsonb")` (пример — `source_filter` в `event_subscription`).
- `dotnet/VmsCfg/Grpc/ConfigNotifier.cs`, `DeviceSettingsNotifier.cs` — образец версионного
  ключа и pub/sub, но D0 ничего не публикует: регистрация и heartbeat — это gRPC.
- Адаптеры: `dotnet/VmsBacnet` (конфигурация в файле, публикует `device-snapshot`) и
  `dotnet/VmsOnvif` (камерный адаптер, один экземпляр на узел). Оба пока не регистрируются.
- `8` проектов включают `vms_cfg.proto` (`VmsCfg`, `VmsMap`, `VmsFs`, `VmsOnvif`, `VmsUtils`,
  `VmsSingleton`, `VmsAnalyticsSingleton`, `VmsPtzTrackingSingleton`). Поэтому новые общие
  сообщения кладутся в `vms_cfg.proto`, а не в отдельный импортируемый файл: иначе пришлось бы
  менять все восемь `.csproj` ради одного `import`.
- Тесты VmsCfg, которым нужна база, пропускаются без `VMS_CFG_TEST_DSN` и используют
  `VmsDbMigrator` на чистой БД (образец — `EventSubscriptionStorageTests`).

## Решения, уточняющие D0

### 1. Манифест на проводе — канонический JSON

Манифест пишется автором в YAML, но `RegisterIntegration` передаёт JSON строкой
(`manifest_json`), потому что:

- `manifest` в БД — `jsonb`, и VmsCfg не должен зависеть от YAML-парсера;
- сторонний адаптер на любом языке может отдать JSON без YAML-библиотеки;
- YAML→JSON делает SDK (`VmsIntegration.Contracts`), где YAML — удобство автора, а не формат
  контракта.

VmsCfg парсит JSON в типизированную модель, проверяет её и сохраняет **канонический** JSON
(сериализация модели), а не исходную строку. Это делает повторную регистрацию сравнимой и не
зависит от пробелов и порядка ключей. `jsonb` в PostgreSQL всё равно не сохраняет порядок ключей.

### 2. Общие сообщения — в `vms_cfg.proto`, сервис адаптера — отдельно

Дескрипторы (`DeviceKindDescriptor` и вложенные) нужны и `ListDeviceKinds`/`ListIntegrations`
в `vms_cfg.proto`, и будущим потребителям. Они объявляются в `vms_cfg.proto`.
`proto/device_integration.proto` — самостоятельный файл без импорта `vms_cfg.proto`: сервис
адаптера не зависит от конфигурационного контракта. Его включают только те проекты, которым он
нужен: сейчас `VmsIntegration.Contracts` (SDK адаптера). VmsCfg подключит его клиентом в D1,
когда появится `ValidateConfig`/`ProbeDevice` в жизненном цикле.

### 3. `app_id` — deployment-факт, но не в браузер

`integration_manifest.app_id` — маршрут для внутренних вызовов. Он не попадает ни в
`ListDeviceKinds`, ни в `ListIntegrations`, ни в DTO Admin → Integrations. Маршрут получают
только VmsMap и web_srv через `ResolveIntegrationRoute`, и он не кэшируется: это не горячий путь.

Встроенный манифест камеры хранится с пустым `app_id`: у `VmsOnvif` экземпляр на узел, и одного
маршрута на интеграцию у него нет. Поэтому `available=false`, а Admin показывает её как
`built-in`, а не как упавший адаптер. Маршрутизация камерных команд остаётся существующей
(`OnvifRouter` в web_srv), пока `VmsOnvif` не начнёт регистрироваться. Когда это произойдёт,
`IntegrationRouteRequest` получит аддитивное поле `scope` (узел/сервер), а таблица маршрутов —
второй ключ. В D0 этого нет: один адаптер на интеграцию, как у BACnet и синтетического вида.

### 4. `ListIntegrations` добавлен в контракт

Принятый план требует Admin → Integrations, но не называет RPC, который отдаёт список
зарегистрированных интеграций с `last_seen`. Добавляется `ListIntegrations` (admin-facing,
без `app_id`). Он отдаёт и дескрипторы видов, чтобы странице не делать второй вызов; это
дублирование с `ListDeviceKinds` допустимо, потому что оба читают один и тот же разобранный
манифест.

### 5. Идентичность вызывающего проверяется по Dapr

`RegisterIntegration` и `Heartbeat` читают из gRPC-метаданных `dapr-caller-app-id`
(целевой sidecar проставляет его из mTLS-идентичности; при выключенном mTLS — вызывающий
sidecar, то есть доверенная сеть). Правила:

- заголовка нет, значений несколько или `request.app_id` не совпадает с ним — `PERMISSION_DENIED`;
- `app_id` из тела не является источником истины, он сверяется;
- `Heartbeat` с чужим `app_id` для уже зарегистрированной интеграции — `FAILED_PRECONDITION`:
  две копии одного адаптера — ошибка deployment, а не повод перехватывать запись.

Отдельных ключей, внешнего endpoint и каталога интеграций нет.

### 6. Строгость схемы

Внутри объявленного `api_version` неизвестный ключ JSON — ошибка: это опечатка, а не новая
возможность. Новые ключи схемы — новая `api_version`. При этом неизвестные **идентификаторы**
`capability.id` и `extension.id` допустимы: это данные, а не схема, и ядро обязано пережить
адаптер новее себя, сохранив объявление и не показав функциональность без обработчика.

`type: secret` объявлен в схеме, но регистрация манифеста с таким полем отклоняется
(`INVALID_ARGUMENT`): семантика секретов не определена, а `device_config` хранит JSON открытым
текстом. Это осознанное ограничение D0, а не забытая реализация.

### 7. Синтетический адаптер — dev/test, не продукт

`VmsTestSensor` — эталонный пример SDK и живой участник D0. Он **не** входит ни в продуктовый
compose `../ta_install`, ни в Windows `services.json`, ни в образы `treealarm/*`. В dev он
поднимается профилем `test`, поэтому обычный `docker compose --profile app up` его не запускает.
Отсутствие записей в `../ta_install` фиксируется в `README` адаптера и в этом плане; правило
«новый сервис обновляет установку» здесь сознательно не применяется, потому что сервис не
поставляется.

### 8. Проекты

| Проект | Назначение | Зависимости |
|---|---|---|
| `VmsIntegration.Manifest` | модель манифеста, JSON-парсер, структурная валидация; без gRPC и Dapr | BCL |
| `VmsIntegration.Contracts` | SDK адаптера: YAML→JSON, регистрация, heartbeat, базовые типы; включает оба proto (`vms_cfg.proto` — `GrpcServices=Both`, `device_integration.proto` — `Both`) | Manifest, Grpc.AspNetCore, Dapr.Client, YamlDotNet, Microsoft.Extensions.Hosting.Abstractions |
| `VmsIntegration.Testing` | переиспользуемый набор контрактных тестов и фейковый `CfgService` | Contracts, xunit, Microsoft.AspNetCore.TestHost, Grpc.Net.Client |
| `VmsTestSensor` | синтетический адаптер | Contracts |
| `VmsTestSensor.Tests` | тесты адаптера и прогон контрактного набора | VmsTestSensor, Testing |

VmsCfg ссылается только на `VmsIntegration.Manifest`: ядро не зависит от SDK адаптера и не
получает вторую копию сгенерированных `Vms.Cfg`-типов.

## Контракт gRPC

### Добавления в `proto/vms_cfg.proto`

```proto
service CfgService {
  // ... существующие методы ...

  // Регистрация адаптера. app_id в теле сверяется с dapr-caller-app-id.
  rpc RegisterIntegration(RegisterIntegrationRequest) returns (OperationStatus);
  rpc Heartbeat(IntegrationHeartbeat) returns (OperationStatus);
  // Внутренний маршрут для ProbeDevice/ExecuteCommand/Discover/Health. Браузеру не отдаётся.
  rpc ResolveIntegrationRoute(IntegrationRouteRequest) returns (IntegrationRoute);
  // Виды для GUI создания и для VmsMap. app_id здесь нет.
  rpc ListDeviceKinds(ListDeviceKindsRequest) returns (ListDeviceKindsResponse);
  // Admin → Integrations; app_id здесь нет.
  rpc ListIntegrations(ListIntegrationsRequest) returns (ListIntegrationsResponse);
}
```

```proto
message RegisterIntegrationRequest {
  string integration_id = 1;
  string app_id = 2;
  uint32 api_version = 3;
  string version = 4;
  string manifest_json = 5;   // канонический JSON, не YAML
}

message IntegrationHeartbeat {
  string integration_id = 1;
  string app_id = 2;
  string version = 3;
  uint32 active_devices = 4;  // только для логов; в БД не хранится
  string last_error = 5;      // только для логов
}

message IntegrationRouteRequest {
  string integration_id = 1;
}

message IntegrationRoute {
  string integration_id = 1;
  string app_id = 2;          // пусто у built-in
  bool   available = 3;       // app_id непустой и last_seen свежий
}

message ListDeviceKindsRequest {
  string integration = 1;     // пусто — все
}

message ListDeviceKindsResponse {
  repeated DeviceKindDescriptor kinds = 1;
}

message ListIntegrationsRequest {}

message ListIntegrationsResponse {
  repeated IntegrationSummary integrations = 1;
}

message IntegrationSummary {
  string integration_id = 1;
  uint32 api_version = 2;
  string version = 3;
  google.protobuf.Timestamp registered_at = 4;
  google.protobuf.Timestamp last_seen_at = 5;
  bool   available = 6;
  bool   builtin = 7;         // app_id пуст: процесс не регистрировался
  repeated DeviceKindDescriptor kinds = 8;
}
```

Дескрипторы — из принятого плана, с теми же номерами полей:

```proto
message DeviceFieldDescriptor {
  string name = 1;
  string type = 2;              // string | integer | boolean | enum
  bool   required = 3;
  string default_value = 4;
  repeated string enum_values = 5;
  bool   editable_on_update = 6;
  string pattern = 7;
  string min = 8;
  string max = 9;
}

message DeviceKindDescriptor {
  string kind = 1;
  string integration = 2;
  string title_key = 3;
  string icon = 4;
  string container = 6;                 // root | server
  string connection_loss_state = 7;     // DISCONNECTED | OFFLINE
  repeated DeviceFieldDescriptor fields = 8;
  repeated CapabilityDescriptor capabilities = 9;
  repeated StateDescriptor states = 10;
  repeated CommandDescriptor commands = 11;
  repeated ExtensionDescriptor extensions = 12;
  repeated string features = 13;
  string config_storage = 14;           // typed | generic
  bool   placeable = 15;
  bool   children_placeable = 16;
  IdentityDescriptor identity = 17;
  repeated ObjectTypeDescriptor object_types = 18;
  uint32 config_schema_version = 19;
}

message IdentityDescriptor {
  string rule = 1;              // caller | server | uuid5
  string namespace = 2;
  repeated string fields = 3;
}

message ObjectTypeDescriptor {
  string kind = 1;
  string title_key = 2;
  string parent = 3;            // пусто — ребёнок канонического узла
}

message CapabilityDescriptor {
  string id = 1;
  uint32 version = 2;
}

message ExtensionDescriptor {
  string id = 1;
  uint32 version = 2;
  string schema = 3;
}

message StateDescriptor {
  string code = 1;
  string class = 2;             // normal | info | warning | alarm
}

message CommandDescriptor {
  string id = 1;
  string title_key = 2;
  bool   idempotent = 3;
  repeated DeviceFieldDescriptor params = 4;
  uint32 timeout_seconds = 5;   // 0 — константа Core
}
```

Поле `5` в `DeviceKindDescriptor` не используется: номера сохраняются как в принятом плане,
чтобы прототипы совпадали при обсуждении. Переиспользовать его под что-то новое нельзя —
это была бы смена контракта, а не добавление.

### Новый `proto/device_integration.proto`

```proto
syntax = "proto3";

package vms.integration;

import "google/protobuf/struct.proto";
import "google/protobuf/timestamp.proto";

// Реализуется адаптером. Все методы обязательны, кроме Discover: он обязателен только при
// объявленной capability discovery.
service DeviceIntegration {
  rpc ValidateConfig(ValidateConfigRequest) returns (ValidateConfigResponse);
  rpc ProbeDevice(ProbeDeviceRequest) returns (ProbeDeviceResponse);
  rpc GetObjects(GetObjectsRequest) returns (GetObjectsResponse);
  rpc ExecuteCommand(ExecuteCommandRequest) returns (ExecuteCommandResponse);
  rpc Discover(DiscoverRequest) returns (DiscoverResponse);
  rpc Health(HealthRequest) returns (HealthResponse);
}

message DeviceRef {
  string device_id = 1;
  string kind = 2;
  string integration = 3;
  string generation = 4;
  uint64 config_revision = 5;
}

message ConfigError {
  string field = 1;   // путь поля: "address" или "params.threshold"
  string code = 2;    // required | type | pattern | range | enum | unknown_field
  string message = 3; // по-английски, для лога и диагностики
}

message ValidateConfigRequest {
  DeviceRef device = 1;
  google.protobuf.Struct config = 2;
}

message ValidateConfigResponse {
  bool valid = 1;
  repeated ConfigError errors = 2;
}

message ProbeDeviceRequest { DeviceRef device = 1; }

message DevicePart {
  string kind = 1;
  string token = 2;
  string parent_token = 3;  // пусто — ребёнок канонического узла
  string name = 4;
  bool   present = 5;
}

message ProbeDeviceResponse {
  bool   reachable = 1;
  google.protobuf.Timestamp observed_at = 2;
  repeated string features = 3;
  google.protobuf.Struct device = 4;  // manufacturer/model/firmware, если адаптер их знает
  repeated DevicePart parts = 5;
}

message GetObjectsRequest { DeviceRef device = 1; }

message GetObjectsResponse {
  repeated DevicePart parts = 1;
  repeated string features = 2;
}

message ExecuteCommandRequest {
  DeviceRef device = 1;
  string command_id = 2;
  google.protobuf.Struct params = 3;
  string request_id = 4;          // дедупликация на стороне адаптера
  uint32 timeout_seconds = 5;     // 0 — константа Core
}

message ExecuteCommandResponse {
  bool   accepted = 1;
  google.protobuf.Struct result = 2;
  string error = 3;
}

message DiscoverRequest {
  string kind = 1;
  string integration = 2;
}

message DiscoveredDevice {
  google.protobuf.Struct fields = 1;  // поля кандидата; id вычисляет VmsCfg
}

message DiscoverResponse {
  repeated DiscoveredDevice devices = 1;
}

message HealthRequest {}

message HealthResponse {
  bool   ok = 1;
  string version = 2;
  uint32 active_devices = 3;
  string last_error = 4;
}
```

`ProbeDeviceResponse` не заменяет `device-snapshot` из pub/sub: снимок остаётся единственным
каналом состояния в VmsMap и меняется только в D2. `ProbeDevice` — синхронный опрос для сверки
и диагностики, его результат не материализуется сам.

## Схема манифеста

### Структура

```json
{
  "integration": { "id": "test", "api_version": 1, "version": "0.1.0" },
  "kinds": [
    {
      "kind": "test_sensor",
      "title_key": "deviceKind.testSensor",
      "icon": "sensor",
      "container": "root",
      "config_storage": "generic",
      "config_schema_version": 1,
      "connection_loss_state": "OFFLINE",
      "identity": { "rule": "server" },
      "config": [
        { "name": "label", "type": "string", "required": true, "pattern": "^.{1,64}$" },
        { "name": "threshold", "type": "integer", "required": false,
          "default_value": "10", "min": "0", "max": "1000" }
      ],
      "features": ["telemetry"],
      "capabilities": [{ "id": "discovery", "version": 1 }],
      "extensions": [],
      "states": [{ "code": "TEST_SENSOR_OPEN", "class": "warning" }],
      "object_types": [{ "kind": "probe", "title_key": "deviceObject.probe" }],
      "map": { "placeable": true, "children_placeable": false },
      "commands": [
        { "id": "ping", "title_key": "command.ping", "idempotent": true, "params": [] },
        { "id": "set_threshold", "title_key": "command.setThreshold", "idempotent": true,
          "timeout_seconds": 5,
          "params": [{ "name": "threshold", "type": "integer", "required": true,
                       "min": "0", "max": "1000" }] }
      ]
    }
  ]
}
```

Имена ключей — snake_case, как в принятом плане. YAML-вариант того же документа — вход
SDK; JSON — то, что уходит в `RegisterIntegration`.

### Правила проверки

Проверка делится на две части: `ManifestValidator` в `VmsIntegration.Manifest` (без БД) и
`IntegrationRegistry` в VmsCfg (проверки между записями и core-owned видами).

| Место | Правило | Код ошибки |
|---|---|---|
| manifest | `integration.id` обязателен, `^[a-z][a-z0-9_]*$`, равен `request.integration_id` | `INVALID_ARGUMENT` |
| manifest | `integration.api_version` обязателен, поддерживаемый Core (D0: ровно 1) | `INVALID_ARGUMENT` |
| manifest | `integration.version` непустой, ≤64 символов, равен `request.version` | `INVALID_ARGUMENT` |
| manifest | `kinds` — 1..32 элементов; `kind` уникален внутри манифеста | `INVALID_ARGUMENT` |
| kind | `kind` — `^[a-z][a-z0-9_]*$` | `INVALID_ARGUMENT` |
| kind | `title_key` обязателен, `^[A-Za-z][A-Za-z0-9_.]*$` | `INVALID_ARGUMENT` |
| kind | `icon` — `^[a-z][a-z0-9_-]*$`, если задан | `INVALID_ARGUMENT` |
| kind | `container` ∈ `root`, `server`; по умолчанию `root` | `INVALID_ARGUMENT` |
| kind | `config_storage` ∈ `generic`, `typed`; по умолчанию `generic` | `INVALID_ARGUMENT` |
| kind | `typed` допускается только для вида с core-owned обработчиком (D0: `camera`), и его список `config` пуст | `INVALID_ARGUMENT` |
| kind | `config_schema_version` > 0; по умолчанию 1 | `INVALID_ARGUMENT` |
| kind | `connection_loss_state` обязателен; ∈ `DISCONNECTED`, `OFFLINE` | `INVALID_ARGUMENT` |
| identity | обязателен; `rule` ∈ `caller`, `server`, `uuid5`; у `uuid5` непустые `namespace` (`^[a-z][a-z0-9_]*$`) и `fields`, у остальных они пусты | `INVALID_ARGUMENT` |
| field | `name` — `^[a-z][a-z0-9_]*$`, уникален в пределах списка | `INVALID_ARGUMENT` |
| field | `type` ∈ `string`, `integer`, `boolean`, `enum`; `secret` отклоняется | `INVALID_ARGUMENT` |
| field | `enum` требует непустой `enum_values`, остальные типы его не допускают | `INVALID_ARGUMENT` |
| field | `pattern` — валидное регулярное выражение, только для `string`, ≤512 символов | `INVALID_ARGUMENT` |
| field | `min`/`max` — только для `integer`, целые в десятичной записи, `min ≤ max` | `INVALID_ARGUMENT` |
| field | `default_value` разбирается по типу и удовлетворяет `enum`/`min`/`max`/`pattern` | `INVALID_ARGUMENT` |
| features | уникальны, `^[a-z][a-z0-9_]*$`, ≤64 | `INVALID_ARGUMENT` |
| capabilities | `id` уникален, версия > 0, ≤32; неизвестный `id` **допускается** | — |
| extensions | `id` уникален, `^[a-z][a-z0-9_.]*$`, версия > 0, `schema` непустой, ≤32 | — |
| states | `code` уникален, `^[A-Z][A-Z0-9_]*$`; общие состояния Core запрещены | `INVALID_ARGUMENT` |
| states | класс ∈ `normal`, `info`, `warning`, `alarm`; дубликат кода внутри манифеста | `INVALID_ARGUMENT` |
| states | тот же код в другом классе у другого вида (межстрочная проверка) | `FAILED_PRECONDITION` |
| object_types | `kind` уникален, `title_key` обязателен; `parent` — объявленный вид или пусто; без циклов; глубина ≤ 8 | `INVALID_ARGUMENT` |
| map | `placeable` по умолчанию `true`, `children_placeable` — `false` | — |
| commands | `id` уникален, `title_key` обязателен, параметров ≤32 и они проверяются как поля конфигурации (без `secret`); `timeout_seconds` ≤300 (0 → 10) | `INVALID_ARGUMENT` |
| любой | неизвестный ключ JSON — ошибка | `INVALID_ARGUMENT` |

Общие состояния Core, которые нельзя объявлять: `UNKNOWN`, `CONNECTED`, `DISCONNECTED`,
`OFFLINE`, `DISABLED`. Остальные существующие коды (`NO_VIDEO`, `ALARM`, `SENSOR_OPEN`, …)
манифест может объявить; совместимость класса с существующей строкой словаря проверит D2 при
материализации.

Запрет на `secret` и на `typed` для чужих видов — это проверки D0, а не «пока не
реализовано»: молча принять манифест, который ядро не умеет обслуживать, хуже, чем отказать.

### Константы

`VmsIntegration.Manifest/ManifestLimits.cs`:

| Константа | Значение |
|---|---|
| `MaxManifestBytes` | 262 144 (256 KiB) |
| `MaxKindsPerIntegration` | 32 |
| `MaxFieldsPerKind` | 128 |
| `MaxFeaturesPerKind` | 64 |
| `MaxCapabilitiesPerKind` | 32 |
| `MaxExtensionsPerKind` | 32 |
| `MaxStatesPerKind` | 256 |
| `MaxObjectTypesPerKind` | 64 |
| `MaxCommandsPerKind` | 64 |
| `MaxParamsPerCommand` | 32 |
| `MaxPatternLength` | 512 |
| `MaxVersionLength` | 64 |
| `MaxObjectTypeDepth` | 8 |
| `DefaultCommandTimeoutSeconds` | 10 |
| `MaxCommandTimeoutSeconds` | 300 |

Регулярные выражения полей компилируются с таймаутом (100 мс), чтобы манифест не мог подвесить
проверку катастрофическим бэктрекингом.

### Встроенный манифест камеры

Файл `dotnet/VmsCfg/Integrations/camera.manifest.json`, embedded resource. Загружается при
старте, если строки `onvif` нет, или если она есть, но `app_id` пуст (встроенная и не
перекрыта адаптером). Регистрация `onvif` адаптером заменяет содержимое.

```json
{
  "integration": { "id": "onvif", "api_version": 1, "version": "builtin" },
  "kinds": [{
    "kind": "camera",
    "title_key": "deviceKind.camera",
    "icon": "camera",
    "container": "server",
    "config_storage": "typed",
    "config_schema_version": 1,
    "connection_loss_state": "DISCONNECTED",
    "identity": { "rule": "caller" },
    "config": [],
    "features": ["video_stream", "ptz", "telemetry"],
    "capabilities": [
      { "id": "discovery", "version": 1 },
      { "id": "ptz", "version": 1 },
      { "id": "video_stream", "version": 1 }
    ],
    "extensions": [],
    "states": [{ "code": "NO_VIDEO", "class": "warning" }],
    "object_types": [
      { "kind": "digital_input", "title_key": "deviceObject.digitalInput" },
      { "kind": "relay", "title_key": "deviceObject.relay" }
    ],
    "map": { "placeable": true, "children_placeable": false },
    "commands": []
  }]
}
```

Части камеры — существующие `part_kind`: `digital_input` и `relay` (см.
`DeviceObjectId.DigitalInputPart/RelayPart`). `stream` частью устройства не является и в
описании вида не появляется. `features` камеры — базовый набор; фактический набор придёт
снимком в D2 и заменит его на узле, поэтому список здесь не является обещанием конкретной
камеры.

## VmsCfg: реестр интеграций

### Миграция `0001_integration_manifest.sql`

```sql
CREATE TABLE integration_manifest (
  integration_id text        PRIMARY KEY,
  app_id         text        NOT NULL DEFAULT '',
  api_version    integer     NOT NULL,
  version        text        NOT NULL,
  manifest       jsonb       NOT NULL,
  registered_at  timestamptz NOT NULL DEFAULT now(),
  last_seen_at   timestamptz NOT NULL DEFAULT now(),
  CHECK (integration_id ~ '^[a-z][a-z0-9_]*$'),
  CHECK (api_version > 0),
  CHECK (jsonb_typeof(manifest) = 'object')
);
```

Отдельного индекса по `kind` нет: виды лежат в `manifest` jsonb, а таблица содержит единицы
строк. Baseline `0000_init.sql` не меняется; миграция применяется на существующих БД.

### Сущность и хранилище

В `VmsCfgDbContext`:

```csharp
public DbSet<DbIntegrationManifest> IntegrationManifests { get; set; }

public sealed class DbIntegrationManifest
{
  public string IntegrationId { get; set; } = string.Empty;
  public string AppId { get; set; } = string.Empty;
  public int ApiVersion { get; set; }
  public string Version { get; set; } = string.Empty;
  public string Manifest { get; set; } = "{}";
  public DateTime RegisteredAt { get; set; }
  public DateTime LastSeenAt { get; set; }
}
```

Маппинг: `manifest` → `jsonb` (строка, как `event_subscription.source_filter`), времена —
UTC `DateTime` (существующая конвенция VmsCfg).

Новый `dotnet/VmsCfg/Grpc/IntegrationRegistry.cs` — единственный класс, который читает и
пишет реестр; `CfgServiceImpl` только делегирует в него. Извлечение и проверка
`dapr-caller-app-id` — отдельный статический `IntegrationCaller.FromContext(ServerCallContext)`,
чтобы его можно было проверить без сборки всего `CfgServiceImpl` с его зависимостями.
Ответственности реестра:

- `RegisterAsync(RegisterIntegrationRequest, callerAppId, ct)` — проверка идентичности,
  версий, схемы, межстрочных конфликтов; upsert строки; возвращает `OperationStatus` или
  бросает `RpcException` с кодом;
- `HeartbeatAsync(IntegrationHeartbeat, callerAppId, ct)`;
- `ListKindsAsync(integrationFilter, ct)`;
- `ListIntegrationsAsync(ct)`;
- `ResolveRouteAsync(integrationId, ct)`;
- `EnsureBuiltinAsync(ct)` — встроенный манифест камеры.

### Регистрация: порядок проверок

1. `dapr-caller-app-id` присутствует, единственный и равен `request.app_id`; иначе
   `PERMISSION_DENIED`.
2. `integration_id` и `app_id` непустые, `integration_id` соответствует формату;
   `api_version` = 1; `version` непустой.
3. `manifest_json` ≤ 256 KiB, разбирается парсером; ошибки разбора — `INVALID_ARGUMENT`.
4. Структурная валидация `ManifestValidator`; ошибки — `INVALID_ARGUMENT` с первым путём и
   перечнем остальных.
5. Заголовок манифеста совпадает с запросом: `integration.id`, `api_version`, `version`.
6. Межстрочные проверки (в одной транзакции, под transaction-level advisory lock
   `hashtext('device_integration_registration')`, потому что VmsCfg реплицируется и пары
   `(kind, integration)` живут в JSON):
   - `(kind, integration)` не объявлена другой строкой с другим `app_id` — `FAILED_PRECONDITION`;
   - код состояния не объявлен другим видом с другим классом — `FAILED_PRECONDITION`;
   - `config_storage: typed` — только `camera`; иначе `INVALID_ARGUMENT`.
7. Upsert:
   - строки нет — `INSERT`, `registered_at = now`, `last_seen_at = now`;
   - строка есть, `app_id` отличается — заменить и записать `Warning` в лог (две копии
     адаптера или переезд процесса); `registered_at = now`;
   - канонический JSON/версия отличаются — заменить, `registered_at = now`;
   - всё совпадает — идемпотентный no-op, только `last_seen_at = now`.

`(kind, integration)` в текущем формате всегда равна паре `(kind, integration.id)`, поэтому
конфликт между разными `integration_id` невозможен; проверка остаётся защитой на случай, если
формат когда-нибудь разрешит переопределение интеграции у вида.

### Heartbeat и доступность

- Частота — 30 с (константа SDK); три пропуска — 90 с — порог `available`.
- `last_seen_at` обновляется на каждом успешном heartbeat.
- `active_devices` и `last_error` пишутся в лог (Debug/Information) и не хранятся: health
  устройства — это `Health` адаптера, а не колонка реестра. Колонок «на всякий случай» не
  добавляем.
- Неизвестный `integration_id` — `NOT_FOUND`; чужой `app_id` — `FAILED_PRECONDITION`.
  Адаптер на `NOT_FOUND` регистрируется заново, на `FAILED_PRECONDITION` завершается с
  ненулевым кодом: это ошибка deployment, а не повод отбирать запись.

### `ListDeviceKinds`, `ListIntegrations`, `ResolveIntegrationRoute`

- `ListDeviceKinds` читает все строки, парсит манифесты, фильтрует по `integration` и
  возвращает дескрипторы, упорядоченные по `(integration, kind)`. Разбор — на каждый вызов:
  строк единицы, кэш здесь был бы преждевременным. Битый JSON логируется и пропускается, а не
  роняет весь список.
- `ListIntegrations` возвращает `IntegrationSummary` без `app_id`; `builtin` — `app_id == ""`;
  `available` — `app_id != "" && now - last_seen_at <= 90s`. Встроенная камера поэтому
  `builtin=true, available=false`; UI обязан показывать это как «встроенный», а не как аварию.
- `ResolveIntegrationRoute` — только для внутренних вызовов; неизвестная интеграция —
  `NOT_FOUND`; built-in — `app_id=""`, `available=false`, без ошибки.

### Старт VmsCfg

В `Program.cs` после `MigrateAsync()` и до `ScheduleCache.ReloadAsync()`:

```csharp
await app.Services.GetRequiredService<IntegrationRegistry>()
  .EnsureBuiltinAsync(CancellationToken.None);
```

`EnsureBuiltinAsync` разбирает и валидирует embedded-манифест (битый встроенный манифест —
ошибка старта, а не тихий пропуск) и делает upsert:

```sql
INSERT INTO integration_manifest (integration_id, app_id, api_version, version, manifest)
VALUES ('onvif', '', 1, 'builtin', $1::jsonb)
ON CONFLICT (integration_id) DO UPDATE
SET api_version = EXCLUDED.api_version,
    version = EXCLUDED.version,
    manifest = EXCLUDED.manifest,
    registered_at = now()
WHERE integration_manifest.app_id = '';
```

`ON CONFLICT … DO UPDATE` — допустимое исключение из правила EF (bulk upsert, который EF не
выражает); оно остаётся внутри метода реестра. Гонка двух реплик VmsCfg разрешается самим
`ON CONFLICT`.

## SDK `VmsIntegration.Contracts`

`AddVmsIntegration(Action<VmsIntegrationOptions>)` в `ServiceCollectionExtensions.cs`:

- options: `IntegrationId`, `AppId`, `CfgAppId`, `ManifestPath`; все обязательны, никакого
  чтения окружения внутри SDK. Адаптер читает `APP_ID` и `DAPR_CFG_APP_ID` сам, как остальные
  сервисы, и падает при их отсутствии;
- регистрирует `CfgServiceClient` через `DaprClient.CreateInvocationInvoker(CfgAppId)`
  через `TryAddSingleton`: тест, зарегистрировавший свой клиент до вызова, сохраняет его;
- регистрирует `IntegrationRegistrationService` как `IHostedService`;
- `HeartbeatInterval` / `RegistrationRetryInterval` — публичные свойства options с
  production-значениями 30 с и 5 с; только тесты их уменьшают. Это не «настроечная ручка»
  для продукта, а точка тестируемости.

`IntegrationManifestLoader`:

- `LoadYaml(path)` — YamlDotNet → объект → типизированная модель `ManifestDocument`;
- `LoadJson(path)` — для адаптеров, которые уже хранят JSON;
- `ToCanonicalJson(doc)` — сериализация модели;
- локальная проверка `ManifestValidator` до сети: битый манифест — исключение при старте,
  а не бесконечный ретрай. Ошибки `INVALID_ARGUMENT` от VmsCfg — тоже фатальны.

`IntegrationRegistrationService` (`BackgroundService`, старт хоста не блокируется):

- на старте: загрузить и проверить манифест, затем цикл регистрации с интервалом 5 с;
- `Unavailable`/`DeadlineExceeded`/`NotFound` — повтор; `InvalidArgument`/`PermissionDenied` —
  лог `Error`, `Environment.ExitCode = 1`, `IHostApplicationLifetime.StopApplication()`;
- после успешной регистрации — heartbeat каждые 30 с;
- heartbeat `NotFound` → немедленная повторная регистрация;
- heartbeat `FailedPrecondition` → лог `Error` и завершение тем же способом;
- `active_devices` = `0`, `last_error` = `""` в D0; интерфейс для реального статуса не
  вводится, пока он кому-то не нужен.

Адаптер получает базовый класс `DeviceIntegration.DeviceIntegrationBase` из сгенерированного
кода SDK и реализует методы; SDK не навязывает их реализацию.

## `VmsIntegration.Testing`

Переиспользуемый набор для любого адаптера (D0 — синтетический, позже `VmsBacnet`):

- `FakeCfgService` — `CfgService.CfgServiceBase` в памяти: записывает
  `RegisterIntegration`/`Heartbeat`, возвращает настраиваемые статусы (`Unavailable`,
  `NotFound`, `FailedPrecondition`), хранит last seen;
- `FakeCfgHost` — поднимает fake на `TestServer`/HTTP2 и отдаёт готовый `CfgServiceClient`;
- `AdapterUnderTest` — обёртка над `IHost` и `DeviceIntegration.DeviceIntegrationClient`,
  создаётся тестом адаптера через его собственную host-фабрику (`StartAsync`), чтобы не
  тащить `Program.cs` адаптера в библиотеку;
- `AdapterContractTests` — абстрактный класс с `[Fact]`-методами:
  1. регистрация приходит с верным `integration_id`, `app_id` и разбираемым манифестом;
  2. после регистрации приходит минимум два heartbeat при укороченном интервале;
  3. heartbeat `NotFound` приводит к повторной регистрации;
  4. все обязательные методы `DeviceIntegration` отвечают (не `UNIMPLEMENTED`);
  5. при объявленной capability `discovery` отвечает и `Discover`.

xunit в runtime-проект не попадает: тестовый набор — отдельный проект.

## Синтетический адаптер `VmsTestSensor`

### Поведение

- ASP.NET Core, Kestrel `ListenLocalhost(TEST_SENSOR_PORT, Http2)`, `AddGrpc()`,
  `MapGrpcService<TestSensorService>()`; Dapr `app-protocol` — `grpc`.
- Обязательные переменные: `APP_ID`, `TEST_SENSOR_PORT`, `DAPR_CFG_APP_ID`; отсутствие —
  исключение при старте.
- `TestSensorService`:
  - `ValidateConfig` — `label` обязателен и ≤64, `threshold` 0..1000; ошибки — `ConfigError`;
  - `ProbeDevice` — одноразовый ответ: `reachable=true`, части нет или одна `probe`; состояние
    в памяти (имя из `label`);
  - `GetObjects` — `probe`;
  - `ExecuteCommand` — `ping` (идемпотентный, результат `{"pong":true}`),
    `set_threshold` (меняет значение в памяти);
  - `Discover` — два фиксированных кандидата с полями `label`/`threshold`;
  - `Health` — `ok=true`, версия из манифеста, число известных устройств.
- В D0 адаптер не публикует `device-snapshot` и не читает устройства: это появится в D2.
  Регистрация, heartbeat и ответы на прямые gRPC-вызовы — его полный объем.

### Файлы

```
dotnet/VmsTestSensor/
  Program.cs
  TestSensorService.cs
  manifest.yml
  README.md          # как запустить, что это dev/test, почему нет ta_install/Windows
  Dockerfile
dotnet/VmsTestSensor.Tests/
  TestSensorServiceTests.cs
  AdapterContractTests.cs   # наследует VmsIntegration.Testing.AdapterContractTests
```

`manifest.yml` — тот же документ в YAML-записи; `integration.id = test`,
`kind = test_sensor`, а `app_id = vmstestsensor` задаётся в опциях адаптера и уходит в
`RegisterIntegration`, не в манифест. Интеграция и app id намеренно различаются: это
доказывает, что маршрут — deployment-факт, а не имя протокола.

### Проводка deployment

| Место | Что добавить |
|---|---|
| `.env` | `TEST_SENSOR_PORT=5153` |
| `docker-compose.yml` | `vmstestsensor` + `vmstestsensor-dapr`, `profiles: [test]`, app id `vmstestsensor`, `app-protocol grpc`, `depends_on: [rabbitmq]` |
| `dotnet/dapr.yaml` | app `vmstestsensor`: порт 5153, dapr-http 3619, dapr-grpc 19045, metrics 9209, internal 19030 |
| `.vscode/tasks.json` | `dapr:vmstestsensor:start`, `dapr:vmstestsensor:stop`, `prepare:vmstestsensor` по образцу `vmsbacnet` |
| `.vscode/launch.json` | `VmsTestSensor (.NET)` с `APP_ID`, `TEST_SENSOR_PORT`, `DAPR_CFG_APP_ID`, `DAPR_HTTP_PORT=3619`, `DAPR_GRPC_PORT=19045` |
| `dotnet/ta_vms.sln` | `VmsIntegration.Manifest`, `VmsIntegration.Contracts`, `VmsIntegration.Testing`, `VmsTestSensor`, `VmsTestSensor.Tests` |
| `../ta_install` и Windows `services.json` | **не добавляется**; причина — в `README` адаптера и в этом плане |

Профиль `test` не входит в обычный `docker compose --profile app up`. Запуск D0-проверки:
`docker compose --profile app --profile test up -d`.

## Admin → Integrations (только чтение)

### Сервер

- `dotnet/web_srv.Types/Dto/IntegrationDto.cs` — DTO без `appId`:
  `IntegrationDto { Id, ApiVersion, Version, RegisteredAt, LastSeenAt, Available, Builtin,
  Kinds: KindDto[] }`; `KindDto` повторяет дескриптор (title/icon/container/configStorage/
  fields/states/capabilities/extensions/commands/features/objectTypes/placeable/
  childrenPlaceable/configSchemaVersion/identity).
- `dotnet/web_srv.Server/Controllers/IntegrationsController.cs`:
  `[ApiController]`, `[Route("api/integrations")]`,
  `[Authorize(Policy = AuthPolicies.AdminOnly)]`, `GET` → `ListIntegrationsAsync` с дедлайном
  5 с; ошибки gRPC — обычный ответ, как в существующих контроллерах.
- Никаких действий (install/remove/health-probe) в D0 нет.

### Клиент

- `web_srv.client/src/api/integrationsApi.ts` — `listIntegrations()` через `requestJson`;
- `web_srv.client/src/dto/dtos.tsx` — типы DTO (если проект держит их там);
- `web_srv.client/src/components/IntegrationsPanel.tsx` — таблица:
  интеграция, версия, `api_version`, последний heartbeat, статус
  (`Доступна`/`Устарела`/`Встроенная`), виды; раскрытие вида показывает поля, состояния,
  команды, capabilities, extensions, object types и размещение. Кнопка обновления — в
  заголовке списка (правило фронтенда: действие на список — рядом с ним).
- `AdminView.tsx` — маршрут `<Route path="integrations" ...>`.
- `navGroups.ts` — группа `system`: `deployment` + `integrations`; slug `integrations`,
  `labelKey: 'nav.integrations'`.
- i18n: ключи `nav.integrations`, `integrations.title`, `integrations.integration`,
  `integrations.version`, `integrations.apiVersion`, `integrations.lastSeen`,
  `integrations.available`, `integrations.stale`, `integrations.builtin`,
  `integrations.kinds`, `integrations.fields`, `integrations.states`,
  `integrations.commands`, `integrations.capabilities`, `integrations.extensions`,
  `integrations.objectTypes`, `integrations.placement`, `integrations.empty`,
  `integrations.loadError`, `integrations.refresh` — во всех пяти локалях
  (`en`, `ru`, `es`, `de`, `zh`).
- `title_key` вида показывается как есть: это ключ манифеста, его переводы появятся в D4.

## Тесты

### `VmsCfg.Tests`

Новые, без базы:

- `IntegrationManifestValidationTests` — таблица «манифест → ожидаемые ошибки»:
  обязательные поля, неизвестный ключ, формат id, `pattern`/`min`/`max`, `enum`,
  `uuid5` без полей, дубликат вида, дубликат состояния, `secret`, `typed` для чужого вида,
  неизвестная capability/extension (проходит), превышение лимитов.
- `IntegrationCallerTests` — фейковый `ServerCallContext`: нет `dapr-caller-app-id` →
  `PERMISSION_DENIED`; два значения заголовка → `PERMISSION_DENIED`; `app_id` не совпадает →
  `PERMISSION_DENIED`.

Новые, с базой (пропуск без `VMS_CFG_TEST_DSN`):

- `IntegrationRegistryPostgresTests` — миграция применяется; регистрация синтетического
  манифеста; идемпотентная повторная регистрация не двигает `registered_at`; смена `app_id`
  заменяет с логированием; `api_version=2` отклоняется; `typed` для `test_sensor` отклоняется;
  конфликт класса состояния; `Heartbeat` обновляет `last_seen_at`; `available` истинна свежей
  и ложна после порога; `ResolveIntegrationRoute`; `ListDeviceKinds` фильтрует; встроенная
  камера засеяна, `builtin=true`, `available=false`; повторный `EnsureBuiltinAsync` не
  перезаписывает зарегистрированную `onvif`; `ListIntegrations` не содержит `app_id`
  (проверка DTO/сообщения на уровне сервиса).

`ListDeviceKinds` и `ListIntegrations` на уровне сервиса тестируются без gRPC-транспорта —
через `IntegrationRegistry`; транспортные метаданные — отдельным тестом выше.

### `VmsIntegration.Contracts.Tests`

- YAML и JSON одного манифеста дают одинаковый канонический JSON;
- неизвестный ключ отклоняется локально;
- `IntegrationRegistrationService` с фейковым `CfgServiceClient`:
  регистрация, ретрай при `Unavailable`, отсутствие ретрая при `InvalidArgument`,
  heartbeat, повторная регистрация при `NotFound`, выход при `FailedPrecondition`.

### `VmsTestSensor.Tests`

- `ValidateConfig` — обязательное `label`, границы `threshold`, неизвестное поле;
- `ExecuteCommand` — `ping` идемпотентен, неизвестная команда — ошибка;
- `Discover` возвращает кандидатов с полями манифеста;
- `AdapterContractTests` — весь набор `VmsIntegration.Testing`.

### VmsCfg и web_srv

- `dotnet build dotnet/ta_vms.sln` — новые сообщения `vms_cfg.proto` компилируются во всех
  восьми проектах без правок их `.csproj`;
- `dotnet test` — VmsCfg, VmsBacnet, VmsMap, web_srv и новые проекты зелёные;
- фронтенд — `npm test` и `npm run build` (tsc). Компонентных тестов в репозитории нет;
  страница проверяется в dev-стеке, а Playwright-сценарий появится в D4.

## Порядок работ

- [ ] Ветка `device-integration/d0` от `master`.
- [ ] `VmsIntegration.Manifest` + `IntegrationManifestValidationTests`; лимиты и парсер.
- [ ] `proto/vms_cfg.proto`: RPC и сообщения; `proto/device_integration.proto`; сборка всех
      проектов.
- [ ] VmsCfg: миграция `0001`, сущность, `IntegrationRegistry`, встроенный манифест, пять RPC,
      старт; тесты с базой и метаданными.
- [ ] `VmsIntegration.Contracts` (SDK) и `VmsIntegration.Testing`; тесты SDK.
- [ ] `VmsTestSensor` + `.Tests`; `manifest.yml`, Dockerfile, README.
- [ ] Проводка: `.env`, compose-профиль `test`, `dapr.yaml`, `launch.json`, `tasks.json`, `.sln`.
- [ ] Admin → Integrations: контроллер, DTO, API клиента, панель, навигация, пять локалей.
- [ ] Документы: ссылка из `device-integration.md` на этот файл, обновление
      `docs/README.md`, README адаптера.
- [ ] Полная проверка и коммиты по шагам.

## Готово, когда

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` (VmsCfg, VmsBacnet, VmsMap, web_srv,
  новые проекты); `npm test`; `npm run build` — зелёные.
- `docker compose --profile app --profile test up -d`: `vmstestsensor` регистрируется,
  VmsCfg пишет в лог `integration 'test' registered`, `ListDeviceKinds` отдаёт `camera` и
  `test_sensor` с полными дескрипторами (поля, иерархия, состояния, capabilities, extensions,
  команды, размещение), `ListIntegrations` — обе интеграции без `app_id`.
- Heartbeat обновляет `last_seen_at`; через 90 с без heartbeat интеграция становится
  `available=false`.
- Рестарт VmsCfg: строка `test` и встроенная `onvif` на месте, `ListDeviceKinds` работает при
  остановленном адаптере. Рестарт адаптера: повторная регистрация идемпотентна.
- Манифест с `api_version=2` отклоняется, адаптер завершается с ошибкой; неизвестное
  extension регистрацию не ломает (проверяется тестом).
- Admin → Integrations показывает `camera` (встроенная) и `test` (доступна), раскрывает
  дескрипторы; `app_id` нигде в ответе и на странице не появляется.
- Поведение камеры и BACnet не изменилось: `git diff master` не содержит изменений в
  `device-snapshot`, `camera-state-changed`, камерных RPC и `VmsMap`-переводчиках; прежние
  тесты зелёные.

## Ограничения D0

- `VmsOnvif` не регистрируется: у него экземпляр на узел, а `ResolveIntegrationRoute` в D0
  знает один `app_id`. Камерные команды идут прежним маршрутом. Появится `scope` — это
  аддитивное поле контракта, не смена `api_version`.
- Admin → Integrations только читает; health-проба и действия — D4.
- Согласования версий capabilities нет: `api_version` — единственный гейт совместимости,
  неизвестные capabilities/extensions сохраняются и не активируются.
- `secret` не принимается; `typed` — только для core-owned вида.
- Встроенная камера `available=false` по построению; UI показывает «встроенная».
- Манифест хранится каноническим JSON; исходное форматирование и комментарии YAML теряются.
- `registered_at` — время последнего изменения содержимого/`app_id`, а не каждого рестарта;
  рестарт виден по `last_seen_at`.
- `ListDeviceKinds`/`ListIntegrations` разбирают манифесты на каждый вызов. Видов — единицы;
  если каталог когда-нибудь станет большим, это отдельное решение с кэшем.
- `VmsTestSensor` не поставляется: нет записей в `../ta_install`, Windows `services.json` и
  продуктовых образах. Это зафиксировано в README и не является забытым пунктом чек-листа
  нового сервиса.
- D0 не создаёт `device`, `device_config`, `device_placement` и не меняет камерные RPC: это
  D1 и D5.
