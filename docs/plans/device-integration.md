# Платформа интеграции устройств: камера, ОПС, радар

> Ветка `device-integration-plan` от `master`: фикс порядка снимков (`18f3b13f`) уже слит.
>
> Источники — прежний план BACnet-панели (сведён сюда), §3–4
> [11-devices.md](../future_plans/legacy/11-devices.md), «Первый эксперимент» и «Стенд»
> [13-fire-alarm-integration.md](../future_plans/legacy/13-fire-alarm-integration.md), ревью UX
> от 2026-12-08 и архитектурное решение от 2026-12-09: VmsCfg — управление конфигурацией,
> VmsMap — представление устройства на карте, протокольные сервисы — связь и управление.
>
> **Цель.** В основной системе устройство — это устройство: камера, ОПС, радар и BACnet-панель —
> его виды, а не отдельные сущности со своими механизмами интеграции. Общими становятся
> идентичность, жизненный цикл, конфигурационный контракт, состояние, права, размещение на карте
> и базовые операции. Специализированное (видеопотоки, архивы, PTZ, протоколы ONVIF/BACnet,
> аналитика) остаётся в адаптерах и профильных компонентах.
>
> **Граница работы.** Унифицируется внешняя сторона устройства, а не его предметная начинка:
> создание/удаление, включение/отключение, изменение конфигурации, список, синхронизация,
> идентификация и привязка к карте. Это относится и к камере: она первой переводится на новый
> контракт с сохранением поведения, и только затем BACnet становится вторым видом,
> доказывающим, что контракт не камерный.
>
> **Обратная совместимость не требуется.** Ни одного релиза ещё не выпущено (2026-12-09),
> поэтому план не вводит временных зеркал, переходных проекций и параллельных форматов: тестовые
> данные пересоздаются, старые колонки и RPC удаляются, потребители переключаются в том же
> изменении. `api_version` остаётся версией контракта между сервисами одного релиза, а не
> обещанием совместимости с прошлым.

## Владельцы и границы

> **VmsCfg — Configuration Management. VmsMap — Device Representation and Map Integration.
> Протокольные сервисы — Device Connectivity and Control.**

| Слой | Владелец | Отвечает | Не отвечает |
|---|---|---|---|
| Конфигурация | **VmsCfg** | идентичность, `kind`/`integration`, имя, `enabled`, `generation`/`config_revision`, типизированная конфигурация, жизненный цикл | как устройство выглядит на карте, состояния, права, размещение |
| Представление на карте | **VmsMap** | узлы и части, состояния, тревоги, права, размещение, журнал, палитра | протокол, подключение к оборудованию, хранение конфигурации |
| Связь и управление | **адаптер** (`VmsOnvif`, `VmsBacnet`) | подключение, discovery, опрос, команды, публикация снимков | БД, права, карта, решения о тревогах |
| API и GUI | **web_srv** | общий контракт устройств, страницы, формы, маршрутизация команд | протокол, карта, конфигурация как источник истины |
| Видеоконвейер | **video_srv / VmsFs / VmsUtils** | потоки, архивы, PTZ, MediaMTX | общая модель устройства |

Два механизма, а не один сервис:

1. **Конфигурация.** VmsCfg хранит реестр `device` и типовые детали, публикует
   `device-config-changed`; адаптеры и VmsMap перечитывают нужный срез. Событие — сигнал, не
   состояние (правило проекта: конфигурация меняется через pub/sub, подписчик сам перечитывает).
2. **Представление.** VmsMap принимает `device-event`/`device-snapshot` от любого адаптера и
   приводит их к общей модели объектов. Это и есть `Device Map Adapter` — модуль внутри VmsMap,
   а не новый сервис.

`Device Map Adapter` не подключается к оборудованию, не знает BACnet и ONVIF, не хранит
конфигурацию и не занимается видео. Он знает только общую модель: идентичность, иерархия,
синхронизация, состояния, тревоги, удаление, размещение и связи с картой.

**Вариант реализации — А: унифицировать VmsMap, не выделять сервис.** Границы модуля проводятся
так, чтобы его можно было позже вынести в `VmsDeviceIntegration` без изменения адаптеров:

- никакого прямого доступа к БД VmsCfg — только gRPC;
- никаких внутрипроцессных вызовов к VmsCfg в обход контракта;
- состояние приходит только событиями, конфигурация — только запросом;
- команды уходят адаптеру по Dapr app id из регистрации, а не по внутрипроцессной ссылке.

Отдельный `VmsDevices`/`VmsDeviceIntegration` сейчас не вводится: он разнёс бы `camera_setup` и
`device` по двум базам, добавил deployment unit и точку отказа, а карте всё равно понадобились бы
собственные узлы. При появлении реальной причины (мультитенантный каталог, независимый жизненный
цикл) модуль выносится; адаптеры при этом не меняются.

## Отправная точка

Уже универсально и не переделывается: `device_node` (`source_kind`/`source_id`/`part_kind`/`part_token`),
канонический узел и реплики `owner_id`, `objects`/`geo_objects`, состояния, события, тревоги,
права, части устройства, `EnsureDeviceAsync`, протокол снимка.

Важнее: камера уже наполовину на общем протоколе. `VmsOnvif` публикует `device-snapshot` с
`SourceKind=camera` через `DeviceEventPublisher`; `VmsMap` принимает `device-event` и
`device-snapshot` одним подписчиком, а `DeviceEventReconciler` уже обрабатывает и камеру, и
BACnet. Камерная специализация осталась в конфигурации, каталоге и нескольких швах карты:

- VmsCfg: `camera_setup`, `SetupCamera`/`ListCameras`/`RemoveCamera`, `camera-state-changed`,
  `CameraStorage` (1769 строк);
