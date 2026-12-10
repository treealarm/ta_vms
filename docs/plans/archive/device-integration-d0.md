# D0: SDK, контракт и реестр манифестов — детальный план

> Веха закрыта 2026-12-10 и влита в master; файл остаётся историей реализации.
>
> Детализация вехи D0 плана [device-integration.md](../device-integration.md). Принятый план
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
| `integration_manifest` и `integration_instance` в VmsCfg, регистрация экземпляров, heartbeat, доступность | `device`, назначение устройства экземпляру, `device_placement`, миграция камеры (D1, D5) |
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

### 3. Интеграция, экземпляр и `app_id` — три разных понятия

- `integration_id` — логическая интеграция и протокол: `onvif`, `bacnet`, `test`.
- `app_id` — Dapr-адрес конкретного экземпляра.
- Экземпляр — пара `(integration_id, app_id)`, обслуживающая свой набор устройств. Реплики
  одного экземпляра делят `app_id` и строку реестра; разные `app_id` — разные экземпляры
  (например, по узлам).

Отсюда следствие: `ResolveIntegrationRoute` не может быть «`integration_id` → один `app_id`».
Маршрут разрешается по устройству. Назначение хранит VmsCfg, явно:

- при создании устройства администратор может указать экземпляр;
- если у интеграции ровно один экземпляр, он назначается и **сохраняется** — появившийся позже
  второй экземпляр не перехватывает существующие устройства;
- если экземпляров несколько и выбор не сделан — отказ, а не случайный выбор;
- перенос устройства на другой экземпляр — явная правка в D1; адаптер никогда не назначает
  себя сам и не перераспределяет устройства через discovery.

D0 устройств не создаёт, поэтому `ResolveIntegrationRoute` с непустым `device_id` отвечает
`NOT_FOUND`, а с пустым разрешает маршрут только при единственном экземпляре. Контракт уже
содержит `device_id`, чтобы D1 не менял RPC.

`app_id` — deployment-факт и в браузер не уходит: ни в `ListDeviceKinds`, ни в
`ListIntegrations`, ни в DTO Admin → Integrations. `ListIntegrations` показывает число
экземпляров, их версии и агрегированную доступность; сам `app_id` получают только VmsMap и
web_srv через внутренний `ResolveIntegrationRoute`, и он не кэшируется.

Встроенный манифест камеры — строка `integration_manifest` без экземпляров, поэтому
`available=false`, а Admin показывает «встроенная», не «упавшая». Когда
`VmsOnvif` начнёт регистрироваться, каждый узел станет экземпляром
`(onvif, vmsonvif-<node>)`, а камеры будут назначены этим экземплярам. До этого камерные
команды идут прежним `OnvifRouter`.

### 4. `ListIntegrations` добавлен в контракт

Принятый план требует Admin → Integrations, но не называет RPC, который отдаёт список
зарегистрированных интеграций с `last_seen`. Добавляется `ListIntegrations` (admin-facing,
без `app_id`). Он отдаёт агрегаты по интеграции — число экземпляров, сколько из них свежих,
различные версии сборки, максимальный `last_seen` — и дескрипторы видов, чтобы странице не
делать второй вызов. Дублирование дескрипторов с `ListDeviceKinds` допустимо: оба читают один
и тот же разобранный манифест.

### 5. Идентичность вызывающего проверяется по Dapr

`RegisterIntegration` и `Heartbeat` читают из gRPC-метаданных `dapr-caller-app-id`
(целевой sidecar проставляет его из mTLS-идентичности; при выключенном mTLS — вызывающий
sidecar, то есть доверенная сеть). Правила:

- заголовка нет, значений несколько или `request.app_id` не совпадает с ним — `PERMISSION_DENIED`;
- `app_id` из тела не является источником истины, он сверяется;
- `Heartbeat` неизвестной пары `(integration_id, app_id)` — `NOT_FOUND`: экземпляр ещё не
  регистрировался или VmsCfg потерял строку; SDK регистрируется заново;
- регистрация уже известной интеграции с другим каноническим манифестом —
  `FAILED_PRECONDITION`: контракт у интеграции один, а «другой `app_id`» — это новый экземпляр,
  а не конфликт.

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
| `VmsIntegration.Contracts.Tests` | тесты SDK: YAML/JSON, регистрация, ретраи, остановка при отказе | Contracts, Testing, xunit |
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
  string app_id = 2;          // Dapr-адрес этого экземпляра
  uint32 api_version = 3;     // версия контракта интеграции
  string version = 4;         // версия сборки этого экземпляра
  string manifest_json = 5;   // канонический JSON, не YAML
}

message IntegrationHeartbeat {
  string integration_id = 1;
  string app_id = 2;
  // Больше ничего: heartbeat — только живость. Версия приходит регистрацией при старте
  // процесса, а диагностика адаптера (активные устройства, последняя ошибка) — через Health.
  // Иначе реплики переписывали бы версию каждые 30 секунд, а поля статуса некуда сохранить.
}

