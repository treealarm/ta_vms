# Платформа интеграции устройств: камера, ОПС, радар

> **Все вехи D0–D6 закрыты и влиты в master (D6 — 2026-12-12).** Открытых вех нет; файл остаётся
> историей реализации.
>
> Принят 2026-12-09; реализация начинается с D0. Фикс порядка снимков (`18f3b13f`) уже слит в
> `master`.
>
> Источники — прежний план BACnet-панели (сведён сюда), §3–4
> [11-devices.md](../../future_plans/legacy/11-devices.md), «Первый эксперимент» и «Стенд»
> [13-fire-alarm-integration.md](../../future_plans/legacy/13-fire-alarm-integration.md), ревью UX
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
> **Поправка 2026-12-10.** У интеграции может быть несколько экземпляров: один `integration_id`
> обслуживают разные `app_id` (например, `vms-onvif-01`, `vms-onvif-02`), а реплики одного
> экземпляра делят `app_id`. Манифест принадлежит интеграции и одинаков у всех её экземпляров;
> регистрация, heartbeat, версия сборки и живость — свойства экземпляра. Устройство явно
> назначается экземпляру в VmsCfg. Детали — в
> [archive/device-integration-d0.md](device-integration-d0.md).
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

BACnet-срез уже построен и остаётся в силе: доменные решения (`FIRE_ALARM` — единственное
агрегируемое состояние, `returned` вместо закрытия, зеркалирование тревог на гео-реплики, права по
любой из них, каскадное удаление) и стенд `all`. D3 переводит срез на общий контракт: конфигурация
в VmsCfg вместо файла, `FirePanelTranslator` вместо отдельной ветки, `BACNET_PANELS_FILE` исчезает.
Отсутствие GUI-пути снимается в D4.

**Отменённое решение.** Прежний план фиксировал «универсальная модель устройств, `device_class`,
Device Layer и `device_placement` не вводятся». Теперь вводится ровно то, что нужно для
жизненного цикла и GUI (реестр `device`, общий контракт, общее размещение), и не вводится
универсальный Device Layer поверх предметной логики: видео, архивы и PTZ остаются камерными.
`device_class` заменяется парой `kind` + `integration`.

## Решения

### Владение и идентичность

| Вопрос | Решение |
|---|---|
| Реестр устройств | VmsCfg: общий `device` (идентичность и жизненный цикл) + типовая `camera_setup` для core-owned камеры + `device_config` (jsonb по дескриптору манифеста) для всех остальных видов |
| Представление на карте | VmsMap, модуль `Device Map Adapter`; новый сервис не вводится, интерфейсы допускают вынос |
| `kind` | предметный вид устройства: `camera`, `fire_panel`, позже `radar` |
| `integration` | способ подключения: `onvif`, `bacnet`, позже `profile_m`; `kind` не равен протоколу |
| Экземпляр интеграции | пара `(integration_id, app_id)`: конкретный Dapr-адрес, обслуживающий свой набор устройств. Реплики делят `app_id`; разные `app_id` — разные экземпляры, например по узлам |
| Идентичность | правило в манифесте: `caller` (камера — UUID клиента), `server` (VmsCfg), `uuid5(namespace, fields)` (BACnet); адаптер не выдумывает id вне правила |
| Идентичность узла карты | `source_kind = kind`, `source_id = device.id`; интеграция — не часть идентичности, смена протокола не создаёт новый узел. У BACnet старые узлы `source_kind='bacnet'` — тестовый срез: их удаляют, а не переносят |
| Идентификатор в детальной таблице | `camera_setup.camera_id` сохраняет имя и получает FK на `device.id`; у manifest-driven видов конфигурация лежит в `device_config.device_id` |
| `enabled` | единственный источник — `device.enabled`; `camera_setup.disabled` переносится в него и удаляется той же миграцией |
| Поколение | `device.generation` — новый UUID при создании, при обновлении не меняется |
| Актуальность настроек | `device.config_revision` растёт при реальном изменении; no-op его не двигает |
| Время | `device.created_at`; `updated_at` не вводится, его роль играет `config_revision` |

Правило `uuid5` должно быть точным, иначе два адаптера дадут одной панели разные id: имя —
`{namespace}|{field1}|{field2}…` (для BACnet — сегодняшнее `bacnet|network_key|device_instance`),
строковые поля обрезаются по краям, целые пишутся в инвариантной десятичной форме, пустое
значение не допускается, хеш — UUIDv5 в фиксированном namespace
`0f6f7d0e-5b7a-4c1e-9b0e-6a3f7c2d1a44`; смена namespace — миграция всех id. Для правила `uuid5`
id вычисляет VmsCfg при `CreateDevice`, при `caller` его приносит клиент; `Discover` возвращает
поля кандидата, а не идентификатор.

### Core-owned и manifest-driven виды

| Режим | Виды | Конфигурация | Что нужно от ядра |
|---|---|---|---|
| Core-owned | `camera` | типовая таблица + `CameraSetup` в `oneof` | `CameraLifecycleHandler`, камерный переводчик, специализированная форма |
| Manifest-driven | все остальные: `fire_panel`, радар, датчики, внешние | `device_config` (jsonb по полям манифеста) | generic-обработчик, `GenericDeviceTranslator`, `GenericDeviceForm`; специализированный переводчик или форма — по желанию |

Камера — единственный core-owned вид, и не потому, что она «наша»: её конфигурацию читают
VmsFs, VmsOnvif и video_srv в горячем пути, у записи есть побочные эффекты, а поля связаны с
видеоконвейером. Переводить её на JSON — отдельная миграция, не часть этой платформы.

Всё, что мы делаем после камеры — BACnet, радар, внутренние датчики — идёт manifest-driven путём,
тем же, что и сторонний адаптер. Авторство интеграции не меняет способ хранения: разница только в
том, кто пишет сервис. Поэтому «зоопарка» нет: новый вид — манифест + адаптер, без таблицы и без
варианта в proto. Типизированная камера — документированное исключение, а не образец для следующих.

### Контракт

| Вопрос | Решение |
|---|---|
| Конфигурационный контракт | `ListDevices`, `GetDevice`, `CreateDevice`, `UpdateDevice`, `DeleteDevice`, `SetDeviceEnabled`, `ListDeviceKinds`; конфигурация камеры типизирована, всех остальных видов — generic по манифесту |
| Ответ списка | `DeviceSummary` без конфигурации; полная конфигурация — только `GetDevice` |
| Событие конфигурации | `device-config-changed` с `{kind, integration, device_ids}` + версионный ключ `device-config-version`; `server-config-changed` остаётся только для серверов/MediaMTX |
| Плоскость конфигурации | VmsCfg публикует событие; адаптер фильтрует по `integration`, перечитывает `ListDevices`/`GetDevice` и применяет. Отдельного `ApplyDevice` RPC нет — применение и есть реакция на событие |
| Плоскость состояния | адаптер публикует `device-snapshot`/`device-event`; VmsMap применяет через гейт |
| Плоскость управления | `ValidateConfig`, `ProbeDevice`, `GetObjects`, `ExecuteCommand`, `Health` — gRPC к адаптеру по Dapr app id из регистрации; `Discover` — только у вида с capability `discovery` |
| Регистрация | экземпляр адаптера при старте вызывает `RegisterIntegration` (`integration_id`, `app_id`, `api_version`, `version`, манифест); манифест — уровня интеграции и одинаков у всех экземпляров; далее heartbeat экземпляра; манифест и строки экземпляров персистентны |
| Версии | `api_version` контракта (уровень интеграции), версии capabilities, `version` сборки экземпляра и `config_schema_version` вида; Core принимает диапазон, адаптер с неподдержанной мажорной версией не регистрируется и виден в логах; в админке — версии экземпляров и последний heartbeat |
| Описание вида | гибрид: манифест даёт структуру и возможности, фронтенд — представление и специализированные формы |
| Состояния | адаптер объявляет код и класс `normal|info|warning|alarm`; цвет и агрегацию выводит VmsMap. Тревоги поднимает ядро, не адаптер |
| Состояния связи | общие `UNKNOWN`, `CONNECTED`, `DISCONNECTED` (агрегируется), `OFFLINE` (не агрегируется), `DISABLED`; вид объявляет, в какой переходит при потере связи |
| Части и иерархия | общий `part_kind`; у панели `zone` и вложенный `loop`; вложенность задаёт `parent_token` в снимке |
| Features устройства | факт о конкретном устройстве: базовый набор объявлен манифестом, фактический приходит в снимке и хранится на каноническом узле VmsMap; GUI показывает пересечение |
| Capabilities контракта | необязательные модули контракта (`ptz`, `video_stream`, `analytics`, `discovery`, …), объявленные манифестом с версией; ядро реализует только известные |
| Extensions | нестандартные возможности адаптера (`id`, `version`, схема) с собственным каналом данных; неизвестное расширение сохраняется, но не ломает регистрацию |
| Команды | манифест объявляет `id`, типизированные параметры, идемпотентность и таймаут; фронтенд рисует форму, VmsMap проверяет права, адаптер выполняет |
| Не унифицируется | видеопотоки и архивы, PTZ, протоколы ONVIF/BACnet, аналитика, ROI-транскодирование |
| `device_class`, Device Layer | не вводятся; классификация — `kind` + `integration`, предметная логика — в адаптерах |