- VmsMap: `ICameraCatalog`/`VmsCfgCameraCatalog`, `EnsureCameraAsync`/`RemoveCameraAsync`,
  `CameraChangeSubscriber`, `camera_placement`, `CameraPresenceSweep/Service/Rules/Queue/Store`,
  `CameraGeoFollower`, камерная ветка `DeviceEventReconciler`, `SpatialDb`;
- web_srv: `CameraManager`, камерные API и компоненты;
- VmsOnvif: discovery, probe, IO, PTZ.

BACnet-срез уже построен и остаётся в силе: `VmsBacnet` с файлом конфигурации, `ApplyPanelAsync`,
`FireStateTranslator`, `FireAlarmService`, зеркалирование тревог, права по гео-репликам, стенд
`all`. Его ограничение — конфигурация в файле и отсутствие GUI-пути — снимается здесь (D3–D4).

**Отменённое решение.** Прежний план фиксировал «универсальная модель устройств, `device_class`,
Device Layer и `device_placement` не вводятся». Теперь вводится ровно то, что нужно для
жизненного цикла и GUI (реестр `device`, общий контракт, общее размещение), и не вводится
универсальный Device Layer поверх предметной логики: видео, архивы и PTZ остаются камерными.
`device_class` заменяется парой `kind` + `integration`.

## Решения

### Владение и идентичность

| Вопрос | Решение |
|---|---|
| Реестр устройств | VmsCfg: общий `device` (идентичность и жизненный цикл) + типовые таблицы `camera_setup`/`bacnet_panel` по FK; JSON-конфигурация не вводится |
| Представление на карте | VmsMap, модуль `Device Map Adapter`; новый сервис не вводится, интерфейсы допускают вынос |
| `kind` | предметный вид устройства: `camera`, `fire_panel`, позже `radar` |
| `integration` | способ подключения: `onvif`, `bacnet`, позже `profile_m`; `kind` не равен протоколу |
| Идентичность | правило в манифесте: `caller` (камера — UUID клиента), `server` (VmsCfg), `uuid5(namespace, fields)` (BACnet); адаптер не выдумывает id вне правила |
| Идентичность узла карты | `source_kind = kind`, `source_id = device.id`; интеграция — не часть идентичности, смена протокола не создаёт новый узел. У BACnet старые узлы `source_kind='bacnet'` — тестовый срез: их удаляют, а не переносят |
| Идентификатор в детальной таблице | `camera_setup.camera_id` сохраняет имя и получает FK на `device.id`; `bacnet_panel.device_id` |
| `enabled` | единственный источник — `device.enabled`; `camera_setup.disabled` переносится в него и удаляется той же миграцией |
| Поколение | `device.generation` — новый UUID при создании, при обновлении не меняется |
| Актуальность настроек | `device.config_revision` растёт при реальном изменении; no-op его не двигает |
| Время | `device.created_at`; `updated_at` не вводится, его роль играет `config_revision` |

### Контракт

| Вопрос | Решение |
|---|---|
| Конфигурационный контракт | `ListDevices`, `GetDevice`, `CreateDevice`, `UpdateDevice`, `DeleteDevice`, `SetDeviceEnabled`, `ListDeviceKinds`; типовые детали остаются специализированными |
| Ответ списка | `DeviceSummary` без конфигурации; полная конфигурация — только `GetDevice` |
| Событие конфигурации | `device-config-changed` с `{kind, integration, device_ids}` + версионный ключ `device-config-version`; `server-config-changed` остаётся только для серверов/MediaMTX |
| Плоскость конфигурации | VmsCfg публикует событие; адаптер фильтрует по `integration`, перечитывает `ListDevices`/`GetDevice` и применяет. Отдельного `ApplyDevice` RPC нет — применение и есть реакция на событие |
| Плоскость состояния | адаптер публикует `device-snapshot`/`device-event`; VmsMap применяет через гейт |
| Плоскость управления | `ValidateConfig`, `ProbeDevice`, `GetObjects`, `ExecuteCommand`, `Discover`, `Health` — gRPC к адаптеру по Dapr app id из регистрации |
| Регистрация | адаптер при старте вызывает `RegisterIntegration` (манифест + app id + `api_version`); далее heartbeat; манифест персистентный |
| Версии | `api_version` контракта и `version` адаптера; Core принимает диапазон, несовместимый адаптер не регистрируется и виден в логах; в админке — последняя успешная регистрация |
| Описание вида | гибрид: манифест даёт структуру и возможности, фронтенд — представление и специализированные формы |
| Состояния | адаптер объявляет код и класс `normal|info|warning|alarm`; цвет и агрегацию выводит VmsMap. Тревоги поднимает ядро, не адаптер |
| Состояния связи | общие `UNKNOWN`, `CONNECTED`, `DISCONNECTED` (агрегируется), `OFFLINE` (не агрегируется), `DISABLED`; вид объявляет, в какой переходит при потере связи |
| Части и иерархия | общий `part_kind`; у панели `zone` и вложенный `loop`; вложенность задаёт `parent_token` в снимке |
| Capabilities | базовый набор в манифесте; фактический — в снимке; хранится на каноническом узле VmsMap; GUI показывает пересечение |
| Команды | манифест объявляет `id`, типизированные параметры, идемпотентность и таймаут; фронтенд рисует форму, Core проверяет права, адаптер выполняет |
| Не унифицируется | видеопотоки и архивы, PTZ, протоколы ONVIF/BACnet, аналитика, ROI-транскодирование |
| `device_class`, Device Layer | не вводятся; классификация — `kind` + `integration`, предметная логика — в адаптерах |

### Карта и GUI