message IntegrationRouteRequest {
  string integration_id = 1;
  // Конкретное устройство. Пусто — маршрут уровня интеграции, допустимый только при одном
  // зарегистрированном экземпляре. D1 разрешает явное назначение устройства.
  string device_id = 2;
}

message IntegrationRoute {
  string integration_id = 1;
  string app_id = 2;          // экземпляр; пусто, если экземпляра нет
  bool   available = 3;       // экземпляр известен и его last_seen свежий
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
  google.protobuf.Timestamp last_seen_at = 3;  // максимум; не задан, если экземпляров нет
  bool   available = 4;                        // агрегат: свежий хотя бы один экземпляр;
                                               // не гарантирует маршрут конкретного устройства
  bool   builtin = 5;                          // вычисляется: экземпляров нет
  uint32 instances = 6;                        // всего строк integration_instance, включая stale
  uint32 available_instances = 7;
  repeated string versions = 8;                // различные версии сборки, стабильный порядок
  repeated DeviceKindDescriptor kinds = 9;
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
  string container = 5;                 // root | server
  string connection_loss_state = 6;     // DISCONNECTED | OFFLINE
  repeated DeviceFieldDescriptor fields = 7;
  repeated CapabilityDescriptor capabilities = 8;
  repeated StateDescriptor states = 9;
  repeated CommandDescriptor commands = 10;
  repeated ExtensionDescriptor extensions = 11;
  repeated string features = 12;
  string config_storage = 13;           // typed | generic
  bool   placeable = 14;
  bool   children_placeable = 15;
  IdentityDescriptor identity = 16;
  repeated ObjectTypeDescriptor object_types = 17;
  uint32 config_schema_version = 18;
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

Номера полей сквозные, без пропусков и без `reserved`: релизов ещё нет, а правило проекта —
удалять поле целиком, а не резервировать номер. Как только контракт выйдет в релиз, удалённые
номера перестанут переиспользоваться.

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

### Семантика методов

| Метод | Что означает | Чего не делает |
|---|---|---|
| `ValidateConfig` | синхронная проверка смысла конфигурации адаптером: обязательные поля, диапазоны, адрес; возвращает `valid` и ошибки по полям | не сохраняет, не создаёт устройство и не является жёстким гейтом: при недоступном адаптере VmsCfg проверяет только статическую схему (D1) |
| `ProbeDevice` | опрос «здесь и сейчас»: `reachable`, `observed_at`, features, сведения об устройстве; диагностика и сверка | не отдаёт иерархию (её отдаёт `GetObjects`), не материализует состояние в VmsMap, не заменяет `device-snapshot`, не создаёт устройство |
| `GetObjects` | иерархия частей, когда снимка ещё нет; features; только чтение | не содержит состояний и тревог |
| `ExecuteCommand` | принять команду к исполнению; `accepted` — «принята», не «выполнена»; итог — в `result`, отказ — `accepted=false` + `error` | не повторяет неидемпотентные команды; таймаут не означает «не выполнена» |
| `Discover` | кандидаты с полями по манифесту; id вычисляет VmsCfg по правилу identity | не создаёт устройства и не выбирает экземпляр |
| `Health` | живость процесса адаптера, версия, число активных устройств, последняя ошибка | не является состоянием устройства и не меняет его |

`ProbeDevice` — активный опрос: адаптер обращается к оборудованию, а если связи нет, отвечает
последним известным с `reachable=false`. `GetObjects` — пассивная иерархия: адаптер отдаёт то,
что уже знает, и не обязан ждать устройство. Ни один из них не публикует снимок.

**`request_id` и идемпотентность.** Вызывающий генерирует UUID на попытку; новый запрос —
новый UUID. Адаптер хранит результат по ключу `(device_id, request_id)` в окне дедупликации
(константа 5 минут). Повтор с тем же `request_id` возвращает результат первого выполнения,
даже если параметры в повторном запросе другие: `request_id` — идентичность запроса, а не
команды, поэтому `command_id` в ключ не входит. `device_id` в ключе разделяет одинаковые UUID
разных устройств. Для идемпотентной команды повтор в окне — no-op с сохранённым результатом;
неидемпотентная команда автоматически не повторяется — таймаут возвращается вызывающему, и
решение о повторе принимает человек.
`timeout_seconds=0` — константа Core (10 с), верхняя граница — 300 с. `accepted=true` означает,
что адаптер взял команду; если выполнение асинхронное, итог приходит состоянием или extension,
а не этим ответом.

**Heartbeat и версии.** `api_version` — версия контракта интеграции, одна на все экземпляры.
`version` — сборка экземпляра; её приносит `RegisterIntegration` при старте процесса и меняет
только новая регистрация (rolling deploy). Heartbeat обновляет `last_seen_at` и ничего больше:
иначе реплики разных сборок переписывали бы версию на каждом ударе. Реплики одного `app_id`
обязаны быть одной сборки; смешанная версия — ошибка deployment, а не штатное состояние.
Неподдержанная `api_version` фатальна для регистрации; неподдержанная версия необязательной
capability отключает только её. Версии capabilities объявлены манифестом и от heartbeat не
меняются.

**features и capabilities — разные вещи.** `capabilities` объявляет манифест: какие модули
контракта адаптер реализует и какой версии. `features` — факт о конкретном устройстве: базовый
набор объявлен манифестом, фактический приходит в снимке (D2) и хранится на узле карты; GUI
показывает действия по пересечению, сервис всё равно валидирует операцию. В D0 features есть
только в дескрипторе и в ответах `ProbeDevice`/`GetObjects`; на карту они не попадают.

## Схема манифеста

### Структура

```json
{
  "integration": { "id": "test", "api_version": 1 },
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
| registration | `app_id` соответствует `^[a-z][a-z0-9._-]*$` (Dapr-адрес, регистр значим) | `INVALID_ARGUMENT` |
| registration | `request.version` непустой, ≤64 символов; версия сборки экземпляра, не манифеста | `INVALID_ARGUMENT` |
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

Все проверки формата — полное совпадение (`\A…\z`), а не `^…$`: в .NET `$` допускает
завершающий перевод строки. `pattern` поля конфигурации применяется как `\A(?:pattern)\z`;
регулярные выражения компилируются с таймаутом (100 мс), чтобы манифест не мог подвесить
проверку катастрофическим бэктрекингом.

### Встроенный манифест камеры

Файл `dotnet/VmsCfg/Integrations/camera.manifest.json`, embedded resource. Загружается при
старте, если строки `onvif` нет, или если у неё ещё нет экземпляров (встроенная, адаптер не
регистрировался). Первая регистрация `onvif` адаптером заменяет содержимое и добавляет
экземпляр; после этого манифест зафиксирован.

```json
{
  "integration": { "id": "onvif", "api_version": 1 },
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
    "capabilities": [],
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

`capabilities` пуст намеренно: это модули нового контракта, а `VmsOnvif` в D0 его не
реализует — камерные команды идут прежним `OnvifRouter`. Объявить здесь `ptz`, `video_stream`
или `discovery` значило бы пообещать обработчики, которых нет. Факты о камере остаются в
`features`; capabilities появятся в том же изменении, в котором `VmsOnvif` начнёт обслуживать
`DeviceIntegration`, а не раньше.

## VmsCfg: реестр интеграций

### Миграция `0001_integration_manifest.sql`

```sql
CREATE TABLE integration_manifest (
  integration_id text        PRIMARY KEY,
  api_version    integer     NOT NULL,
  manifest       jsonb       NOT NULL,
  CHECK (integration_id ~ '^[a-z][a-z0-9_]*$'),
  CHECK (api_version > 0),
  CHECK (jsonb_typeof(manifest) = 'object')
);

CREATE TABLE integration_instance (
  integration_id text        NOT NULL REFERENCES integration_manifest(integration_id) ON DELETE CASCADE,
  app_id         text        NOT NULL,
  version        text        NOT NULL,
  last_seen_at   timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (integration_id, app_id),
  CHECK (app_id ~ '^[a-z][a-z0-9._-]*$'),
  CHECK (version <> '')
);
```

Отдельного индекса по `kind` нет: виды лежат в `manifest` jsonb, а таблица содержит единицы
строк. Индекса по `last_seen_at` тоже нет: `ListIntegrations` читает все строки экземпляров, их
единицы. Baseline `0000_init.sql` не меняется; миграция применяется на существующих БД.

### Сущность и хранилище

В `VmsCfgDbContext`:

```csharp
public DbSet<DbIntegrationManifest> IntegrationManifests { get; set; }
public DbSet<DbIntegrationInstance> IntegrationInstances { get; set; }

public sealed class DbIntegrationManifest
{
  public string IntegrationId { get; set; } = string.Empty;
  public int ApiVersion { get; set; }
  public string Manifest { get; set; } = "{}";
}

public sealed class DbIntegrationInstance
{
  public string IntegrationId { get; set; } = string.Empty;
  public string AppId { get; set; } = string.Empty;
  public string Version { get; set; } = string.Empty;
  public DateTime LastSeenAt { get; set; }
}
```

Маппинг: `manifest` → `jsonb` (строка, как `event_subscription.source_filter`), `last_seen_at` —
UTC `DateTime` (существующая конвенция VmsCfg). Первичный ключ экземпляра — составной
`(integration_id, app_id)`; реплики одного `app_id` пишут одну строку. Других временных колонок
нет: `created_at`/`registered_at` не отвечают ни одному текущему сценарию, а живость и версия
дают `last_seen_at` и `version`. Поле появится вместе со сценарием, которому оно нужно.

Новый `dotnet/VmsCfg/Grpc/IntegrationRegistry.cs` — единственный класс, который читает и
пишет реестр; `CfgServiceImpl` только делегирует в него. Извлечение и проверка
`dapr-caller-app-id` — отдельный статический `IntegrationCaller.FromContext(ServerCallContext)`,
чтобы его можно было проверить без сборки всего `CfgServiceImpl` с его зависимостями.
Ответственности реестра:

- `RegisterAsync(RegisterIntegrationRequest, callerAppId, ct)` — проверка идентичности,
  версий, схемы, конфликтов манифеста; upsert строк манифеста и экземпляра; возвращает
  `OperationStatus` или бросает `RpcException` с кодом;
- `HeartbeatAsync(IntegrationHeartbeat, callerAppId, ct)` — живость экземпляра;
- `ListKindsAsync(integrationFilter, ct)`;
- `ListIntegrationsAsync(ct)` — агрегаты по интеграции, без `app_id`;
- `ResolveRouteAsync(integrationId, deviceId, ct)`;
- `EnsureBuiltinAsync(ct)` — встроенный манифест камеры.

### Регистрация: порядок проверок

1. `dapr-caller-app-id` присутствует, единственный и равен `request.app_id`; иначе
   `PERMISSION_DENIED`.
2. `integration_id`, `app_id`, `version` непустые; `integration_id` и `app_id` соответствуют
   формату; `api_version` = 1; `version` ≤64 символов.
3. `manifest_json` ≤ 256 KiB, разбирается парсером; ошибки разбора — `INVALID_ARGUMENT`.
4. Структурная валидация `ManifestValidator`; ошибки — `INVALID_ARGUMENT` с первым путём и
   перечнем остальных.
5. Заголовок манифеста совпадает с запросом: `integration.id`, `integration.api_version`.
   `version` — свойство экземпляра, в манифесте его нет.
6. В одной транзакции, под transaction-level advisory lock
   `hashtext('device_integration_registration')` (VmsCfg реплицируется, а манифест — JSON):
   - строки `integration_manifest` нет — вставить манифест;
   - строка есть, но экземпляров у неё нет (встроенный манифест) — заменить манифест живым;
   - строка есть, экземпляры есть, канонический JSON отличается — `FAILED_PRECONDITION`:
     контракт интеграции один;
   - `api_version` отличается от сохранённого — `FAILED_PRECONDITION`;
   - код состояния объявлен другим видом с другим классом — `FAILED_PRECONDITION`;
   - `config_storage: typed` — только `camera`; иначе `INVALID_ARGUMENT`.
7. Upsert экземпляра `(integration_id, app_id)`:
   - строки нет — `INSERT` с `version` и `last_seen_at=now`; в лог — `Info` о новом экземпляре;
   - строка есть — обновить `last_seen_at=now`; `version` обновить, если изменилась (rolling
     deploy), с записью в лог.

Манифест принадлежит интеграции, поэтому пара `(kind, integration)` уникальна внутри одного
манифеста; отдельной межстрочной проверки пары нет. Разные `app_id` под одним `integration_id` —
штатные экземпляры, а не конфликт.

### Heartbeat и доступность

- Частота — 30 с (константа SDK) на экземпляр; три пропуска — 90 с — порог свежести.
- `last_seen_at` обновляется у строки `(integration_id, app_id)` на каждом успешном heartbeat;
  реплики одного `app_id` продлевают одну и ту же строку. `version` heartbeat не трогает: она
  меняется только регистрацией при старте процесса.
- `Heartbeat` несёт только `(integration_id, app_id)`: диагностику адаптера — число активных
  устройств и последнюю ошибку — отдаёт `Health` по запросу, а не каждые 30 секунд по сети.
  В реестре от heartbeat нужна одна колонка — `last_seen_at`.
- Неизвестная пара `(integration_id, app_id)` — `NOT_FOUND`: экземпляр не регистрировался или
  VmsCfg потерял строку; адаптер регистрируется заново. Отдельного «чужого `app_id`» больше
  нет: `app_id` — часть ключа экземпляра.
- Интеграция доступна, если свеж хотя бы один её экземпляр; `available_instances` считает
  свежие строки. Это агрегат для списка, а не право маршрутизировать произвольное устройство:
  маршрут — только по явному назначению. Stale-строка не удаляется, и один живой экземпляр не
  наследует устройства другого.

### `ListDeviceKinds`, `ListIntegrations`, `ResolveIntegrationRoute`

- `ListDeviceKinds` читает строки манифестов, парсит их, фильтрует по `integration` и
  возвращает дескрипторы, упорядоченные по `(integration, kind)`. Разбор — на каждый вызов:
  строк единицы, кэш здесь был бы преждевременным. Битый JSON логируется и пропускается, а не
  роняет весь список.
- `ListIntegrations` возвращает `IntegrationSummary` без `app_id`:
  `instances` — число строк экземпляров, `available_instances` — свежие; `last_seen_at` —
  максимум по экземплярам (не задан, если их нет); `available` — есть хотя бы один свежий;
  `versions` — различные версии сборки; `builtin` — вычисляется как `instances == 0`
  (встроенный манифест — единственный манифест без экземпляров). Встроенная камера поэтому
  `builtin=true, instances=0, available=false`; UI показывает это как «встроенная», а не как
  аварию.
- `ResolveIntegrationRoute` — только для внутренних вызовов:
  - неизвестный `integration_id` — `NOT_FOUND`;
  - непустой `device_id` — `NOT_FOUND` в D0: таблицы устройств ещё нет, назначение появится в
    D1; контракт RPC при этом уже не меняется;
  - пустой `device_id`: ровно один экземпляр — вернуть его `app_id` и свежесть; ноль
    экземпляров — `app_id=""`, `available=false` (встроенный вид или интеграция без живых
    экземпляров); больше одного — `FAILED_PRECONDITION`: нужен `device_id` и явное назначение,
    случайный выбор недопустим.

`available` в `IntegrationSummary` и в `IntegrationRoute` — не одно и то же: у маршрута это
свежесть конкретного экземпляра. Интеграция может быть доступна (второй экземпляр жив), но
маршрут без `device_id` при двух экземплярах всё равно не разрешается: живой экземпляр не
принимает устройства, назначенные другому, и назначение не переезжает само.

### Старт VmsCfg

В `Program.cs` после `MigrateAsync()` и до `ScheduleCache.ReloadAsync()`:

```csharp
await app.Services.GetRequiredService<IntegrationRegistry>()
  .EnsureBuiltinAsync(CancellationToken.None);
```

`EnsureBuiltinAsync` разбирает и валидирует embedded-манифест (битый встроенный манифест —
ошибка старта, а не тихий пропуск) и в одной транзакции под тем же advisory lock
`hashtext('device_integration_registration')`, что и регистрация, делает upsert:

```sql
INSERT INTO integration_manifest (integration_id, api_version, manifest)
VALUES ('onvif', 1, $1::jsonb)
ON CONFLICT (integration_id) DO UPDATE
SET api_version = EXCLUDED.api_version,
    manifest = EXCLUDED.manifest
WHERE NOT EXISTS (
  SELECT 1 FROM integration_instance i WHERE i.integration_id = 'onvif'
);
```

`ON CONFLICT … DO UPDATE` — допустимое исключение из правила EF (bulk upsert, который EF не
выражает); оно остаётся внутри метода реестра. Тот же advisory lock нужен потому, что
`ON CONFLICT` синхронизирует только реплики VmsCfg между собой, но не с регистрацией адаптера:
без лока `EnsureBuiltinAsync` может не увидеть ещё не закоммиченную строку экземпляра и
перезаписать живой манифест встроенным. Под общим локом оба пути изменения реестра
сериализованы; `ON CONFLICT` остаётся для идемпотентного повторного засева встроенного
манифеста самим собой.

### Обновление манифеста

В D0 нет RPC, который меняет манифест у интеграции с экземплярами, а `api_version=2` ещё не
поддерживается. До появления версионирования манифест меняется той же ручной операцией, что и
миграция БД:

1. Остановить все экземпляры интеграции — все `app_id`, включая реплики.
2. Удалить строку интеграции: `DELETE FROM integration_manifest WHERE integration_id = '…'`;
   `ON DELETE CASCADE` уносит её строки `integration_instance`.
3. Развернуть новую сборку: первый `RegisterIntegration` запишет новый манифест и создаст
   экземпляр.

Встроенный `onvif` без экземпляров в шаге 2 не нуждается: `EnsureBuiltinAsync` обновляет его
из embedded-ресурса при старте VmsCfg. Если экземпляры уже есть, действует общий порядок.
Процедура требует согласованной остановки не по прихоти: экземпляр со старым манифестом всё
равно получит `FAILED_PRECONDITION`. Автоматическое версионирование манифеста — отдельная
задача, когда появится сценарий обновления без простоя.

## SDK `VmsIntegration.Contracts`

`AddVmsIntegration(Action<VmsIntegrationOptions>)` в `ServiceCollectionExtensions.cs`:

- options: `IntegrationId`, `AppId`, `CfgAppId`, `Version`, `ManifestPath`; все обязательны,
  никакого чтения окружения внутри SDK. Адаптер читает `APP_ID` и `DAPR_CFG_APP_ID` сам, как
  остальные сервисы, и падает при их отсутствии; `Version` — версия его сборки (например,
  информационная версия ассамблеи), она принадлежит экземпляру, а не манифесту;
- регистрирует `CfgServiceClient` через `DaprClient.CreateInvocationInvoker(CfgAppId)`
  через `TryAddSingleton`: тест, зарегистрировавший свой клиент до вызова, сохраняет его;
- регистрирует `IntegrationRegistrationService` как `IHostedService`;
- `HeartbeatInterval` / `RegistrationRetryInterval` — публичные свойства options с
  production-значениями 30 с и 5 с; только тесты их уменьшают. Это не «настроечная ручка»
  для продукта, а точка тестируемости. Повтор регистрации — с jitter ±20%, чтобы одновременный
  старт десятков экземпляров не бил в VmsCfg одной волной; heartbeat — с jitter ±10%.

`IntegrationManifestLoader`:

- `LoadYaml(path)` — YamlDotNet → объект → типизированная модель `ManifestDocument`;
- `LoadJson(path)` — для адаптеров, которые уже хранят JSON;
- `ToCanonicalJson(doc)` — сериализация модели;
- локальная проверка `ManifestValidator` до сети: битый манифест — исключение при старте,
  а не бесконечный ретрай. Ошибки `INVALID_ARGUMENT` от VmsCfg — тоже фатальны.

`IntegrationRegistrationService` (`BackgroundService`, старт хоста не блокируется):

- на старте: загрузить и проверить манифест, затем цикл регистрации экземпляра
  `(integration_id, app_id)` с интервалом 5 с и jitter ±20%;
- `Unavailable`/`DeadlineExceeded`/`NotFound` — повтор; `InvalidArgument`/`PermissionDenied`/
  `FailedPrecondition` — лог `Error`, `Environment.ExitCode = 1`,
  `IHostApplicationLifetime.StopApplication()`;
- после успешной регистрации — heartbeat каждые 30 с без версии: версия ушла регистрацией;
- heartbeat `NotFound` → немедленная повторная регистрация (VmsCfg потерял строку или экземпляр
  ещё не был записан);
- heartbeat несёт только пару `(integration_id, app_id)`; статус адаптера SDK не передаёт —
  его отдаёт `Health`;
- несколько экземпляров одной интеграции — это несколько процессов с разными `APP_ID`; SDK не
  координирует их между собой и не назначает устройства.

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
  4. все обязательные методы `DeviceIntegration` отвечают (не `UNIMPLEMENTED`) и их
     обязательные структуры связны: `ValidateConfig` — `valid=false` только с непустыми
     `errors`, у каждой ошибки есть `field` и `code`; `ProbeDevice` — `observed_at` при
     `reachable=true`; `ExecuteCommand` — `accepted=false` только с непустым `error`;
     `GetObjects` — у каждой части есть `kind` и `token`; `Health` — `version` непустой;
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
  - `ProbeDevice` — одноразовый ответ: `reachable=true`, `observed_at`, features, сведения об
    устройстве; состояние в памяти (имя из `label`); иерархия — только через `GetObjects`;
  - `GetObjects` — `probe`;
  - `ExecuteCommand` — `ping` (идемпотентный, результат `{"pong":true}`),
    `set_threshold` (меняет значение в памяти); повтор с тем же `(device_id, request_id)`
    возвращает сохранённый результат и состояние не меняет;
  - `Discover` — два фиксированных кандидата с полями `label`/`threshold`;
  - `Health` — `ok=true`, версия экземпляра из опций, число известных устройств.
- В D0 адаптер не публикует `device-snapshot` и не читает устройства: это появится в D2.
  Регистрация, heartbeat и ответы на прямые gRPC-вызовы — его полный объем.
- Второй экземпляр той же интеграции для проверки модели запускается вручную тем же процессом с
  `APP_ID=vmstestsensor-b`, `TEST_SENSOR_PORT=5154` и отдельным sidecar. В compose второго
  сервиса нет; в тестах VmsCfg регистрирует две строки `integration_instance` напрямую.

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
`kind = test_sensor`. `app_id = vmstestsensor` и `Version = 0.1.0` задаются в опциях адаптера и
уходят в `RegisterIntegration`, не в манифест. Интеграция и app id намеренно различаются: это
доказывает, что маршрут — deployment-факт, а не имя протокола; версия — тоже экземпляра.

### Проводка deployment

| Место | Что добавить |
|---|---|
| `.env` | `TEST_SENSOR_PORT=5153` |
| `docker-compose.yml` | `vmstestsensor` + `vmstestsensor-dapr`, `profiles: [test]`, app id `vmstestsensor`, `app-protocol grpc`; без `rabbitmq` — адаптер не публикует события и не использует pub/sub |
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
  `IntegrationDto { Id, ApiVersion, LastSeenAt, Available, Builtin,
  Instances, AvailableInstances, Versions: string[], Kinds: KindDto[] }`; `KindDto` повторяет
  дескриптор (title/icon/container/configStorage/fields/states/capabilities/extensions/
  commands/features/objectTypes/placeable/childrenPlaceable/configSchemaVersion/identity).
- `dotnet/web_srv.Server/Controllers/IntegrationsController.cs`:
  `[ApiController]`, `[Route("api/integrations")]`,
  `[Authorize(Policy = AuthPolicies.AdminOnly)]`, `GET` → `ListIntegrationsAsync` с дедлайном
  5 с; ошибки gRPC — обычный ответ, как в существующих контроллерах.
- Никаких действий (install/remove/health-probe) в D0 нет.

### Клиент

- `web_srv.client/src/api/integrationsApi.ts` — `listIntegrations()` через `requestJson`;
- `web_srv.client/src/dto/dtos.tsx` — типы DTO (если проект держит их там);
- `web_srv.client/src/components/IntegrationsPanel.tsx` — таблица:
  интеграция, `api_version`, версии экземпляров, экземпляры (`свежие/всего`), последний
  heartbeat, статус (`Доступна`/`Нет связи`/`Встроенная`), виды; раскрытие вида показывает
  поля, состояния, команды, capabilities, extensions, object types и размещение. `app_id` не
  показывается. Кнопка обновления — в заголовке списка (правило фронтенда: действие на список —
  рядом с ним).
- `AdminView.tsx` — маршрут `<Route path="integrations" ...>`.
- `navGroups.ts` — группа `system`: `deployment` + `integrations`; slug `integrations`,
  `labelKey: 'nav.integrations'`.
- i18n: ключи `nav.integrations`, `integrations.title`, `integrations.integration`,
  `integrations.versions`, `integrations.apiVersion`, `integrations.instances`,
  `integrations.lastSeen`, `integrations.available`, `integrations.noConnection`,
  `integrations.builtin`, `integrations.kinds`, `integrations.fields`,
  `integrations.states`, `integrations.commands`, `integrations.capabilities`,
  `integrations.extensions`, `integrations.objectTypes`, `integrations.placement`,
  `integrations.empty`, `integrations.loadError`, `integrations.refresh` — во всех пяти
  локалях (`en`, `ru`, `es`, `de`, `zh`).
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

- `IntegrationRegistryPostgresTests` — миграция применяется; регистрация манифеста и
  экземпляра; повторная регистрация той же пары `(integration_id, app_id)` идемпотентна —
  одна строка; второй `app_id` с тем же манифестом — вторая строка `integration_instance`;
  второй `app_id` с другим каноническим манифестом — `FAILED_PRECONDITION`; повторная
  регистрация с новой `version` обновляет версию, heartbeat её не меняет; `api_version=2`
  отклоняется; `typed` для `test_sensor`
  отклоняется; конфликт класса состояния; `Heartbeat` обновляет `last_seen_at` экземпляра,
  неизвестная пара — `NOT_FOUND`; доступность интеграции — «свеж хотя бы один экземпляр»;
  `ResolveIntegrationRoute` при одном экземпляре возвращает `app_id`, при нескольких — требует
  `device_id` (`FAILED_PRECONDITION`), с непустым `device_id` в D0 — `NOT_FOUND`, у built-in —
  `available=false`; `ListDeviceKinds` фильтрует; встроенная камера засеяна, `builtin=true`,
  `instances=0`, `available=false`; первая живая регистрация заменяет встроенный манифест и
  добавляет экземпляр, после чего другой манифест отклоняется; повторный `EnsureBuiltinAsync`
  не перезаписывает зарегистрированную `onvif`; `ListIntegrations` не содержит `app_id`
  (проверка DTO/сообщения на уровне сервиса).

`ListDeviceKinds` и `ListIntegrations` на уровне сервиса тестируются без gRPC-транспорта —
через `IntegrationRegistry`; транспортные метаданные — отдельным тестом выше.

### `VmsIntegration.Contracts.Tests`

- YAML и JSON одного манифеста дают одинаковый канонический JSON;
- неизвестный ключ отклоняется локально;
- `IntegrationRegistrationService` с фейковым `CfgServiceClient`:
  регистрация с версией экземпляра, ретрай с jitter при `Unavailable`, отсутствие ретрая при
  `InvalidArgument`/`PermissionDenied`/`FailedPrecondition`, heartbeat, повторная регистрация
  при `NotFound`; при фатальной ошибке хост останавливается с `ExitCode=1`.

### `VmsTestSensor.Tests`

- `ValidateConfig` — обязательное `label`, границы `threshold`, неизвестное поле;
- `ExecuteCommand` — `ping` идемпотентен, неизвестная команда — ошибка; повтор с тем же
  `request_id` и другими параметрами возвращает результат первого выполнения и не меняет
  состояние;
- `Discover` возвращает кандидатов с полями манифеста;
- `AdapterContractTests` — весь набор `VmsIntegration.Testing`.

### VmsCfg и web_srv

- `dotnet build dotnet/ta_vms.sln` — новые сообщения `vms_cfg.proto` компилируются во всех
  восьми проектах без правок их `.csproj`;
- `dotnet test` — VmsCfg, VmsBacnet, VmsMap, web_srv и новые проекты зелёные;
- фронтенд — `npm test` и `npm run build` (tsc). Компонентных тестов в репозитории нет;
  страница проверяется в dev-стеке, а Playwright-сценарий появится в D4.
- Автоматического теста с настоящим Dapr sidecar нет: CI не поднимает Dapr-плоскость. Её
  проверяет smoke в compose (регистрация через sidecar, `dapr-caller-app-id`, heartbeat),
  описанный в «Готово, когда»; unit-тесты SDK и VmsCfg используют in-process fake.

## Порядок работ

- [x] Ветка `device-integration/d0` от `master`.
- [x] `VmsIntegration.Manifest` + `IntegrationManifestValidationTests`; лимиты и парсер.
- [x] `proto/vms_cfg.proto`: RPC и сообщения; `proto/device_integration.proto`; сборка всех
      проектов.
- [x] VmsCfg: миграция `0001`, сущности манифеста и экземпляра, `IntegrationRegistry`,
      встроенный манифест, пять RPC, старт; тесты с базой и метаданными.
- [x] `VmsIntegration.Contracts` (SDK) и `VmsIntegration.Testing`; тесты SDK.
- [x] `VmsTestSensor` + `.Tests`; `manifest.yml`, Dockerfile, README.
- [x] Проводка: `.env`, compose-профиль `test`, `dapr.yaml`, `launch.json`, `tasks.json`, `.sln`.
- [x] Admin → Integrations: контроллер, DTO, API клиента, панель, навигация, пять локалей.
- [x] Документы: ссылка из `device-integration.md` на этот файл, обновление
      `docs/README.md`, README адаптера.
- [x] Полная проверка и коммиты по шагам.

## Готово, когда

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` (VmsCfg, VmsBacnet, VmsMap, web_srv,
  новые проекты); `npm test`; `npm run build` — зелёные.
- `docker compose --profile app --profile test up -d`: `vmstestsensor` регистрируется через
  реальный Dapr sidecar (smoke-проверка того, что `dapr-caller-app-id` доходит), VmsCfg пишет в
  лог регистрацию экземпляра, `ListDeviceKinds` отдаёт `camera` и `test_sensor` с полными
  дескрипторами (поля, иерархия, состояния, capabilities, extensions, команды, размещение),
  `ListIntegrations` — обе интеграции без `app_id`.
- Второй экземпляр (`APP_ID=vmstestsensor-b`, тот же манифест) даёт вторую строку
  `integration_instance` и `instances=2`; тот же манифест обязателен, другой — отклоняется.
  `ResolveIntegrationRoute` с пустым `device_id` при двух экземплярах —
  `FAILED_PRECONDITION`, с непустым — `NOT_FOUND` (D0).
- Heartbeat обновляет `last_seen_at` своего экземпляра; через 90 с без heartbeat экземпляр
  становится stale, а интеграция `available=false`, если не осталось свежих экземпляров.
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

- `VmsOnvif` не регистрируется в D0. Когда начнёт, каждый узел станет экземпляром
  `(onvif, vmsonvif-<node>)`; камеры будут назначаться этим экземплярам в D1. До этого
  камерные команды идут прежним `OnvifRouter`, а встроенная камера остаётся без экземпляров.
- Явного `UnregisterIntegration` нет: строка экземпляра переживает остановку процесса и
  становится stale, а не исчезает. Это сохраняет диагностику, но удалённый навсегда `app_id`
  остаётся в списке; чистить такие строки — отдельное действие, когда появится потребность.
- Идентичность экземпляра — `app_id`; отдельного `instance_id` нет. Реплики одного сервиса
  делят `app_id`, а смена `app_id` считается новым экземпляром с новым назначением устройств.
- Манифест интеграции с экземплярами неизменяем: другой канонический манифест —
  `FAILED_PRECONDITION`. Обновление — ручная процедура из раздела «Обновление манифеста»:
  остановить все экземпляры, удалить строку `integration_manifest` (экземпляры уходят
  каскадом), развернуть новую сборку. Версионирование манифеста — позже, когда появится
  сценарий обновления без простоя.
- Назначение устройства экземпляру — D1: `ResolveIntegrationRoute` уже принимает `device_id`,
  но в D0 устройств нет, поэтому ответ — `NOT_FOUND`. Явное назначение и перенос делает VmsCfg;
  адаптеры себя не назначают.
- Admin → Integrations только читает; health-проба и действия — D4.
- Согласования версий capabilities нет: `api_version` — единственный гейт совместимости,
  неизвестные capabilities/extensions сохраняются и не активируются.
- `secret` не принимается; `typed` — только для core-owned вида.
- Встроенная камера `available=false` по построению; UI показывает «встроенная».
- Манифест хранится каноническим JSON; исходное форматирование и комментарии YAML теряются.
- В реестре нет `created_at`/`registered_at`: текущего сценария, которому они нужны, нет.
  Живость даёт `last_seen_at`, сборку — `version`; поле добавляется вместе со сценарием, а не
  заранее. По той же причине нет и `instance_id`: экземпляр однозначно задаётся `app_id`.
- `ListDeviceKinds`/`ListIntegrations` разбирают манифесты на каждый вызов. Видов — единицы;
  если каталог когда-нибудь станет большим, это отдельное решение с кэшем.
- `VmsTestSensor` не поставляется: нет записей в `../ta_install`, Windows `services.json` и
  продуктовых образах. Это зафиксировано в README и не является забытым пунктом чек-листа
  нового сервиса.
- D0 не создаёт `device`, `device_config`, `device_placement` и не меняет камерные RPC: это
  D1 и D5.