### Карта и GUI

| Вопрос | Решение |
|---|---|
| Размещение | общая `device_placement` + типовые таблицы геометрии (`camera_geometry`); `camera_placement` мигрирует |
| Права | все географические реплики устройства с `geo_objects`, доступ по любой (OR); опорная реплика — через `device_placement` |
| Зеркалирование тревог | без изменений: `alarm_states` канонического узла на его гео-реплики |
| Удаление | `DeleteDevice` → `RemoveSubtreeAsync([canonicalId])` + `IDeviceRemovalHandler` вида; уходят зоны/части, реплики, диаграммы, `geo_objects`, живые состояния и открытые тревоги; журнал и закрытые тревоги сохраняются (D4), камера дополнительно чистит наблюдения по `camera_id` |
| Страница настройки | Admin → Devices; вид выбирается при создании; камера сохраняет специализированную форму |
| Страница интеграций | Admin → Integrations: зарегистрированные интеграции, число экземпляров, их версии, last seen, health, виды; `app_id` в браузер не уходит, кроме admin-only списка экземпляров для выбора назначения при создании устройства (D4); установка/каталог не входят |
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
- Миграция `0002_device.sql` заводит камеры из `camera_setup` (`id = camera_id`,
  `kind='camera'`, `integration='onvif'`, `enabled = NOT COALESCE(disabled,false)`,
  `generation = gen_random_uuid()`), затем `camera_setup.camera_id` получает FK на `device(id)`,
  а `camera_setup.disabled` удаляется в той же миграции. Зеркала и переходного периода нет:
  потребители переключаются на `device.enabled` одновременно с изменением схемы.

### Реестр интеграций (VmsCfg)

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

- `integration_manifest` — контракт интеграции: один манифест на `integration_id`, общий для всех
  её экземпляров. Встроенный манифест камеры — единственный манифест без экземпляров; первая
  регистрация живого адаптера добавляет экземпляр, и с этого момента манифест зафиксирован.
- `integration_instance` — deployment-факты: `app_id` (маршрут для service invocation), версия
  сборки адаптера и время последнего heartbeat. Реплики одного экземпляра делят `app_id` и
  строку; регистрация и heartbeat идемпотентны.
- Отдельный `instance_id` не вводится: стабильная идентичность экземпляра — `app_id`. Смена
  `app_id` — новый экземпляр и новое назначение устройств, а не правка строки.
- `created_at`/`registered_at` не вводятся: текущего сценария им нет; живость даёт
  `last_seen_at`, сборку — `version`.
- `manifest` — объявление видов, схем конфигурации, состояний, иерархии, команд, capabilities,
  extensions и правила идентичности; `jsonb`, потому что это декларация, а не реляционные данные.
  Все экземпляры одной интеграции обязаны прислать один и тот же канонический манифест.
- `last_seen_at` обновляется heartbeat экземпляра; `stale` — вычисляемое состояние (порог —
  константа, заметно больше интервала heartbeat), отдельной колонки нет. Интеграция доступна,
  если свежий хотя бы один её экземпляр; это агрегат для списка, а не право маршрутизировать
  произвольное устройство. Маршрут — только по явному назначению, и stale-строка не уступает
  свои устройства живому соседу.
- Манифест и строки экземпляров персистентны: упавший экземпляр не уносит ни виды из GUI, ни
  своё имя из списка; он становится `stale`, а устройства остаются управляемыми.
- Встроенный манифест камеры (`camera`/`onvif`) загружается при старте VmsCfg, если
  зарегистрированного нет; первая регистрация живого адаптера его заменяет и добавляет
  экземпляр. Это страхует холодный старт и недоступный `VmsOnvif`.

### Таблицы конфигурации

`camera_setup` остаётся как есть (её поля — предметная конфигурация камеры), меняется только
ключ; `disabled` переезжает в `device.enabled` и удаляется.

Все остальные виды — BACnet, радар, датчики, сторонние — конфигурацию в отдельной таблице не
получают: их поля описаны манифестом, а значения лежат в одном JSON-объекте. Это не
«произвольный JSON»: неизвестные поля, неверный тип и выход за `pattern`/`min`/`max`/`enum`
отклоняются VmsCfg при записи.

```sql
CREATE TABLE device_config (
  device_id      uuid    PRIMARY KEY REFERENCES device(id) ON DELETE CASCADE,
  schema_version integer NOT NULL,
  config         jsonb   NOT NULL,
  CHECK (jsonb_typeof(config) = 'object'),
  CHECK (schema_version > 0)
);
```

`schema_version` — `config_schema_version` вида на момент записи; по нему VmsCfg показывает
устройства, сохранённые под старой схемой, и адаптер знает, что именно нужно привести.

Для BACnet это значит, что `network_key`/`device_instance` — поля манифеста, а не колонки:
`id` панели вычисляется из них тем же UUIDv5, что `dotnet/VmsBacnet/BacnetIdentity.cs`, и
реализация переносится в VmsCfg единственной копией. Уникальность пары обеспечивает первичный
ключ `device.id`: два одинаковых набора полей дают один и тот же UUID. `network_key` объявлен
`editable_on_update: false`, поэтому идентичность не меняется; `address` — DADR в hex, проверяется
`pattern` в манифесте.

### Features (VmsMap)

```sql
CREATE TABLE device_feature (
  node_id uuid NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
  feature text NOT NULL,
  PRIMARY KEY (node_id, feature)
);
```

Features — факт о конкретном устройстве, а не о виде: два радара могут отличаться, BACnet может
уметь только чтение. Базовый набор объявляет манифест (`features`), фактический приходит в снимке
и заменяет набор на узле. GUI показывает действия по пересечению; сервисы всё равно валидируют
операцию. Это не capabilities контракта: capabilities говорят, какие модули реализует адаптер,
features — что умеет данное устройство.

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