| Вопрос | Решение |
|---|---|
| Размещение | общая `device_placement` + типовые таблицы геометрии (`camera_geometry`); `camera_placement` мигрирует |
| Права | все географические реплики устройства с `geo_objects`, доступ по любой (OR); опорная реплика — через `device_placement` |
| Зеркалирование тревог | без изменений: `alarm_states` канонического узла на его гео-реплики |
| Удаление | `DeleteDevice` → `RemoveSubtreeAsync([canonicalId])`; уходят зоны/части, реплики, `geo_objects`, состояния, события, тревоги |
| Страница настройки | Admin → Devices; вид выбирается при создании; камера сохраняет специализированную форму |
| Страница интеграций | Admin → Integrations: зарегистрированные интеграции, версии, last seen, health, виды; установка/каталог не входят |
| Палитра карты | один список из `ListDevices` + живые состояния; одно действие размещения |
| Старые камерные RPC | заменяются общим контрактом в той же вехе: потребители (web_srv, фронтенд) переключаются одновременно, старые методы и DTO удаляются, а не остаются проекциями |
| Масштаб | списки страницами, индексы `(kind, name, id)`; никаких полных обходов дерева |

## Модель данных

### Реестр `device` (VmsCfg)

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
  CHECK (kind ~ '^[a-z][a-z0-9_]*$'),
  CHECK (integration ~ '^[a-z][a-z0-9_]*$'),
  CHECK (config_revision > 0)
);
CREATE INDEX idx_device_kind_name ON device (kind, name, id);
CREATE INDEX idx_device_integration ON device (integration, id);
```

- `kind`/`integration` — текст с проверкой формата, а не enum: новый вид не требует DDL и
  изменения общей таблицы; допустимые пары держит реестр манифестов, поэтому неизвестная пара
  отклоняется API, а не базой.
- `updated_at` нет: «что изменилось» отвечает `config_revision`, «когда создано» — `created_at`.
- `generation` и `config_revision` — те же два факта, что в BACnet-плане: поколение отличает
  удалённое и созданное заново устройство, ревизия — результат опроса, начатого до правки.
- Миграция `0001_device.sql` заводит камеры из `camera_setup` (`id = camera_id`,
  `kind='camera'`, `integration='onvif'`, `enabled = NOT COALESCE(disabled,false)`,
  `generation = gen_random_uuid()`), затем `camera_setup.camera_id` получает FK на `device(id)`,
  а `camera_setup.disabled` удаляется в той же миграции. Зеркала и переходного периода нет:
  потребители переключаются на `device.enabled` одновременно с изменением схемы.

### Реестр интеграций (VmsCfg)

```sql
CREATE TABLE integration_manifest (
  integration_id text        PRIMARY KEY,
  app_id         text        NOT NULL,
  api_version    integer     NOT NULL,
  version        text        NOT NULL,
  manifest       jsonb       NOT NULL,
  registered_at  timestamptz NOT NULL DEFAULT now(),
  last_seen_at   timestamptz NOT NULL DEFAULT now(),
  CHECK (integration_id ~ '^[a-z][a-z0-9_]*$'),
  CHECK (api_version > 0)
);
```

- `app_id` — deployment-факт: по нему Core вызывает `ExecuteCommand`/`Discover`/`ProbeDevice`.
- `manifest` — объявление видов, схем конфигурации, состояний, частей, команд, capabilities и
  правила идентичности; `jsonb`, потому что это декларация, а не реляционные данные.
- `last_seen_at` обновляется heartbeat; `stale` — вычисляемое состояние (порог — константа,
  заметно больше интервала heartbeat), отдельной колонки нет.
- Манифест персистентный: упавший адаптер не уносит свои виды из GUI, устройства остаются
  управляемыми.
- Встроенный манифест камеры (`camera`/`onvif`) загружается при старте VmsCfg, если
  зарегистрированного нет; регистрация адаптера его заменяет. Это страхует холодный старт и
  недоступный `VmsOnvif`.

### Типовые таблицы

`camera_setup` остаётся как есть (её поля — предметная конфигурация камеры), меняется только
ключ; `disabled` переезжает в `device.enabled` и удаляется. BACnet получает только специфику:

```sql
CREATE TABLE bacnet_panel (
  device_id       uuid    PRIMARY KEY REFERENCES device(id) ON DELETE CASCADE,
  network_key     text    NOT NULL,
  device_instance integer NOT NULL,
  network         integer NOT NULL,
  address         text    NOT NULL,
  host            text    NOT NULL,
  port            integer NOT NULL DEFAULT 47808,
  UNIQUE (network_key, device_instance),
  CHECK (char_length(network_key) BETWEEN 1 AND 64),
  CHECK (network_key ~ '^[A-Za-z0-9._:-]+$'),
  CHECK (device_instance BETWEEN 0 AND 4194302),
  CHECK (network BETWEEN 1 AND 65534),
  CHECK (address ~ '^([0-9A-Fa-f]{2})+$'),
  CHECK (port BETWEEN 1 AND 65535)
);
```

Имя, `enabled`, `generation`, `config_revision` и `created_at` живут в `device`; `id` панели
вычисляется из `network_key`/`device_instance` тем же UUIDv5, что
`dotnet/VmsBacnet/BacnetIdentity.cs`, и реализация переносится в VmsCfg единственной копией.
`network_key` неизменяем, нормализуется и проверяется CHECK-ами; `address` — DADR в hex.

### Capabilities (VmsMap)

```sql
CREATE TABLE device_capability (
  node_id    uuid NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
  capability text NOT NULL,
  PRIMARY KEY (node_id, capability)
);
```

Возможности — факт о конкретном устройстве, а не о виде: два радара могут отличаться, BACnet
может уметь только чтение. Базовый набор объявляет манифест, фактический приходит в снимке и
заменяет набор на узле. GUI показывает действия по пересечению; сервисы всё равно валидируют
операцию.

### Размещение (VmsMap)

```sql
CREATE TABLE device_placement (
  object_id    uuid PRIMARY KEY REFERENCES objects(id) ON DELETE CASCADE,
  device_id    uuid NOT NULL,
  is_reference boolean NOT NULL DEFAULT true
);
CREATE INDEX idx_device_placement_device ON device_placement (device_id);
CREATE UNIQUE INDEX idx_device_placement_reference
  ON device_placement (device_id) WHERE is_reference;

CREATE TABLE camera_geometry (
  object_id   uuid PRIMARY KEY REFERENCES device_placement(object_id) ON DELETE CASCADE,
  height_m    double precision NOT NULL DEFAULT 3,
  heading_deg double precision NOT NULL DEFAULT 0,
  hfov_deg    double precision NOT NULL DEFAULT 60,
  range_m     double precision NOT NULL DEFAULT 30
);
```

`device_placement` не имеет FK на `device`: VmsMap и VmsCfg — разные базы, существование
устройства проверяется через каталог. Геометрия типоспецифична: `camera_geometry` сейчас,
геометрия радара — отдельной таблицей позже; общая таблица с полями «на всякий случай» не
вводится.

## Контракт конфигурации VmsCfg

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
  string container_id = 9;   // узел-контейнер: server_id камеры; пусто — корень
}
message Device {
  DeviceSummary summary = 1;
  oneof config {
    CameraSetup camera = 2;          // общие поля камеры проектируются из summary
    BacnetPanelConfig fire_panel = 3;
  }
}
message ListDevicesRequest {
  string kind = 1;
  string integration = 2;
  int32  page_size = 3;
  string page_token = 4;
}
```

`CameraSetup` переиспользуется как конфигурация: дублировать сорок полей в новом сообщении хуже,
чем объявить правило. `Device.summary.id`, `name` и `enabled` — авторитетны; сервер заполняет
`CameraSetup.camera_id`/`name` из summary при чтении и игнорирует их при записи; `disabled` в
`CameraSetup` больше нет.
`BacnetPanelConfig` — только `network_key`, `device_instance`, `network`, `address`, `host`,
`port`.

`CfgService`:

- `ListDevices` — страница `DeviceSummary`; `GetDevice` — summary + конфигурация;
- `CreateDevice` — `id` пуст для видов с серверной идентичностью, для камеры принимается клиентский
  UUID; неизвестная пара `kind`/`integration` отклоняется;
- `UpdateDevice` — `id` обязателен, идентичность (`kind`, `integration`, для BACnet — пара
  `network_key`/`device_instance`) неизменяема, серверные поля игнорируются;
- `SetDeviceEnabled` — включение/отключение без правки конфигурации;
- `DeleteDevice` — полное удаление устройства;
- `ListDeviceKinds` — дескрипторы зарегистрированных видов (built-in + манифесты);
- `RegisterIntegration`, `Heartbeat` — регистрация адаптера и его живость.

```proto
message DeviceFieldDescriptor {
  string name = 1;
  string type = 2;              // string | integer | boolean | enum | secret
  bool   required = 3;
  string default_value = 4;
  repeated string enum_values = 5;
  bool   editable_on_update = 6;
  string pattern = 7;           // статическая проверка, когда адаптер недоступен
  string min = 8;
  string max = 9;
}
message DeviceKindDescriptor {
  string kind = 1;
  string integration = 2;
  string title_key = 3;         // ключ i18n, не текст
  string icon = 4;
  repeated string operations = 5;      // discover | create | update | enable | disable | remove
  string container = 6;                // server | root
  string connection_loss_state = 7;    // DISCONNECTED | OFFLINE
  repeated DeviceFieldDescriptor fields = 8;
  repeated string capabilities = 9;
  repeated StateDescriptor states = 10;
  repeated CommandDescriptor commands = 11;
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
}
```

Дескриптор описывает **структуру**, а не поведение интерфейса: условная видимость, зависимые
поля, поиск устройств и нестандартные контролы остаются в специализированных компонентах.
Цвета и подписи состояний — из словаря VmsMap, не из VmsCfg. `StateDescriptor.class` — единственное,
что адаптер говорит о тревожности; `alarm` и цвет назначает Core.

**Разделение ответственности:**

| VmsCfg | Frontend |
|---|---|
| какие виды существуют, их операции и контейнер | общая страница списка и жизненного цикла |
| общие поля (`name`, `enabled`) и описание полей конфигурации | универсальная форма по дескриптору как запасной путь |
| базовые capabilities и словарь доменных состояний вида | специализированная форма и панели управления |
| правило идентичности и потери связи | иконки, статусы, визуализация |

`DeviceConfigNotifier` (по образцу `DeviceSettingsNotifier`) после успешного write пишет новый
`device-config-version` в state store и публикует `device-config-changed` с
`{ "kind": "...", "integration": "...", "device_ids": [...] }`. Пустой `device_ids` — «изменилось
всё этого вида/интеграции», пустой payload — «всё». Событие — сигнал, не состояние: подписчик
перечитывает список. `integration` в payload нужен потому, что один вид могут обслуживать разные
адаптеры, и будить чужой адаптер незачем.

## Контракт интеграции

### Манифест

Манифест — единственная декларация адаптера. Он не содержит текстов, только ключи i18n, и не
может выдавать права, размещение или тревоги.

```yaml
integration:
  id: bacnet
  api_version: 1
  version: 1.0.0

kinds:
  - kind: fire_panel
    title_key: deviceKind.firePanel
    icon: fire
    container: root
    connection_loss_state: OFFLINE
    identity:
      rule: uuid5
      namespace: bacnet
      fields: [network_key, device_instance]
    config:                       # поля, а не путь к файлу: VmsCfg не читает чужой образ
      - { name: network_key, type: string, required: true, editable_on_update: false,
          pattern: '^[A-Za-z0-9._:-]{1,64}$' }
      - { name: device_instance, type: integer, required: true, editable_on_update: false,
          min: '0', max: '4194302' }
    capabilities: [telemetry, read]
    states:
      - { code: FIRE_ALARM,    class: alarm }
      - { code: FIRE_PREALARM, class: warning }
      - { code: FIRE_FAULT,    class: warning }
    object_types:
      - { kind: zone, title_key: deviceObject.zone }
      - { kind: loop, title_key: deviceObject.loop, parent: zone }
    commands:
      - { id: reset, title_key: command.reset, idempotent: false, params: [] }
```