Placement — место установки **устройства**, а не его динамических объектов: треки радара и
карточки СКУД не создают узлов и реплик и не попадают в `device_placement`. Части устройства —
статическая иерархия из снимка; динамика — канал extension, если для неё есть компонент.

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
    CameraSetup camera = 2;          // единственный core-owned вид; поля проектируются из summary
    GenericConfig generic = 3;       // все manifest-driven виды: поля по дескриптору манифеста
  }
}
message GenericConfig {
  google.protobuf.Struct fields = 1;
}
message ListDevicesRequest {
  string kind = 1;
  string integration = 2;
  int32  page_size = 3;
  string page_token = 4;
}
message IntegrationRouteRequest {
  string integration_id = 1;
  // Конкретное устройство. Пусто — маршрут уровня интеграции, допустимый только при одном
  // зарегистрированном экземпляре; D1 разрешает назначение устройства.
  string device_id = 2;
}
message IntegrationRoute {
  string integration_id = 1;
  string app_id = 2;      // экземпляр; внутренний deployment-факт
  bool   available = 3;   // экземпляр известен и его heartbeat свежий
}
```

`CameraSetup` переиспользуется как конфигурация: дублировать сорок полей в новом сообщении хуже,
чем объявить правило. `Device.summary.id`, `name` и `enabled` — авторитетны; сервер заполняет
`CameraSetup.camera_id`/`name` из summary при чтении и игнорирует их при записи; `disabled` в
`CameraSetup` больше нет.

`GenericConfig` — вариант для всех manifest-driven видов, включая BACnet и наши собственные:
VmsCfg проверяет поля по `DeviceFieldDescriptor` манифеста (обязательность, тип, `pattern`,
`min`/`max`, `enum`, неизвестные поля отклоняются), но не интерпретирует их. Адаптер получает
`Struct`, переводит в свою типизированную модель и проверяет смысл. Для `camera` вариант `generic`
отклоняется: у неё есть типизированный `CameraSetup`.

`container_id` — производное поле, а не колонка `device`: у камеры это `camera_setup.server_id`
(соединение с типовой таблицей), у manifest-driven вида — `root` (пусто). Индекс
`(kind, name, id)` остаётся на реестре.

`CfgService`:

- `ListDevices` — страница `DeviceSummary`; `GetDevice` — summary + конфигурация;
- `CreateDevice` — `id` пуст для видов с серверной идентичностью, для камеры принимается клиентский
  UUID; неизвестная пара `kind`/`integration` отклоняется;
- `UpdateDevice` — `id` обязателен, идентичность (`kind`, `integration`, для BACnet — пара
  `network_key`/`device_instance`) неизменяема, серверные поля игнорируются; смена интеграции —
  это удаление и создание заново (новый `generation`), а не правка;
- `SetDeviceEnabled` — включение/отключение без правки конфигурации;
- `DeleteDevice` — полное удаление устройства;
- `ListDeviceKinds` — дескрипторы зарегистрированных видов (built-in + манифесты);
- `ResolveIntegrationRoute` — `integration_id` + `device_id` → `app_id` экземпляра и `available`;
  внутренний маршрут для `ExecuteCommand`/`ProbeDevice`/`GetObjects`/`Discover`/`Health`,
  браузеру не отдаётся;
- `RegisterIntegration`, `Heartbeat` — регистрация экземпляра адаптера и его живость; манифест
  при этом принадлежит интеграции.

`ListDeviceKinds` намеренно не содержит `app_id`: дескриптор уходит в браузер, а маршрут —
внутренний deployment-факт. VmsMap и web_srv получают его отдельным `ResolveIntegrationRoute`;
это не горячий путь, поэтому маршрут не кэшируется, а запрашивается на вызов. `ListIntegrations`
также не отдаёт `app_id`: Admin → Integrations показывает число экземпляров, их версии и
агрегированную доступность, но не адреса Dapr. Единственное исключение — admin-only
`ListIntegrationInstances` (D4): `app_id` нужен администратору, чтобы выбрать экземпляр при
создании устройства, когда их несколько; значение проверяет VmsCfg, свободного ввода нет.

### Область `config_revision`

`config_revision` — версия **декларативной конфигурации устройства, которую читают адаптер и
карта**, а не любая запись в камерные таблицы. Правила:

- растёт один раз за транзакцию, если изменилось хотя бы одно сохраняемое поле `device` или
  типовой/manifest-driven конфигурации (сравнение значений до записи; no-op не двигает);
- не растёт от runtime-состояния и зеркал: `camera_states`, alarm/manual overrides,
  `schedule_active`, `effective_webrtc_stun_url`, stream stats;
- не растёт от конфигурации, у которой свой владелец и своё событие: назначение storage/archive
  (`storage-config-changed`), размещение на карте (`map-config-changed`);
- все пути записи идут через `DeviceRegistryStorage`/`IDeviceLifecycleHandler`; прямой SQL в
  обход реестра запрещён, тест перечисляет RPC, пишущие конфигурацию устройства, и требует либо
  bump, либо явную классификацию «runtime».

| Изменение | Ревизия |
|---|---|
| `name`, `enabled` | да |
| `camera_setup`: `server_id`, `onvif_conn`, `cred`, `media_mtx_server_id`, poll/filter settings, ROI и edge-backfill | да |
| `camera_stream`: набор потоков, `recordable`, заявленные размеры, базовый `recording_profile_id` | да |
| `camera_stream`: alarm/manual override, `alarm_override_until`, активация расписанием | нет — runtime |
| `device_config`: любое сохраняемое поле manifest-driven вида | да |
| назначение storage/archive, placement | нет — свои события |

Для камеры это означает, что каждый пишущий RPC из `CfgServiceImpl` (их больше десятка) получает
явную классификацию; «тихая» запись, меняющая конфигурацию без bump, — дефект теста, а не
допущение.

### Жизненный цикл в VmsCfg

Запись камеры — не `INSERT` в `camera_setup`: `CameraConfigService.ConfigureCameraAsync` назначает
хранилище по умолчанию, инвалидирует кэш, при смене сервера уведомляет старый узел и двигает
`cam-node-version`. Если заменить `SetupCamera` на `CreateDevice` в лоб, запись в БД сохранится, а
поведение — нет.

Поэтому общий API диспетчеризует не по `if kind == ...`, а по обработчику:

```
IDeviceLifecycleHandler          // VmsCfg, не часть SDK
  Validate(Draft)                // структура + правила манифеста
  Create(Device)                 // device + конфигурация + побочные эффекты
  Update(Device)
  SetEnabled(Device, bool)
  Delete(Device)
```

- `CameraLifecycleHandler` оборачивает `CameraConfigService`/`CameraStorage` и сохраняет все
  существующие побочные эффекты; он один на весь core-owned вид;
- `ManifestDeviceLifecycleHandler` пишет `device_config` для всех manifest-driven видов — и BACnet,
  и радара, и стороннего датчика. Отдельного обработчика на вид не требуется; предметная логика
  живёт в адаптере.

`DeviceRegistryStorage` — реестр `device`; существующий `DeviceStorage` (настройки цифровых входов
и реле камеры) переименовывается в `CameraDeviceSettingsStorage`, чтобы два класса с одинаковым
именем не означали разное. Переименование механическое, без изменения поведения.

```proto
message DeviceFieldDescriptor {
  string name = 1;
  string type = 2;              // string | integer | boolean | enum | secret (семантика пока не определена)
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
  string container = 5;                // server | root
  string connection_loss_state = 6;    // DISCONNECTED | OFFLINE
  repeated DeviceFieldDescriptor fields = 7;
  repeated CapabilityDescriptor capabilities = 8;
  repeated StateDescriptor states = 9;
  repeated CommandDescriptor commands = 10;
  repeated ExtensionDescriptor extensions = 11;
  repeated string features = 12;       // базовый набор возможностей устройства
  string config_storage = 13;          // typed | generic
  bool   placeable = 14;
  bool   children_placeable = 15;
  IdentityDescriptor identity = 16;
  repeated ObjectTypeDescriptor object_types = 17;
  uint32 config_schema_version = 18;   // схема полей вида; растёт при несовместимом изменении
}
message IdentityDescriptor {
  string rule = 1;              // caller | server | uuid5
  string namespace = 2;         // первый компонент имени для uuid5
  repeated string fields = 3;   // поля в порядке хеширования
}
message ObjectTypeDescriptor {
  string kind = 1;
  string title_key = 2;
  string parent = 3;            // пусто — ребёнок канонического узла
}
message CapabilityDescriptor {
  string id = 1;                // ptz | video_stream | analytics | discovery | historical_data | alarm_control
  uint32 version = 2;
}
message ExtensionDescriptor {
  string id = 1;                // e.g. radar.tracking
  string version = 2;
  string schema = 3;            // имя/URL схемы данных расширения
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
  uint32 timeout_seconds = 5;   // по умолчанию — константа
}
```

**Ядро контракта — обязательное и маленькое.** Регистрация, конфигурация, иерархия, состояния,
команды и жизненный цикл реализует каждый адаптер. Всё, что нужно не всем, — `capabilities`:
необязательные модули контракта, каждый со своей версией. Неизвестный `capability.id` не ломает
адаптер: ядро сохраняет объявление и не показывает функциональность, для которой нет обработчика.
`extensions` — следующий уровень: собственные схемы данных и отдельный канал, без места в общей
модели устройства (треки радара, карточки СКУД). Их поддержка не обязательна для регистрации.

Эволюция контракта аддитивна: новые поля protobuf и новые capabilities/расширения не требуют
изменения старых адаптеров, а удаление или переименование поля — новая `api_version`. Это
совместимость между ядром и независимо разработанным адаптером, а не с прошлыми релизами ta_vms:
их нет. Ядро поддерживает диапазон версий каждой capability; адаптер, требующий неподдержанную
версию необязательной capability, отключает её, а не регистрацию целиком.

Дескриптор описывает **структуру**, а не поведение интерфейса: условная видимость, зависимые
поля, поиск устройств и нестандартные контролы остаются в специализированных компонентах.
Цвета и подписи состояний — из словаря VmsMap, не из VmsCfg. `StateDescriptor.class` — единственное,
что адаптер говорит о тревожности; `alarm` и цвет назначает Core.

Иерархия (`object_types`) и правило идентичности (`identity`) едут в дескрипторе, а не только в
`manifest` jsonb: по ним `GenericDeviceTranslator` строит части и вложенность, а Admin →
Integrations показывает вид, не разбирая манифест.

Отдельного списка операций в дескрипторе нет: `create`, `update`, `enable`, `disable`, `remove`
есть у каждого зарегистрированного вида, а `discover` — capability. Вид, у которого операция
действительно отсутствует, объявляет это явно, когда такой случай появится.

**Разделение ответственности:**

| VmsCfg | Frontend |
|---|---|
| какие виды существуют и их контейнер | общая страница списка и жизненного цикла |
| общие поля (`name`, `enabled`) и описание полей конфигурации | универсальная форма по дескриптору как запасной путь |
| capabilities/extensions вида и словарь доменных состояний | специализированная форма и панели управления |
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

kinds:
  - kind: fire_panel
    title_key: deviceKind.firePanel
    icon: fire
    container: root
    config_storage: generic         # по умолчанию: device_config + GenericConfig
    config_schema_version: 1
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
    features: [read, telemetry, alarm_control]
    capabilities:
      - { id: discovery, version: 1 }
    extensions: []                 # нестандартные возможности: id, version, schema
    states:
      - { code: FIRE_ALARM,    class: alarm }
      - { code: FIRE_PREALARM, class: warning }
      - { code: FIRE_FAULT,    class: warning }
    object_types:
      - { kind: zone,     title_key: deviceObject.zone }
      - { kind: loop,     title_key: deviceObject.loop, parent: zone }
      - { kind: detector, title_key: deviceObject.detector, parent: loop }
    map:
      placeable: true
      children_placeable: false
    commands:
      - { id: reset, title_key: command.reset, idempotent: false, params: [] }
```