Камера объявляется так же (`integration: onvif`, `kind: camera`, `container: server`,
`connection_loss_state: DISCONNECTED`, `identity: caller`, части `input`/`relay`/`stream`).
Один адаптер может объявлять несколько видов; один вид могут объявлять несколько интеграций
(радар по Profile M и проприетарный радар). Ключ уникальности — пара `(kind, integration)`;
`kind` сам по себе не принадлежит интеграции.

«Fire Adapter» отдельным сервисом не вводится: `fire_panel` — вид, `bacnet` — интеграция.
Проприетарная панель — другая интеграция с тем же видом, если протокол другой.

### Регистрация и версии

- Адаптер при старте загружает манифест (встроенный ресурс или файл) и вызывает
  `RegisterIntegration { integration_id, app_id, api_version, version, manifest }` с ретраями.
- VmsCfg валидирует: поддерживаемый `api_version`, схему манифеста, уникальность
  `(kind, integration)`, формат кодов состояний, параметров команд, правила идентичности, размеры
  полей. Конфликт `(kind, integration)` с другим `app_id` отклоняется; повторная регистрация того
  же `integration_id` идемпотентна; смена `app_id` заменяет запись с записью в лог.
- Код состояния глобален, как и строка `object_state_descriptions`: повторное объявление того же
  кода с другим классом отклоняется; одинаковый класс допустим (общий `SENSOR_OPEN` у разных
  видов).
- Манифест сохраняется; `ListDeviceKinds` отдаёт его даже при остановленном адаптере.
- Heartbeat — раз в 30 с (константа); три пропуска — `stale` в Admin → Integrations.
- Диапазон `api_version` поддерживает Core; несовместимый адаптер не регистрируется, пишет
  ошибку и завершается ненулевым кодом. Молча деградировать нельзя.
- Версия адаптера (`version`) информативна; совместимость определяется `api_version` и схемой.

### RPC

| Направление | Метод | Назначение |
|---|---|---|
| адаптер → VmsCfg | `RegisterIntegration` | манифест, app id, версия; идемпотентно |
| адаптер → VmsCfg | `Heartbeat` | живость, активные устройства, последняя ошибка |
| VmsCfg → адаптер | `ValidateConfig` | синхронная проверка конфигурации при создании/правке; если адаптер недоступен — только статическая схема, устройство создаётся и применится позже |
| VmsMap/Admin → адаптер | `ProbeDevice` | опрос по требованию для сверки и диагностики |
| VmsMap → адаптер | `GetObjects` | иерархия частей, когда снимка нет |
| web_srv → VmsMap → адаптер | `ExecuteCommand` | выполнение команды после проверки прав; `request_id`, идемпотентность, таймаут |
| web_srv → адаптер | `Discover` | поиск кандидатов; возвращает предложенную идентичность по правилу вида |
| Admin → адаптер | `Health` | статус, последняя ошибка, число активных устройств |

`ValidateConfig` не является жёстким гейтом: создание устройства при остановленном адаптере
обязательно (стенд это проверяет). Статическая схема проверяется всегда; вердикт адаптера
учитывается, когда он доступен, а runtime-ошибка оставляет устройство в `OFFLINE` с ошибкой в
health.

### Состояния и тревоги

- Адаптер публикует **состояния**, а не тревоги. `AlarmRaised`/`AlarmCleared` в контракте нет:
  тревогу поднимает VmsMap из состояния и правил вида, как это уже делает `FireAlarmService`.
- `StateDescriptor.class` — `normal|info|warning|alarm`. VmsMap материализует строку в
  `object_state_descriptions`: `alarm` → красный и `alarm=true`; `warning` → янтарный и `false`;
  `info`/`normal` → синий/зелёный и `false`. Адаптер не может назначить агрегацию.
- Миграция VmsMap добавляет общие `UNKNOWN`, `OFFLINE`, `DISABLED`; `DISCONNECTED` уже есть и
  остаётся агрегируемым.
- Общие состояния связи (`UNKNOWN`, `CONNECTED`, `DISCONNECTED`, `OFFLINE`, `DISABLED`) —
  собственность Core, в манифесте их объявлять нельзя. Вид выбирает только
  `connection_loss_state`.
- Доменные состояния нового вида больше не требуют миграции VmsMap: они объявляются манифестом и
  материализуются каталогом. Специализированный переводчик нужен только для предметной семантики
  (пожарная агрегация, композиция живости камеры).

### Снимок и части

`device-snapshot`/`device-event` сохраняют текущий конверт и получают:

- `generation`, `config_revision` — для гейта;
- `observed_at` — порядок и свежесть;
- `capabilities` — фактический набор;
- `parts[].parent_token` — вложенность (ОПС: устройство → зона → шлейф);
- `reachable` — ответило ли устройство.

Части без `parent_token` — дети канонического узла. Часть, исчезнувшая из манифеста, помечается
`present=false`, её история и тревога сохраняются (существующее поведение `DeviceEventReconciler`).

### Отказоустойчивость и безопасность

- Адаптер недоступен: устройства остаются, состояние переходит в `connection_loss_state` по
  порогу, команды возвращают `UNAVAILABLE`, конфигурация сохраняется и применится при возврате.
- VmsCfg недоступен: адаптер работает на последней конфигурации, ретраит регистрацию и чтение,
  не падает.
- VmsMap недоступен: события теряются, после старта — полная сверка из VmsCfg и `GetObjects`.
- Дубли и перестановки: `observed_at` + `generation`/`config_revision`; повторный снимок — no-op.
- Адаптер не имеет доступа к БД, правам, карте и размещению; только gRPC и pub/sub. Манифест не
  может выдать права. Команда проходит проверку прав в Core до вызова адаптера.
- Регистрация — доверенное deployment-действие; размеры манифеста и полей ограничены, схема
  валидируется. В распределённом режиме транспорт — тот же Dapr/mTLS, отдельных ключей не вводим.

## Device Map Adapter в VmsMap

Модуль внутри VmsMap. Внешние адаптеры не меняются при его возможном выносе.

| Компонент | Замена | Ответственность |
|---|---|---|
| `IDeviceCatalog` / `VmsCfgDeviceCatalog` | `ICameraCatalog` / `VmsCfgCameraCatalog` | `ListDevices`/`GetDevice`/`ListDeviceKinds`, версионный ключ, TTL |
| `DeviceConfigSubscriber` | `CameraChangeSubscriber` | `device-config-changed`, запуск reconcile; фильтр по `integration` — в адаптерах, карте нужны все виды |
| `DeviceResyncService` | `StartupResyncService` + камерный resync | один сериализованный проход: старт, событие, тик; сигналы схлопываются |
| `DeviceSnapshotGate` | камерный гейт в `CameraChangeSubscriber` | устройство существует, включено, `generation`/`config_revision` совпадают |
| `IDeviceTranslator` | камерная ветка `DeviceEventReconciler` | `(kind, integration)` → узлы, части, состояния, тревоги; `GenericDeviceTranslator` по манифесту как запасной путь |
| `IDevicePresenceSource` | `CameraPresenceService`/`Sweep` | живость по виду: камера — видео + probe + enabled; панель — свежесть снимка; общий — последний снимок |
| `DeviceNodeService` | `EnsureCameraAsync`/`RemoveCameraAsync` | `EnsureDeviceAsync`, `EnsurePartsAsync`, `RemoveDeviceAsync`; камерные методы уходят в камерный переводчик |
| `DevicePlacement` | `camera_placement` | общее размещение и опорная реплика |

Поток: `device-config-changed` → каталог → `EnsureDeviceAsync`/`EnsurePartsAsync` → снимок →
гейт → переводчик → состояние/тревога/журнал → реплики и диаграмма.

`GenericDeviceTranslator` читает манифест: типы частей, коды и классы состояний, capabilities,
команды. Простой вид (датчик, радар без особой семантики) работает без кода VmsMap. Специальный
переводчик нужен только там, где семантика не выражается декларацией: камера (композиция
живости, диаграммы) и панель (пожарная агрегация). Это и есть «выделение уже существующей общей
части, а не переписывание камеры».

## GUI

- **Admin → Devices** (`/admin/devices`) заменяет отдельный раздел камер как точка входа; глубокие
  ссылки на камеру сохраняются. Список — общие колонки: вид/иконка, имя, интеграция, состояние
  связи, включено, размещение; фильтр по виду.
- **Admin → Integrations** — зарегистрированные интеграции: id, версия, `api_version`, last seen,
  health, виды. Установки, каталога и удаления адаптеров здесь нет — это deployment.
- **Создание** — меню видов из `ListDeviceKinds` по операции `create`. У камеры это
  `discover` (существующий ONVIF-диалог), у панели — форма, у незнакомого вида — универсальная
  форма по дескриптору.
- **Деталь** выбирается реестром фронтенда: `{ "camera:onvif": CameraDetail,
  "fire_panel:bacnet": PanelDetail }`; для незарегистрированной пары — `GenericDeviceForm`.
  Общие операции (сохранить, включить, отключить, удалить с предупреждением о каскаде) — в общем
  `DetailToolbar`.
- **Состояние** — из VmsMap существующим путём: `loadVisualStates(ids)` + `useMapLive`.
- **Действия устройства** (PTZ, управление, телеметрия, команды из манифеста) показываются по
  capabilities конкретного устройства; универсальная форма команды строится по
  `CommandDescriptor`.
- **Палитра карты** — `DevicesList` читает `ListDevices` и живые состояния; камеры группируются
  по серверу (`container_id`), остальные виды — в группе «без сервера». Одно действие размещения:
  клик по строке — режим, клик по карте — реплика; `pendingPart` обобщается до `pendingNode`.
  Камера получает `camera_geometry`, панель — только `geo_objects`.

## Миграция камеры (D1–D2)

Не переписывание, а выделение и стабилизация уже существующей общей части.

1. Миграция заводит `device` и FK; `CameraStorage.SetupCameraAsync`/`RemoveCameraAsync` пишут
   реестр и деталь в одной транзакции; `camera_setup.disabled` переносится и удаляется.
2. `ListCameras`, `SetupCamera`, `RemoveCamera` заменяются `ListDevices`/`GetDevice`/
   `CreateDevice`/`UpdateDevice`/`DeleteDevice`. `CameraManager`, камерные API и фронтенд
   переключаются в том же изменении; старые RPC и DTO удаляются.
3. VmsMap: `VmsCfgDeviceCatalog` вместо `VmsCfgCameraCatalog`; `DeviceConfigSubscriber` вместо
   `CameraChangeSubscriber`; камерная ветка `DeviceEventReconciler` выносится в
   `CameraDeviceTranslator`; `CameraPresenceService` реализует `IDevicePresenceSource`;
   `DeviceNodeService` теряет камерные методы. Поведение не меняется.
4. Потребители переходят на `device-config-changed` с фильтром `integration='onvif'`: `VmsFs`,
   `VmsOnvif`, VmsMap, кэши web_srv. `server-config-changed` остаётся для серверов/MediaMTX.
5. Поведение доказывается существующими тестами (`CameraCatalogTests`,
   `CameraPresenceSweepTests`, `PlacementRacePostgresTests`, `CameraStoreTracksPostgresTests`),
   камерной страницей, архивом, PTZ и `fire_panel_bench.py all`.