Версия сборки адаптера — не часть манифеста: это свойство экземпляра, оно приходит в
`RegisterIntegration.version`. Разные экземпляры одной интеграции могут быть на разных версиях
при одном манифесте; версии, ломающие контракт, меняют `api_version`.

Это описание одинаково для нашего адаптера и для стороннего: авторство не меняет ни формат, ни
хранение. Единственное исключение — камера: её `config_storage: typed`, поля лежат в
`camera_setup`, а в контракте используется `CameraSetup`. Всё остальное — иерархия, capabilities,
extensions, состояния, команды, размещение — объявляется так же.

Камера объявляется так же (`integration: onvif`, `kind: camera`, `container: server`,
`connection_loss_state: DISCONNECTED`, `identity: caller`, части `digital_input`/`relay`;
потоки — не части устройства и в манифест вида не входят). Встроенный placeholder и
зарегистрированный манифест `VmsOnvif` не объявляют capabilities: обработчиков для них пока
нет, а capability — обещание обработчика. `video_stream`, `ptz` и `telemetry` остаются в
`features`; capabilities появятся по мере реализации обработчиков. Переход `VmsOnvif` на
контракт выполнен отдельным планом [`onvif-device-contract.md`](onvif-device-contract.md):
регистрация, живой манифест и обязательные методы `DeviceIntegration`; видеоконвейер остался
камерным.
Один адаптер может объявлять несколько видов; один вид могут объявлять несколько интеграций
(радар по Profile M и проприетарный радар). Ключ уникальности — пара `(kind, integration)`;
`kind` сам по себе не принадлежит интеграции.

**Манифест — не файл, который кто-то читает на диске.** Его приносит запущенный сервис при
`RegisterIntegration`; «обнаружение интеграции» — это регистрация плюс heartbeat, а не сканирование
Docker-сети. Поэтому VmsCfg не читает чужой образ и не зависит от его volume; манифест переживает
рестарт, а `ListDeviceKinds` работает и при остановленном адаптере.

«Fire Adapter» отдельным сервисом не вводится: `fire_panel` — вид, `bacnet` — интеграция.
Проприетарная панель — другая интеграция с тем же видом, если протокол другой.

### Регистрация и версии

- Экземпляр адаптера при старте загружает манифест (встроенный ресурс или файл) и вызывает
  `RegisterIntegration { integration_id, app_id, api_version, version, manifest }` с ретраями.
  `app_id` — Dapr-адрес экземпляра; реплики одного экземпляра делят его.
- VmsCfg валидирует: поддерживаемый `api_version`, схему манифеста, уникальность видов внутри
  интеграции, формат кодов состояний, параметров команд, правила идентичности, размеры полей.
- Манифест — уровня интеграции. Первый зарегистрировавшийся экземпляр создаёт запись
  `integration_manifest`; каждый экземпляр добавляет строку `integration_instance`. Повторная
  регистрация того же `(integration_id, app_id)` идемпотентна (версия сборки может смениться при
  rolling deploy); другой `app_id` — штатный второй экземпляр, а не конфликт.