Не переносится и не унифицируется: ONVIF-протокол, видеопотоки, архивы, PTZ, аналитика, ROI.
ONVIF остаётся в `VmsOnvif`, видео — в `video_srv`/`VmsFs`, карта — в VmsMap.

## BACnet как второй вид (D3)

Сохраняются решения среза: `part_kind='zone'` (`part_token` = instance `lsz`), `ApplyPanelAsync` —
единственный обработчик, возврат тревог — `returned`, `FIRE_ALARM` — единственное агрегируемое
состояние, зеркалирование тревог, права по любой гео-реплике, удаление каскадом.

Меняется идентичность узла: `source_kind` становится `kind` (`fire_panel`), а не `bacnet`;
`source_id` — `device.id` (UUIDv5). Совместимость не сохраняется: старые узлы `bacnet` — тестовый
срез, их удаляют и создают заново; параллельных форм и переходной миграции нет.

Добавляется: манифест `bacnet`/`fire_panel`, `bacnet_panel` по FK на `device`, `BacnetPanelConfig`
в контракте, UUIDv5 в VmsCfg, регистрация в VmsCfg, чтение конфигурации по gRPC с ретраями и
атомарной заменой, снимок с `generation`/`config_revision` и `parent_token` для шлейфов,
`FirePanelTranslator` вместо камерной ветки, `BACNET_PANELS_FILE` исчезает из кода, `.env`,
compose, launch и `ta_install`.

## Расширяемость

Добавление вида в существующий адаптер: манифест + код протокола + при необходимости
специализированный переводчик и компонент фронтенда. Общие список, жизненный цикл, дерево,
состояния, права, размещение и палитра не меняются. Если виду нужна собственная конфигурация,
VmsCfg получает типовую таблицу и вариант в `oneof config` — это изменение конфигурационной
плоскости, а не карты/GUI. Вид без собственной конфигурации (только `name`/`enabled`) обходится
без него; именно так устроен синтетический `test_sensor`.

Добавление нового адаптера: новый сервис + манифест + deployment-записи (compose, `.env`,
`../ta_install`, Windows `services.json`), как для любого сервиса. Кода VmsCfg/VmsMap/web_srv это
не требует; deployment-записи — требует, и это честная граница «без изменений в ядре».

Доказательство — тестовый синтетический вид (`kind='test_sensor'`, `integration='test'`) и
синтетический адаптер в тестовом профиле: регистрация → создание → узел → палитра → размещение →
состояние → команда без правок общих сервисов. Следующий реальный кандидат — радар (Profile M,
`future_plans/30-onvifsim-virtual-radar.md`).

## Вехи

### D0. Платформенный контракт и реестр манифестов

`proto/device_integration.proto` — сервис `DeviceIntegration` (`ValidateConfig`, `ProbeDevice`,
`GetObjects`, `ExecuteCommand`, `Discover`, `Health`), реализуемый адаптером; `RegisterIntegration`
и `Heartbeat` добавляются в `CfgService` VmsCfg. Схема манифеста, встроенный
манифест камеры, таблица `integration_manifest`, регистрация/ heartbeat/версии, `ListDeviceKinds`
из built-in и зарегистрированных манифестов, библиотека `VmsIntegration.Contracts` и контрактные
тесты. Поведение устройств не меняется.

**Готово, когда:** тестовый адаптер регистрируется, появляется в `ListDeviceKinds` и Admin →
Integrations, heartbeat обновляет `last_seen_at`, несовместимый `api_version` отклоняется,
манифест переживает рестарт VmsCfg и адаптера.

### D1. Реестр и контракт конфигурации в VmsCfg

Миграция `0001_device.sql` с заводом камер, `DeviceStorage`, реестр манифестов, proto
`Device`/`DeviceSummary`/`ListDeviceKinds`, RPC, нормализация и валидация, `DeviceConfigNotifier`
с `device-config-changed` и версионным ключом. Камера проходит через реестр; камерные RPC
заменяются общим контрактом, их потребители переключаются в этой же вехе.

**Готово, когда:** `ListDevices(kind=camera)` отдаёт существующие камеры с тем же поведением,
`GetDevice` — их конфигурацию, `CreateDevice`/`UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice`
работают для камеры, `ListDeviceKinds` отдаёт дескриптор, событие публикуется, тесты зелёные.

### D2. Камера на общем пути (выделение, не переписывание)

`IDeviceCatalog`, `DeviceConfigSubscriber`, `DeviceResyncService`, `DeviceSnapshotGate`,
`CameraDeviceTranslator`, `IDevicePresenceSource` для камеры, `DeviceNodeService` без камерных
методов; потребители на `device-config-changed`; `camera_setup.disabled` уже удалён в D1.
Поведение и страница камеры не меняются.

**Готово, когда:** ни один сервис не читает камерную конфигурацию через `server-config-changed`;
камерные тесты, `VmsMap.Tests` и стенд `all` зелёные; поведение камеры не изменилось; в общем пути
VmsMap не осталось `ICameraCatalog`/`CameraChangeSubscriber`/`EnsureCameraAsync`.

### D3. BACnet через контракт

Манифест `bacnet`/`fire_panel`, регистрация, `bacnet_panel`, UUIDv5 в VmsCfg,
`BacnetPanelConfig`, `VmsBacnet` без файла: gRPC-клиент, стартовые ретраи, подписка, атомарная
замена набора, один неизменяемый снимок на цикл, проверка `generation`/`config_revision` перед
публикацией, `FirePanelTranslator`, `parent_token` для шлейфов.

**Готово, когда:** панель, созданная через API, опрашивается без рестарта, удалённая перестаёт,
снимок изменённой посреди цикла панели не публикуется, `BACNET_PANELS_FILE` нигде не осталось,
VmsBacnet поднимается при недоступном VmsCfg, стенд `all` зелёный.

### D4. Универсальный GUI

Admin → Devices: список, фильтр, создание из меню видов, камера через discovery, панель через
форму, деталь по реестру фронтенда, универсальная форма по дескриптору как запасной путь,
включение/отключение, удаление с предупреждением, статус из VmsMap, команды по
`CommandDescriptor`, i18n и vitest. Admin → Integrations.

**Готово, когда:** панель создаётся, правится, отключается и удаляется из браузера; камера
продолжает работать; синтетический вид без специализированного компонента получает рабочую
универсальную форму; интеграции видны с версией и health.

### D5. Размещение и палитра

`device_placement` + `camera_geometry`, перенос строк из `camera_placement`, обновление
`RightsService`, `ContextScopeQuery`, `ControlObjectQuery`, `StatesUpdateService`, `MapLocks`;
палитра из `ListDevices`, `pendingNode`, одно действие размещения, Playwright.

**Готово, когда:** камера и панель ставятся на карту одним действием без поиска; ссылок на
`camera_placement` не осталось; права, контекст и зеркалирование проходят прежние тесты;
состояние видно в палитре, в том числе при остановленном адаптере (`OFFLINE`/`DISCONNECTED` по
виду).

### D6. Шаблон, контрактные тесты, стенд, документы, ревью

`dotnet new ta-vms-integration` (сервис, манифест, Dockerfile, Dapr, контрактные тесты),
синтетический адаптер, REST-провижининг панели в стенде, `all`, сквозные сценарии (создание при
остановленном VmsBacnet, включение, удаление и повторное создание, смена адреса во время опроса,
отключение), удаление `init_files/bacnet` и файловых env, обновление `docs/maps/devices.md`,
`docs/maps/states-and-alarms.md` и `legacy/11-devices.md`, ревью «камера vs устройство».

**Готово, когда:** `fire_panel_bench.py all` зелёный, Playwright пройден, документы не
противоречат коду, добавление синтетического вида и адаптера не потребовало правок общих
сервисов.

## Ограничения

- `kind`/`integration` проверяются манифестом и кодом, а не enum в БД: прямая запись в обход API
  может завести неизвестную пару (формат CHECK-ом проверен, смысл — нет).
- `CameraSetup` переиспользуется как конфигурация; расхождение summary и вложенных общих полей
  разрешается в пользу summary, поля-зеркала игнорируются на записи.
- Камерные RPC и DTO удаляются сразу, как только потребители переключены в той же вехе; никакого
  периода параллельной поддержки нет.
- Capabilities — декларация, а не гарантия: устройство может объявить возможность, которую не
  выполнит; GUI скрывает действие, сервис всё равно валидирует.
- Новый вид добавляет манифест и код адаптера: полностью декларативного вида без адаптера не
  будет. `GenericDeviceTranslator` покрывает простые виды, но не предметную семантику.
- Новый вид с собственной конфигурацией добавляет типовую таблицу и вариант `oneof` в VmsCfg;
  это осознанная цена типизированной конфигурации, а не общая таблица с JSON. Вид без собственной
  конфигурации этого не требует.
- Доменные состояния объявляются манифестом и материализуются каталогом; строки словаря больше
  не требуют миграции. Специализированный переводчик/компонент фронтенда по-прежнему требует кода.
- Геометрия размещения типоспецифична: `camera_geometry` сейчас, геометрия радара — отдельной
  таблицей позже; общая таблица с полями «на всякий случай» не вводится.
- Видеопотоки, архивы, PTZ, ONVIF/BACnet-протоколы, аналитика и ROI остаются
  специализированными; унификация их не касается.
- `device_node`, `owner_id`-реплики, права, тревоги и журнал не меняются.
- Окно расхождения VmsCfg ↔ VmsMap: событие — секунды, проверка версии — до минуты, полная
  сверка — до пяти минут; снимки в этом окне отбрасываются гейтом.
- BACnet-ограничения среза сохраняются: периодический опрос вместо COV, `Present_Value` 0–3 —
  профиль SME BACnetSim, VmsBacnet — один экземпляр на установку, порог watchdog — константа.
- `updated_at` не вводится; если понадобится сортировка «недавно изменённые», это отдельное
  требование к колонке.
- Обратная совместимость не поддерживается: релизов не было, тестовые данные и установки
  пересоздаются. Схема, события и RPC меняются сразу, без переходных форм.
- Миграция БД и все сервисы выкатываются одним изменением; зеркал для чтения старой версией нет.
- Манифест персистентный, но потеря БД означает повторную регистрацию адаптеров; встроенный
  манифест камеры страхует холодный старт, для остальных видов — регистрация при старте.
- Динамическая регистрация не отменяет deployment-записи для процесса адаптера (compose,
  `../ta_install`, Windows `services.json`); «без изменений в ядре» не означает «без изменений в
  установке».
- Внешний каталог интеграций, hot-plug без deployment-записей, UI-движок и произвольные схемы
  данных в этот план не входят.

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsCfg, VmsBacnet, VmsMap (с `VMS_MAP_TEST_DSN`)
  и web_srv.
- Контрактные тесты `VmsIntegration.Contracts` для `VmsOnvif`, `VmsBacnet` и синтетического
  адаптера: регистрация, версии, состояния, части, команды.
- Фронтенд: `npm test` (vitest) и `tsc`.
- `docker compose --profile bacnet up -d bacnetsim`; dev-стек; `python3
  tests/fire-panel/fire_panel_bench.py all`.
- Playwright: Admin → Devices (создание камеры и панели, правка, отключение, удаление), Admin →
  Integrations, общая палитра карты, узел при остановленном адаптере.
- Миграции применяются номерными файлами (`VmsCfg/0001_integration_manifest.sql`,
  `0002_device.sql`, затем таблица панели;
  `VmsMap/0001_device_states_capabilities.sql`, `VmsMap/0002_device_placement.sql`); baseline не
  меняется. Миграции переносят существующие тестовые данные и сразу удаляют заменённые колонки.