- Экземпляр, приславший другой канонический манифест для уже зарегистрированной интеграции,
  получает `FAILED_PRECONDITION`: контракт у интеграции один. Пока нет версионирования
  манифеста, смена — ручная операция: остановить все экземпляры, удалить строку
  `integration_manifest` (экземпляры уходят каскадом), развернуть новую сборку; первая
  регистрация запишет новый манифест (процедура —
  [archive/device-integration-d0.md](device-integration-d0.md#обновление-манифеста)). Версионирование
  манифеста — отдельная задача, когда появится сценарий обновления без простоя.
- Код состояния глобален, как и строка `object_state_descriptions`: повторное объявление того же
  кода с другим классом отклоняется; одинаковый класс допустим (общий `SENSOR_OPEN` у разных
  видов).
- Манифест сохраняется; `ListDeviceKinds` отдаёт его даже при остановленном адаптере.
- Неизвестная `capability`: объявление сохраняется, регистрация проходит, функциональность без
  обработчика в GUI не показывается. Неизвестное `extension`: сохраняется в манифесте и видно в
  Admin → Integrations как «нет обработчика»; данные расширения идут по его собственному каналу и
  в общую модель устройства не попадают.
- Heartbeat — раз в 30 с (константа) на экземпляр; три пропуска — `stale` для экземпляра.
  Интеграция доступна, если свеж хотя бы один её экземпляр.
- Диапазон `api_version` поддерживает Core; адаптер с неподдержанной мажорной версией ядра не
  регистрируется, пишет ошибку и завершается ненулевым кодом. Неподдержанная версия необязательной
  capability отключает только её. Молча деградировать нельзя.
- `api_version` — уровня интеграции; `version` — сборки экземпляра, информативна (в Admin видно,
  если экземпляры на разных версиях). Совместимость определяется `api_version`, версиями
  capabilities и схемой. Контракт эволюционирует аддитивно: новые поля и модули не требуют
  изменения старых адаптеров; удаление или переименование — новая `api_version`.

**Схема конфигурации меняется вместе с видом.** `config_schema_version` объявляется манифестом и
пишется в `device_config.schema_version` при каждой записи. Новое необязательное поле ничего не
требует. Несовместимое изменение — новое обязательное поле, смена типа, удаление — адаптер при
старте приводит свои устройства к новой схеме: `ListDevices` → `GetDevice` → `UpdateDevice`
(конфигурацию своего вида пишет любой зарегистрированный экземпляр этой интеграции; `app_id`
принадлежит строке `integration_instance`).
VmsCfg показывает в Admin → Integrations число устройств на старой версии; устройство, которое
адаптер не привёл, остаётся с ошибкой конфигурации и `OFFLINE`, но не удаляется. Отдельного RPC
миграции нет.

### RPC

| Направление | Метод | Назначение |
|---|---|---|
| адаптер → VmsCfg | `RegisterIntegration` | манифест интеграции + версия экземпляра; идемпотентно по `(integration_id, app_id)` |
| адаптер → VmsCfg | `Heartbeat` | живость экземпляра; диагностику (активные устройства, последняя ошибка) отдаёт `Health`, в heartbeat её нет |
| VmsMap/web_srv → VmsCfg | `ResolveIntegrationRoute` | `integration_id` + `device_id` → `app_id` экземпляра + `available`; внутренний факт, в браузер не уходит |
| VmsCfg → адаптер | `ValidateConfig` | синхронная проверка конфигурации при создании/правке; если адаптер недоступен — только статическая схема, устройство создаётся и применится позже |
| VmsMap/Admin → адаптер | `ProbeDevice` | опрос по требованию для сверки и диагностики |
| VmsMap → адаптер | `GetObjects` | иерархия частей, когда снимка нет |
| web_srv → VmsMap → адаптер | `ExecuteCommand` | выполнение команды после проверки прав; `request_id`, идемпотентность, таймаут |
| web_srv → адаптер | `Discover` | поиск кандидатов; только у вида с capability `discovery`; возвращает поля кандидата — id вычисляет VmsCfg |
| Admin → адаптер | `Health` | статус, последняя ошибка, число активных устройств |

`ExecuteCommand` дедуплицируется по паре `(device_id, request_id)` в окне (константа): повтор
с тем же `request_id` возвращает результат первого выполнения, даже если параметры другие —
идентичность запроса задаёт `request_id`, а не команда и не её параметры. Для команды с
`idempotent: true` повтор — no-op с сохранённым результатом; неидемпотентная команда
автоматически не повторяется — таймаут возвращается вызывающему, а решение о повторе принимает
пользователь.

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
  `connection_loss_state`. Связь — отдельное измерение: она не смешивается с доменным состоянием
  устройства и не мешает ему; недоступное устройство сохраняет последнее доменное состояние и
  получает состояние связи.
- Доменные состояния нового вида больше не требуют миграции VmsMap: они объявляются манифестом и
  материализуются каталогом. Специализированный переводчик нужен только для предметной семантики
  (пожарная агрегация, композиция живости камеры).
- Состояние, которого нет в манифесте, — нарушение контракта, но не повод терять снимок: VmsMap
  логирует его, показывает `UNKNOWN` с классом `warning` и применяет остальные части. Так же
  неизвестный feature не скрывает устройство, а просто не даёт действия в GUI.

### Снимок и части

`device-snapshot`/`device-event` сохраняют текущий конверт и получают:

- `generation`, `config_revision` — для гейта;
- `epoch` — UUID процесса-публикатора, новый при каждом рестарте адаптера;
- `seq` — монотонный номер `device-event` внутри эпохи; у `device-snapshot` его нет;
- `observed_at` — время публикатора: свежесть и сравнение между эпохами, не порядок внутри эпохи;
- `features` — фактический набор возможностей устройства;
- `parts[].parent_token` — вложенность (ОПС: устройство → зона → шлейф);
- `reachable` — ответило ли устройство.

Порядок задаёт курсор, а не часы. В одной эпохе `device-event` применяется, если его `seq` больше
сохранённого; снимок в своей эпохе принимается всегда; при смене эпохи решает `observed_at`
отправителя — новый процесс авторитетен, а его счётчик начинается заново. Курсор хранится на узле
в `last_epoch`/`last_seq`/`last_observed_at` (`device_node` уже это хранит; `generation`
добавляется к нему), поэтому дубли, перестановки и рассинхронизация часов не применяют старое
поверх нового.

Части без `parent_token` — дети канонического узла. Часть, исчезнувшая из манифеста, помечается
`present=false`, её история и тревога сохраняются (существующее поведение `DeviceEventReconciler`).

**Снимок никогда не создаёт устройство.** Узел создаётся только из каталога VmsCfg; снимок
применяется, если `(device_id, generation)` известно каталогу, а `config_revision` не старше
известной. Снимок неизвестного устройства отбрасывается и логируется, а не порождает узел.
Поэтому запоздавший снимок удалённого устройства не может его воскресить: записи в каталоге нет,
а повторное создание с тем же UUID получает новую `generation`, и снимок старого поколения не
проходит гейт. Отдельная tombstone-таблица не нужна: её роль играют отсутствие записи и
`generation`.

`device_node` хранит `generation` канонического узла. Если каталог сообщает другое поколение для
того же `device.id` (событие удаления потеряно, устройство создано заново), `EnsureDeviceAsync`
считает это новым поколением: сбрасывает `last_epoch`/`last_seq`/`last_observed_at` строк
устройства, очищает доменные состояния и тревоги канонического узла (журнал сохраняется) и
принимает первый снимок нового поколения; части, которых в нём нет, помечаются `present=false`
общим правилом. Снимки и события старого поколения гейт отбрасывает по несовпадению `generation`.

Удаление: `DeleteDevice` → `device-config-changed` → VmsMap немедленно инвалидирует каталог и
удаляет поддерево; полная сверка убирает узлы, которых больше нет в каталоге, — это страховка от
потерянного события, а не основной механизм.

Данные extension не идут в `device-snapshot`: для них отдельный канал `device-extension` с
`{extension_id, version, device_id, payload}`. Ядро без зарегистрированного обработчика эти данные
не читает и не хранит; схема payload принадлежит расширению, и если данные должны переживать
рестарт, их хранит обработчик расширения, а не Core. Так треки радара или карточки СКУД не
попадают в общую модель устройства и не требуют её изменения.

### Отказоустойчивость и безопасность

- Адаптер недоступен: устройства остаются, состояние переходит в `connection_loss_state` по
  порогу, команды возвращают `UNAVAILABLE`, конфигурация сохраняется и применится при возврате.
  `Health` адаптера — живость процесса, а не состояние устройства: упавший адаптер не удаляет
  устройства и не меняет их конфигурацию.
- VmsCfg недоступен: адаптер работает на последней конфигурации, ретраит регистрацию и чтение,
  не падает.
- VmsMap недоступен: события теряются, после старта — полная сверка из VmsCfg и `GetObjects`.
- Дубли и перестановки: курсор `epoch`/`seq` + `generation`/`config_revision`; повторный снимок — no-op.
- Адаптер не имеет доступа к БД, правам, карте и размещению; только gRPC и pub/sub. Манифест не
  может выдать права.
- Команда имеет один маршрут авторизации: web_srv аутентифицирует пользователя, VmsMap проверяет
  права на узле, только затем вызывает адаптер по app id из регистрации. Адаптер повторно
  валидирует параметры и идемпотентность.
- `Discover` возвращает только кандидатов; устройство не создаётся. Пользователь выбирает
  кандидатов в GUI, и создание идёт обычным `CreateDevice`.
- Регистрация — доверенное deployment-действие: только внутренний Dapr-вызов в доверенной сети
  (mTLS/app-id), внешнего endpoint нет; VmsCfg сверяет заявленный `app_id` с идентичностью
  вызывающего из контекста вызова, а не доверяет телу запроса, записывает экземпляр
  `(integration_id, app_id)` и отвергает `config_storage: typed` для вида без core-owned
  обработчика. Отдельных ключей и внешнего каталога интеграций не вводим.

## Device Map Adapter в VmsMap

Модуль внутри VmsMap. Внешние адаптеры не меняются при его возможном выносе.

| Компонент | Замена | Ответственность |
|---|---|---|
| `IDeviceCatalog` / `VmsCfgDeviceCatalog` | `ICameraCatalog` / `VmsCfgCameraCatalog` | `ListDevices`/`GetDevice`/`ListDeviceKinds`/`ResolveIntegrationRoute`, версионный ключ, TTL |
| `DeviceConfigSubscriber` | `CameraChangeSubscriber` | `device-config-changed`, запуск reconcile; фильтр по `integration` — в адаптерах, карте нужны все виды |
| `DeviceResyncService` | `StartupResyncService` + камерный resync | один сериализованный проход: старт, событие, тик; сигналы схлопываются |
| `DeviceSnapshotGate` | камерный гейт в `CameraChangeSubscriber` | устройство известно и включено, поколение узла совпадает с каталогом, `config_revision` не старше; снимок не создаёт устройство |
| `IDeviceTranslator` | камерная ветка `DeviceEventReconciler` | `(kind, integration)` → узлы, части, состояния, тревоги; `GenericDeviceTranslator` по манифесту как запасной путь |
| `IDeviceExtensionHost` (опционально) | — | приём данных extension по его каналу (`device-extension` + `extension_id`); без зарегистрированного обработчика данные не хранятся и не превращаются в узлы |
| `IDevicePresenceSource` | `CameraPresenceService`/`Sweep` | живость по виду: камера — видео + probe + enabled; панель — свежесть снимка; общий — последний снимок |
| `DeviceNodeService` | `EnsureCameraAsync`/`RemoveCameraAsync` | `EnsureDeviceAsync`, `EnsurePartsAsync`, `RemoveDeviceAsync` (через `IDeviceRemovalHandler`); камерные методы уходят в камерный переводчик |
| `IDeviceRemovalHandler` / `GenericDeviceRemovalHandler` / `CameraDeviceRemovalHandler` | часть `RemoveCameraAsync` | общее удаление: поддерево и реплики, строки `device_node` и `device_diagram` по `(source_kind, source_id)`, части диаграмм; камера добавляет `ptz_geo_observation`/`ground_observation` по `camera_id` |
| `DevicePlacement` | `camera_placement` | общее размещение и опорная реплика |

Поток: `device-config-changed` → каталог → `EnsureDeviceAsync`/`EnsurePartsAsync` → снимок →
гейт → переводчик → состояние/тревога/журнал → реплики и диаграмма.

`GenericDeviceTranslator` читает манифест: типы частей, коды и классы состояний, features,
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
- **Создание** — меню зарегистрированных видов из `ListDeviceKinds`. У камеры это
  `discover` (существующий ONVIF-диалог), у панели — форма, у незнакомого вида — универсальная
  форма по дескриптору. Поиск показывается только при объявленной capability `discovery`; без неё
  создание начинается с формы.
- **Деталь** выбирается реестром фронтенда: `{ "camera:onvif": CameraDetail,
  "fire_panel:bacnet": PanelDetail }`; для незарегистрированной пары — `GenericDeviceForm`.
  Общие операции (сохранить, включить, отключить, удалить с предупреждением о каскаде) — в общем
  `DetailToolbar`.
- **Состояние** — из VmsMap существующим путём: `loadVisualStates(ids)` + `useMapLive`.
- **Действия устройства** (PTZ, управление, телеметрия, команды из манифеста) показываются по
  features конкретного устройства (пересечение с объявленным) и capabilities вида; универсальная
  форма команды строится по `CommandDescriptor`.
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

**Границы вех.** D1 — пункты 1, 2 и переключение согласованных потребителей (VmsFs, VmsOnvif,
VmsMap, кэши web_srv) на `device-config-changed`; D2 — пункт 3, универсальный путь VmsMap.
Пункт 4 не расширяется на video_srv/VmsPtzTrackingSingleton/VmsAnalyticsSingleton/VmsUtils: они
остаются на `server-config-changed` (включая runtime и расписание) и перечислены в
`docs/future_plans/35-camera-config-event-consumers.md`. `server-config-changed` сохраняется для
серверов, MediaMTX и этих четырёх потребителей, а не становится вторым способом конфигурирования
новых видов. Полная детализация — [`device-integration-d1-d2.md`](device-integration-d1-d2.md).

## BACnet как второй вид (D3)

Сохраняются решения среза: `part_kind='zone'` (`part_token` = instance `lsz`), отдельный
пожарный переводчик, возврат тревог — `returned`, `FIRE_ALARM` — единственное агрегируемое
состояние, зеркалирование тревог, права по любой гео-реплике, удаление каскадом.

Меняется идентичность узла: `source_kind` становится `kind` (`fire_panel`), а не `bacnet`;
`source_id` — `device.id` (UUIDv5). Совместимость не сохраняется: старые узлы `bacnet` — тестовый
срез, их удаляют и создают заново; параллельных форм и переходной миграции нет.

Добавляется: манифест `bacnet`/`fire_panel` с `config_storage: generic`, `GenericConfig` вместо
отдельного сообщения панели, UUIDv5 из полей конфигурации в VmsCfg, регистрация в VmsCfg, чтение
конфигурации по gRPC с ретраями и атомарной заменой, снимок с `generation`/`config_revision` и
`parent_token` для шлейфов, `FirePanelTranslator` вместо отдельной ветки, `BACNET_PANELS_FILE`
исчезает из кода, `.env`, compose, launch и `ta_install`. Таблицы `bacnet_panel` больше нет: это
первый наш вид на том же manifest-driven пути, что и сторонний адаптер.

**Сделано (2026-12-11).** Отличия от примера манифеста ниже: `discovery` и `reset` не объявлены;
состояние `NORM` добавлено как «спокойно»; поля конфигурации — `network_key`, `device_instance`,
`network`, `address`, `host`, `port`; зоны плоские (шлейфов в снимке нет, `parent_token` поддержан
общим путём и проверен тестом). Потеря связи — общий `OFFLINE`, а не `FIRE_PANEL_OFFLINE`.
Провижининг — `REST /api/devices` в web_srv; журнал пожарного состояния — общий `device_state`.
Манифест и адаптер — `dotnet/VmsBacnet`, переводчик — `VmsMap/Adapter/FirePanelTranslator.cs`.

**Правки по ревью после мержа (2026-12-11).** Снимок применяется целиком или не применяется:
generic-переводчик отвечает, применил ли он снимок, и `FirePanelTranslator` согласует пожарные
записи только для применённого (иначе опоздавший `FIRE_ALARM` воскрешал уже снятую тревогу).
Проверка cursor и запись строк, состояний и агрегации идут одной транзакцией под advisory-ключом
`device-node:{kind}:{id}` — он первый в порядке блокировок карты ([locks](../../maps/locks.md)); тот же
ключ берут события, так что снимок и событие одного устройства не обгоняют друг друга
(`DeviceSnapshotRacePostgresTests`). В `PanelPoller` ошибка публикации больше не считается отказом
панели: серия доступности не растёт, недоставленный переход повторяется следующим циклом, а
`LastError` чистится вместе со счётчиками отказов.

## Расширяемость

Контракт не должен расти с каждой интеграцией: обязательное ядро остаётся маленьким, всё
необязательное — модули.

| Слой | Что это | Кто реализует | Как эволюционирует |
|---|---|---|---|
| Core Contract | регистрация, конфигурация, иерархия, состояния, команды, жизненный цикл | каждый адаптер | редко, только общезначимое; удаление или смена семантики — новая `api_version` |
| Capabilities | стандартные необязательные модули: `ptz`, `video_stream`, `analytics`, `firmware_update`, `discovery`, `historical_data`, `alarm_control` | адаптер объявляет нужные с версией; ядро реализует известные | независимо: новая capability не требует изменения старых адаптеров |
| Extensions | собственные схемы и каналы данных: `radar.tracking`, `access_control` | адаптер и специализированный обработчик/UI | версия и схема; неизвестное сохраняется, но не ломает регистрацию |
| Platform extension | новая семантика объектов, особые правила тревог, собственный переводчик | изменение VmsMap/фронтенда | осознанная разработка, а не условие для обычного адаптера |

Отсюда три практических случая:

- **полностью декларативный** — Core Contract плюс `config_storage: generic`: ядро не меняется;
- **расширенный** — Core Contract плюс стандартная capability или extension; может понадобиться
  компонент фронтенда, но хранение, карта и права общие;
- **глубокая интеграция** — новая семантика; это platform extension, core-owned вид с
  `IDeviceLifecycleHandler`, переводчиком и, возможно, типовой таблицей.

Динамические объекты (треки радара, карточки СКУД) не становятся дочерними устройствами и не
меняют базовую модель: они живут в канале своего extension и отображаются специализированным
компонентом, если он есть. Из YAML не делается универсальный язык программирования.

**Конечная цель:** разработчик пишет отдельный сервис, реализует небольшой набор обязательных
интерфейсов, описывает вид в `manifest.yml`, запускает контейнер — и получает интеграцию без
изменений VmsCfg, VmsMap и web_srv. Deployment-записи (compose, `.env`, `../ta_install`, Windows
`services.json`) при этом нужны: «без изменений в ядре» не означает «без изменений в установке»,
и динамический каталог/hot-plug в этот план не входит.

Доказательство — синтетический адаптер (`kind='test_sensor'`, `integration='test'`,
`config_storage: generic`) в тестовом профиле: регистрация → создание → узел → палитра →
размещение → состояние → команда без правок общих сервисов. Он же — эталонный пример SDK, поэтому
идёт первым, а не последним. Следующий реальный кандидат — радар (Profile M,
`plans/archive/30-onvifsim-virtual-radar.md`).

## Вехи

### D0. SDK, контракт и реестр манифестов

> Детальный план вехи: [archive/device-integration-d0.md](device-integration-d0.md).

`proto/device_integration.proto` — сервис `DeviceIntegration` (`ValidateConfig`, `ProbeDevice`,
`GetObjects`, `ExecuteCommand`, `Discover`, `Health`), реализуемый адаптером (все методы, кроме
`Discover`, обязательны; `Discover` — при capability `discovery`); `RegisterIntegration`,
`Heartbeat` и `ResolveIntegrationRoute` добавляются в `CfgService` VmsCfg. Схема манифеста
(включая `config_storage`, `config_schema_version`, `identity`, `object_types`, `capabilities`
с версиями, `extensions`, `map`, `commands`), встроенный манифест
камеры, таблицы `integration_manifest` и `integration_instance`, регистрация
экземпляров/heartbeat/версии, `ListDeviceKinds` из
built-in и зарегистрированных манифестов, толерантность к неизвестным capability/extension,
библиотека `VmsIntegration.Contracts` и контрактные тесты, скелет эталонного синтетического
адаптера. Поведение устройств не меняется.

**Готово, когда:** синтетический адаптер регистрируется, появляется в `ListDeviceKinds` и Admin →
Integrations с полным дескриптором (поля конфигурации, иерархия, состояния, capabilities,
extensions, команды, размещение), heartbeat обновляет `last_seen_at` экземпляра, второй экземпляр
того же `integration_id` с тем же манифестом регистрируется отдельной строкой, а с другим
манифестом отклоняется, несовместимый `api_version` отклоняется, неизвестное extension не ломает
регистрацию, манифест переживает рестарт VmsCfg и адаптера.

### D1. Реестр и контракт конфигурации в VmsCfg

> Детальный план: [device-integration-d1-d2.md](device-integration-d1-d2.md).

Миграции `0002_device.sql`/`0003_device_config.sql` с заводом камер, `DeviceRegistryStorage`,
`device_config`, `IDeviceLifecycleHandler` и `ManifestDeviceLifecycleHandler`, переименование
существующего `DeviceStorage` в `CameraDeviceSettingsStorage`, proto `Device`/`DeviceSummary`/
`GenericConfig`/`ListDeviceKinds`, RPC, нормализация, структурная валидация manifest-driven
конфигурации, `DeviceConfigNotifier` с `device-config-changed` и версионным ключом. Камера
проходит через реестр; камерные RPC заменяются общим контрактом, их потребители и согласованный
набор подписчиков переключаются в этой же вехе.

**Готово, когда:** `ListDevices(kind=camera)` отдаёт существующие камеры с тем же поведением
(хранилище по умолчанию, инвалидация кэша, уведомление старого сервера), `GetDevice` — их
конфигурацию, `CreateDevice`/`UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice` работают для камеры,
синтетический вид с `config_storage: generic` создаётся и правится без таблицы на вид,
`ListDeviceKinds` отдаёт дескриптор, событие публикуется, тесты зелёные.

### D2. Общий путь VmsMap: синтетический вид и камера

`IDeviceCatalog`, `DeviceConfigSubscriber`, `DeviceResyncService`, `DeviceSnapshotGate`,
`GenericDeviceTranslator`, `CameraDeviceTranslator`, `IDeviceRemovalHandler` (общий и камерный),
`IDevicePresenceSource` для камеры, `DeviceNodeService` без камерных методов;
`camera_setup.disabled` уже удалён в D1, потребители уже переключены в D1. Поведение и страница
камеры не меняются.

Сначала общий путь доказывается на синтетическом виде, у которого нет ни одной строки
специализированного кода: узел, часть, состояние, тревога, команда, удаление. Камера переводится
после этого, не меняя поведения.

**Готово, когда:** синтетическое устройство проходит путь создание → узел → состояние →
тревога → команда (через адаптер; пользовательский путь с правами — D4) → удаление без правок
VmsMap; все потребители, включённые в объём D1/D2, читают камерную конфигурацию через
`device-config-changed` (video_srv, VmsPtzTrackingSingleton, VmsAnalyticsSingleton и VmsUtils
остаются на `server-config-changed` и вынесены в future_plans); камерные тесты, `VmsMap.Tests` и
стенд `all` зелёные; поведение камеры не изменилось; в общем пути VmsMap не осталось
`ICameraCatalog`/`CameraChangeSubscriber`/`EnsureCameraAsync`, при этом камерные
специализированные компоненты (геометрия, presence, камерный переводчик) остаются на месте.

### D3. BACnet через контракт

Манифест `bacnet`/`fire_panel` с `config_storage: generic`, регистрация, UUIDv5 из полей
конфигурации в VmsCfg, `VmsBacnet` без файла: gRPC-клиент, стартовые ретраи, подписка, атомарная
замена набора, один неизменяемый снимок на цикл, проверка `generation`/`config_revision` перед
публикацией, `FirePanelTranslator`, `parent_token` для шлейфов. Отдельной таблицы `bacnet_panel`
и сообщения `BacnetPanelConfig` нет — тот же manifest-driven путь, что у синтетического вида.

**Готово, когда:** панель, созданная через API, опрашивается без рестарта, удалённая перестаёт,
снимок изменённой посреди цикла панели не публикуется, `BACNET_PANELS_FILE` нигде не осталось,
VmsBacnet поднимается при недоступном VmsCfg, стенд `all` зелёный.

Шаги:

- [x] Контракт: `ListDevicesRequest.instance_app_id`, `UpdateDeviceRequest.expected_config_revision`;
      SDK читает устройства своего экземпляра.
- [x] Манифест `bacnet`/`fire_panel`; `VmsBacnet` на SDK: регистрация, подписка, атомарная замена
      набора, снимки с `generation`/`config_revision`, `invalid_configs`.
- [x] VmsMap: `FirePanelTranslator`, резолвер `(kind, integration)`, grace-период sweep, снятие
      BACnet-обходов.
- [x] web_srv: REST `/api/devices`; 409 на устаревшую ревизию.
- [x] Стенд `tests/fire-panel`: провижининг через REST, `OFFLINE`, удаление/пересоздание без файла.
- [x] `../ta_install`: `BACNET_PANELS_FILE` и `init_files/bacnet` удалены.
- [x] Документация и future_plans.
- [x] Живые проверки: `fire_panel_bench.py all`, камера и синтетика зелёные.
      Проверено 2026-12-11 на dev-стеке и compose: стенд `all` (провижининг, `OFFLINE`,
      удаление/пересоздание), `devicebench` exit 0, `VmsBacnet` при остановленном VmsCfg
      ретраит и регистрируется после подъёма, `PUT /api/devices` переводит панель на другой
      `host` без рестарта, `Admin → Integrations` показывает `bacnet`/`fire_panel`.

### D4. Универсальный GUI

Детальный план — [`device-integration-d4.md`](device-integration-d4.md): решения, контракты,
15 шагов с чекбоксами, тесты и живая проверка. Отличия от исходной формулировки:

- `Admin → Devices` — дефолтная страница админки; `Cameras` остаётся специализированным разделом.
- Универсальная форма по дескриптору вида; камера сохраняет `CameraSetupPanel`.
- Выбор экземпляра интеграции при создании: `app_id` приходит только через admin-only
  `GET /api/integrations/{id}/instances`; значение повторно проверяет VmsCfg.
- `restoreDeviceId` — воссоздание устройства с прежним id. Журнал и закрытые тревоги переживают
  удаление (`events.object_id`/`alarms.object_id` теряют FK на `objects`); живые состояния,
  открытые тревоги, права и размещение удаляются и не восстанавливаются.
- Команды `CommandDescriptor` — сквозной путь web_srv → VmsMap → адаптер с правом `control`,
  `request_id`, согласованными таймаутами и журналом; дедупликация — обязательный контракт
  адаптера.
- `Admin → Integrations` показывает версии, экземпляры и health; `builtin` определяется типом
  интеграции, а не числом экземпляров.

Admin → Devices: список, фильтр, создание из меню видов, камера через discovery, панель через
форму, деталь по реестру фронтенда, универсальная форма по дескриптору как запасной путь,
включение/отключение, удаление с предупреждением, статус из VmsMap, команды по
`CommandDescriptor`, i18n и vitest. Admin → Integrations.

**Готово, когда:** панель создаётся, правится, отключается и удаляется из браузера; камера
продолжает работать; синтетический вид без специализированного компонента получает рабочую
универсальную форму; интеграции видны с версией и health.

### D5. Размещение и палитра

Детальный план — [`device-integration-d5.md`](device-integration-d5.md): решения, контракты,
7 шагов с чекбоксами, тесты и живая проверка. Отличия от исходной формулировки:

`device_placement` + `camera_geometry`, перенос строк из `camera_placement` (миграция
`0004_device_placement.sql`; baseline не меняется), обновление `RightsService`,
`ContextScopeQuery`, `ControlObjectQuery`, `StatesUpdateService`, `MapLocks` и остальных
потребителей; палитра из `ListDevices`, `pendingNode`, одно действие размещения, Playwright.

- `is_reference` общий, но семантика потребителей сохраняется: камера — только опорная реплика,
  не-камерное устройство — любая гео-реплика (права, контекст, зеркалирование).
- Геометрия — только у камеры, отдельной строкой `camera_geometry`; у панели её нет.
- `DevicePlacement` несёт `device_id`, `kind`, `node_id` (реплика) и `device_node_id`
  (канонический узел) — браузер не вычисляет хешированный id сам.
- `GetReferencePlacement` удаляется: потребителей нет; опорную реплику даёт список.
- Палитра читает реестр страницами, с серверным поиском по имени (`pg_trgm`), фильтрами вида и
  сервера/«без сервера», группировкой по `container_id` и состоянием из VmsMap (`deviceStatus`), а
  не камерным `cameraMapStatus`. Та же строка поиска есть на `Admin → Devices`.
- `ControlObjectQuery` работает с любым `device_node`: `device_id` вместо `camera_id`, вид целого
  устройства — `device`, `device_name` вместо `camera_name`, части палитры — любого вида.
- Не-камерные части из палитры размещаются наравне с камерными; `children_placeable` пока не
  используется, а столбец размещения в `Admin → Devices` не вводится — это записано в
  `future_plans/39`.

**Готово, когда:** камера и панель ставятся на карту одним действием без поиска; ссылок на
`camera_placement` не осталось; права, контекст и зеркалирование проходят прежние тесты;
состояние видно в палитре, в том числе при остановленном адаптере (`OFFLINE`/`DISCONNECTED` по
виду).

### D6. Шаблон, контрактные тесты, стенд, документы, ревью

> Детальный план — [`device-integration-d6.md`](device-integration-d6.md): решения, девять шагов с
> чекбоксами, тесты и живая проверка. Отличия от исходной формулировки:
>
> - D5 влит в master; D6 стоит на нём.
> - `VmsOnvif` не переводился в D6 (переход отложен вместе с capabilities); позже выполнен
>   отдельным планом [`onvif-device-contract.md`](onvif-device-contract.md), и контрактные тесты
>   теперь покрывают также `VmsOnvif`.
> - Шаблон — скелет, выделенный из `VmsTestSensor`; сам синтетический адаптер не генерируется и
>   остаётся эталоном. Согласованность доказывает smoke-скрипт, который генерирует, собирает и
>   тестирует одноразовый адаптер и его Docker-образ.
> - REST-провижининг панели, `all` и удаление/пересоздание уже сделаны в D3; D6 добавляет `cold`,
>   `enable` и `reconfigure`, а не повторяет сделанное.
> - `init_files/bacnet` и `BACNET_PANELS_FILE` уже удалены; D6 проверяет отсутствие хвостов.

`dotnet new ta-vms-integration` (сервис, манифест, Dockerfile, Dapr, контрактные тесты) и README,
который проходит путь от пустого проекта до работающего адаптера: обязательные интерфейсы, пример
конфигурации, опрос, публикация снимка, команда, дочерние объекты, локальный запуск и отладка,
добавление в deployment. Синтетический адаптер собирается по этому шаблону. REST-провижининг
панели в стенде, `all`, сквозные сценарии (создание при остановленном VmsBacnet, включение,
удаление и повторное создание, смена адреса во время опроса, отключение), удаление
`init_files/bacnet` и файловых env, обновление `docs/maps/devices.md`,
`docs/maps/states-and-alarms.md` и `legacy/11-devices.md`, ревью «камера vs устройство».

**Готово, когда:** `fire_panel_bench.py all` зелёный, Playwright пройден, документы не
противоречат коду; разработчик, не знакомый с внутренним устройством ta_vms, реализует простой
адаптер по шаблону и README, пользуясь только публичным SDK и контрактом; синтетический вид
проходит путь регистрация → создание → узел → палитра → размещение → состояние → команда без
правок общих сервисов.

## Ограничения

- `kind`/`integration` проверяются манифестом и кодом, а не enum в БД: прямая запись в обход API
  может завести неизвестную пару (формат CHECK-ом проверен, смысл — нет).
- `CameraSetup` переиспользуется как конфигурация; расхождение summary и вложенных общих полей
  разрешается в пользу summary, поля-зеркала игнорируются на записи.
- Камерные RPC и DTO удаляются сразу, как только потребители переключены в той же вехе; никакого
  периода параллельной поддержки нет.
- Features — фактический набор, а не гарантия: устройство может объявить возможность, которую не
  выполнит; GUI скрывает действие, сервис всё равно валидирует. Неизвестная capability/extension
  не ломает регистрацию, но и не даёт функциональности без обработчика.
- Новый вид добавляет манифест и код адаптера: полностью декларативного вида без адаптера не
  будет. `GenericDeviceTranslator` покрывает простые виды, но не предметную семантику.
- Manifest-driven вид — наш или сторонний — не добавляет таблицу: конфигурацию хранит
  `device_config`, схему — манифест. Типизированный вид (сегодня только `camera`) добавляет
  таблицу и вариант `oneof` — это цена core-owned вида, а не образец для следующих интеграций.
- Тип `secret` объявлен, но его семантика (write-only, кому возвращается значение, шифрование)
  пока не определена; единственные учётные данные сегодня — камерные, в типовой `camera_setup`.
  Manifest-driven вид с секретом не пишется, пока это не решено.
- Совместимость контракта аддитивна для независимых адаптеров, но не с прошлыми релизами ta_vms:
  их нет. Удаление поля или смена семантики — новая `api_version`, а не переходный слой.
- Доменные состояния объявляются манифестом и материализуются каталогом; строки словаря больше
  не требуют миграции. Специализированный переводчик/компонент фронтенда по-прежнему требует кода.
- Геометрия размещения типоспецифична: `camera_geometry` сейчас, геометрия радара — отдельной
  таблицей позже; общая таблица с полями «на всякий случай» не вводится.
- Видеопотоки, архивы, PTZ, ONVIF/BACnet-протоколы, аналитика и ROI остаются
  специализированными; унификация их не касается.
- `device_node` получает `generation`; `owner_id`-реплики, права, тревоги и журнал не меняются.
- Окно расхождения VmsCfg ↔ VmsMap: событие — секунды, проверка версии — до минуты, полная
  сверка — до пяти минут; снимки в этом окне отбрасываются гейтом.
- BACnet-ограничения среза сохраняются: периодический опрос вместо COV, `Present_Value` 0–3 —
  профиль SME BACnetSim, VmsBacnet — один экземпляр на установку, порог watchdog — константа.
- `updated_at` не вводится; если понадобится сортировка «недавно изменённые», это отдельное
  требование к колонке.
- Обратная совместимость с прошлыми релизами не поддерживается: их не было, тестовые данные и
  установки пересоздаются. Схема, события и RPC меняются сразу, без переходных форм. Это не
  отменяет версионирование контракта для независимых адаптеров: `api_version` и версии
  capabilities — координация ядра с адаптером, а не совместимость с прошлым ta_vms.
- Миграция БД и все сервисы выкатываются одним изменением; зеркал для чтения старой версией нет.
- Манифест персистентный, но потеря БД означает повторную регистрацию адаптеров; встроенный
  манифест камеры страхует холодный старт, для остальных видов — регистрация при старте.
- Динамическая регистрация не отменяет deployment-записи для процесса адаптера (compose,
  `../ta_install`, Windows `services.json`); «без изменений в ядре» не означает «без изменений в
  установке».
- Внешний каталог интеграций, hot-plug без deployment-записей и универсальный UI-движок в этот
  план не входят. Extension schema — это данные, а не код: без обработчика ядро их только хранит и
  показывает в Admin → Integrations.

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsCfg, VmsBacnet, VmsMap (с `VMS_MAP_TEST_DSN`)
  и web_srv.
- VmsCfg: manifest-driven конфигурация проходит/отклоняется по дескриптору (обязательные,
  неизвестные, `pattern`, `min`/`max`), `config_storage: typed` для вида без core-owned
  обработчика отклоняется; `config_revision` растёт на декларативных записях и не растёт на
  runtime-переопределениях; `CreateDevice` вычисляет id по правилу `identity` и отвергает правку
  полей идентичности; `config_schema_version` пишется в `device_config.schema_version`.
- VmsMap: снимок неизвестного/удалённого устройства отбрасывается и не создаёт узел; запоздавший
  снимок старой `generation` и `device-event` со старым `seq` в той же эпохе не применяются;
  событие нового процесса принимается и сбрасывает счётчик; новое поколение сбрасывает курсор и
  старые состояния; удаление убирает поддерево, реплики и диаграммы, а у камеры — наблюдения по
  `camera_id`; неизвестное состояние не теряет остальные части.
- Контрактные тесты `VmsIntegration.Contracts` для `VmsOnvif`, `VmsBacnet` и синтетического
  адаптера: регистрация, версии, capabilities, extensions, состояния, части, команды; неизвестное
  extension не ломает регистрацию.
- Фронтенд: `npm test` (vitest) и `tsc`.
- `docker compose --profile bacnet up -d bacnetsim`; dev-стек; `python3
  tests/fire-panel/fire_panel_bench.py all`.
- Playwright: Admin → Devices (создание камеры и панели, правка, отключение, удаление), Admin →
  Integrations, общая палитра карты, узел при остановленном адаптере.
- Миграции применяются номерными файлами (`VmsCfg/0001_integration_manifest.sql`,
  `0002_device.sql`, `0003_device_config.sql`;
  `VmsMap/0001_device_states_features.sql` (включая `device_node.generation`),
  `VmsMap/0002_device_placement.sql`); baseline не
  меняется. Миграции переносят существующие тестовые данные и сразу удаляют заменённые колонки.
