# План: Интеграции → экземпляры → устройства

> **Статус (2026-12-13): закрыт.** Все три этапа слиты в `master`: этап 1 —
> `integration/instance-registry`, этап 2 — `ui/devices-instance-tree`, этап 3 —
> `integration/instance-deployment` (`ta_install` и небольшие правки `ta_vms`), сведённые этапы 2
> и 3 — `integration/instances-stage2-3`. Проверка целиком пройдена — результаты в разделе
> [«Проверка целиком»](#проверка-целиком); найденный при ней дефект внешнего экземпляра исправлен
> в `integration/instance-external-config` и тоже слит в `master`.
> Принятые решения: `integration_instance` и `integration_instance_placement` разделены;
> размещение не входит в `config`; `bacnet` — один экземпляр на машину как правило `apply`;
> `camera_setup.server_id` остаётся видеоспецифичным; модель — одна локальная установка.

Ветки: этап 1 режется от `master`; этапы 2 и 3 — от обновлённого `master` после слияния этапа 1
и независимы друг от друга. Этап 3 зависит только от этапа 1, этап 2 тоже. Если жизненный цикл
важнее UI, этап 3 можно выполнить сразу после этапа 1, не дожидаясь этапа 2.

1. `integration/instance-registry` — `ta_vms`: модель экземпляра, владение устройствами, API.
2. `ui/devices-instance-tree` — `ta_vms`: дерево «Интеграция → Экземпляр → Устройство», камера и потоки.
3. `integration/instance-deployment` — `ta_install` (+ минимальные правки `ta_vms`): применение определений экземпляров средствами deployment.

## Ответ на вопрос о запуске экземпляров

Экземпляры **не запускаются из web_srv**. Разделяем плоскости:

- **UI + VmsCfg — плоскость управления.** Администратор создаёт *определение* экземпляра:
  интеграция, `app_id`, отображаемое имя, размещение, конфигурация, желаемое состояние
  (`running` / `stopped`). Это запись в `integration_instance`, а не процесс.
- **Deployment — плоскость исполнения.** Команда `instances apply` на машине размещения читает
  определения, предназначенные этой машине, и приводит к ним docker-compose / TaVmsHost:
  запускает адаптер и его Dapr sidecar или останавливает их. UI только показывает фактическое
  состояние по heartbeat.

Почему не «кнопка запуска» в интерфейсе:

- `web_srv.Server` — реплицируемый и непривилегированный; управление процессами и Docker — не его
  ответственность. Это нарушило бы и масштабирование, и границу безопасности.
- Dapr app id — это идентичность процесса и sidecar; порты, Sentry-токены и сетевые пространства
  выдаёт deployment, а не браузер.
- `VmsBacnet` держит один локальный BACnet/IP-контекст и фиксированный UDP-порт 47809, поэтому на
  одну машину допускается один его экземпляр. Это правило `apply` для конкретной интеграции, а не
  ограничение модели экземпляров.
- Уже существует проверенный слой исполнения: compose-профили, TaVmsHost, node enrollment. Второй
  супервизор в web_srv был бы дублированием.

Один клик «создать и запустить» можно добавить позже отдельным per-machine агентом, который читает
те же определения. Модель и API от этого не изменятся. Это записывается в
`docs/future_plans/42-integration-instance-agent.md`, если не делается сейчас.

Камеры — первый частный случай: их «экземпляры» — узлы `media_server_node`, которые создаются
deployment/enrollment. UI показывает их в дереве, но не создаёт и не останавливает.

## Модель

```
Устройства
├── Все устройства                     (глобальный поиск, постранично)
├── Камеры                             (интеграция onvif, builtin)
│   ├── vms                            (экземпляр: app_id vmsonvif, узел vms)
│   │   ├── camera-1
│   │   └── camera-2
│   └── vms-2                          (app_id vmsonvif-2, узел vms-2)
│       └── camera-3
├── BACnet                             (интеграция bacnet)
│   ├── bacnet1                        (app_id bacnet1, машина vms)
│   │   ├── panel-1
│   │   └── panel-2
│   └── bacnet2                        (app_id bacnet2, машина vms-2)
│       └── panel-3
├── <другая интеграция>                (из зарегистрированных манифестов)
│   └── «экземпляров нет»              (+ добавить экземпляр)
├── Другие устройства                  (интеграция без манифеста)
└── Не назначено                       (device.instance_app_id IS NULL)
```

Три уровня разделены:

| Уровень | Сущность | Где живёт |
|---|---|---|
| Тип интеграции | `integration_manifest` | VmsCfg |
| Экземпляр | `integration_instance` | VmsCfg |
| Устройство | `device` | VmsCfg, `device.instance_app_id` → экземпляр |

- **`device.instance_app_id` — универсальный владелец устройства.** Он уже есть в БД, proto и
  фильтре `ListDevicesRequest`; не хватает только выдачи в DTO и прохода из web-слоя.
- **`camera_setup.server_id` остаётся видеоспецифичным** — маршрутизация потоков, VmsFs/VmsOnvif.
  Это не владелец интеграции.
- **`media_server_node` не становится универсальным экземпляром.** Это узел видеоподсистемы.
  Экземпляры интеграции `onvif` — *проекция* узлов: у камеры `instance_app_id = onvif_id` узла.
  У BACnet никакого `media_server_node` нет; у него собственный `app_id`.
- **Идентичность, конфигурация и размещение — разные вещи.** `integration_instance` описывает,
  что это за экземпляр и как он настроен; `integration_instance_placement` — назначение
  экземпляра машине deployment. Это отдельная строка `(app_id, deployment_node)`, а не поле
  экземпляра. `deployment_node` — идентификатор узла deployment (`vms`, `vms-<name>`), не
  `media_server_node.server_id` и не видеоузел; совпадение значений — общее пространство имён, а не
  тождество сущностей. VmsCfg читает только идентификатор узла (для проверки размещения) и не
  читает видео-колонки и статусы; статус builtin-экземпляра из узла считает web_srv.
  `camera_setup.server_id` остаётся видеоспецифичным. Отдельного реестра deployment-машин не
  вводим: список узлов — существующий `ListNodes` / `GET /api/deployment/nodes`. Сегодня каждая
  машина deployment — узел видео-подсистемы, поэтому этого списка достаточно; машина без
  видеоузла — отдельное расширение на будущее.
- **Размещение не входит в `config`.** То, что в обсуждении называлось `placement_server_id`,
  хранится строкой `integration_instance_placement.deployment_node`, а не колонкой экземпляра и не
  полем конфигурации: это инфраструктурное свойство, а `config` — параметры адаптера.
  `BACNET_LOCAL_IP` — наоборот, конфигурация сетевого интерфейса адаптера и остаётся в `config`.
- **Один экземпляр `bacnet` на машину — правило deployment, не модели.** `apply` отказывает
  второму экземпляру `bacnet` на одном `deployment_node` на любой платформе: адаптер держит один
  локальный BACnet/IP-контекст и фиксированный UDP-порт 47809. Универсальный реестр этого не
  запрещает: экземпляры одного типа на разных машинах — норма. Второе определение останется в UI
  «ожидает запуска», `apply` печатает причину отказа. Ограничение можно пересмотреть, если
  появится настраиваемый UDP-порт и несколько сетевых контекстов в адаптере.
- **Dapr-адресация.** `app_id` — единственная идентичность экземпляра; вызывающие не знают
  физическую машину, Dapr разрешает имя в адрес. Регистрация и heartbeat сами идут через service
  invocation, поэтому живой heartbeat уже доказывает, что sidecar и name resolution работают;
  отдельная проверка доступности при `apply` не нужна. Размещение нужно только deployment, чтобы
  решить, какая машина применяет определение. Вся модель — одна установка (core и узлы в одной
  локальной сети, Consul/mDNS); экземпляры в разных сетях и площадках в неё не входят.
- **Группы и виды не хардкодятся.** Группа — интеграция из `ListIntegrations`; её заголовок —
  новый `integration.title_key` манифеста с запасным вариантом `integration_id`. Виды устройств и
  поля конфигурации — из манифеста (`DeviceKindDescriptor`, `IntegrationSummary.instance_fields`).

### Экземпляр: поля и состояния

`integration_instance` расширяется:

| Поле | Смысл |
|---|---|
| `integration_id`, `app_id` | ключ; `app_id` глобально уникален (Dapr app id) |
| `display_name` | имя в дереве (`vms`, `bacnet1`); для зарегистрированных по умолчанию `app_id` |
| `config` (jsonb) | конфигурация экземпляра по схеме манифеста; `NULL` — значения по умолчанию |
| `desired_state` | `running` / `stopped`; чего хочет администратор |
| `managed_by` | `registered` (обнаружен), `defined` (создан в UI), `builtin` (проекция узла) |
| `version`, `last_seen_at` | факт регистрации; у определения до запуска — `NULL` |

Размещение хранится отдельно:

| Таблица | Поля |
|---|---|
| `integration_instance_placement` | `app_id` (PK, FK → `integration_instance.app_id`, `ON DELETE CASCADE`), `deployment_node` (NOT NULL, индекс) |

Отсутствие строки означает «экземпляр не назначен ни одной машине» — состояние внешнего
(`registered`) экземпляра.

`app_id` — стабильная идентичность экземпляра: по нему работает Dapr, и он не меняется.
`display_name` — изменяемая пользовательская метка; дерево показывает её, а `app_id` — второй
строкой. Переименование никогда не меняет `app_id`.

Состояние в UI:

- `builtin` — «узел online/offline» по статусу `media_server_node`;
- `defined` + свежий heartbeat — «работает»;
- `defined` + `desired_state=running`, heartbeat нет — «ожидает запуска» (нужен `apply`);
- `defined` + `desired_state=stopped` — «остановлен»;
- `registered` — «внешний»: запущен deployment'ом вне определений; start/stop/правка в UI
  недоступны, конфигурация только для просмотра; чтобы управлять им, его усыновляют созданием с
  тем же `app_id`.

`apply` обязателен после создания, смены конфигурации или `desired_state`. UI пишет это в карточке
экземпляра и показывает команду для его машины. Никакого фонового «само запустится».

### Конфигурация экземпляра

В манифест добавляется необязательная секция:

```yaml
integration:
  id: bacnet
  api_version: 1
  title_key: integration.bacnet
  instance:
    config:
      - name: local_ip
        type: string
        required: false
      - name: poll_interval_seconds
        type: integer
        required: true
        default_value: '10'
        min: '1'
```

- Парсер/валидатор/канонический JSON расширяются; поля переиспользуют `ManifestField`
  (string / integer / boolean / enum, required, default, pattern, min/max).
- `ListIntegrations` отдаёт `instance_fields` и `title_key`; форма экземпляра строится из них.
- Значения хранятся в `integration_instance.config`; при отсутствии — defaults манифеста.
- Адаптер получает свою конфигурацию новым RPC `GetIntegrationInstanceConfig(app_id)`; VmsCfg
  проверяет, что `app_id` совпадает с вызывающим sidecar (как в `RegisterIntegration`).
- `VmsBacnet` переносит `BACNET_LOCAL_IP` и `BACNET_POLL_INTERVAL_SECONDS` в конфигурацию
  экземпляра. Env остаётся bootstrap'ом (`APP_ID`, порт, `DAPR_CFG_APP_ID`, `PUBSUB_NAME`); если
  определения нет (внешний запуск), env — явная конфигурация, без «тихих» значений по умолчанию.
  `local_ip` нужен до создания BACnet-клиента: конфигурация читается на старте, до `BacnetHost`.
- Смена конфигурации применяется при следующем `apply` (перезапуск). Живой reload не делаем.

### Камеры как проекция

- При старте VmsCfg после `EnsureBuiltinAsync` и при enroll/remove узла
  `IntegrationRegistry.SyncOnvifInstancesAsync` приводит `integration_instance` к
  `media_server_node`:
  `app_id = onvif_id`, `display_name = server_id`, строка размещения
  `deployment_node = server_id`, `managed_by = 'builtin'`, `desired_state = 'running'`,
  `version/last_seen_at = NULL`.
- Существующим камерам проставляется `device.instance_app_id = node.onvif_id` (идемпотентный
  backfill). После этого `CameraAssignmentAsync` находит экземпляр и назначает его штатно.
- Удаление узла уже запрещено при наличии камер; после проверки удаляется и builtin-экземпляр.
- Доступность builtin-экземпляра считает **web_srv**, а не VmsCfg: `deployment_node` из строки
  размещения → статус из `ListMediaServers`. Так универсальный реестр не читает видео-статусы.
- Когда `VmsOnvif` начнёт регистрироваться по SDK
  (`docs/future_plans/40-vmsonvif-device-contract.md`), его registration заменит проекцию:
  `managed_by = registered`, `last_seen_at` начнёт обновляться; `SyncOnvifInstancesAsync` не
  перезаписывает зарегистрированную строку.

## Этап 1 — реестр экземпляров и владение устройствами

Ветка `integration/instance-registry`, только `ta_vms`.

- [x] 1.1. Миграция `0006_integration_instance_lifecycle.sql` и EF-модель.
- [x] 1.2. `SyncOnvifInstancesAsync` + backfill камер; вызовы в `Program`, `EnrollNode`, `RemoveNode`.
- [x] 1.3. CRUD-реестр и `GetIntegrationInstanceConfig` в proto и VmsCfg.
- [x] 1.4. Хранилище и web-слой: фильтры, DTO, CRUD-эндпоинты, статус builtin из узла.
- [x] 1.5. Манифесты и SDK: `title_key`, `instance.config`, загрузка конфигурации адаптером.
- [x] 1.6. Тесты этапа 1.

### 1.1. Миграция `0006_integration_instance_lifecycle.sql`

- `ALTER TABLE integration_instance`:
  - `display_name text` (после backfill — `NOT NULL`; для старых строк `= app_id`);
  - `config jsonb NULL` + check `jsonb_typeof(config) = 'object'`;
  - `desired_state text NOT NULL DEFAULT 'running'` + check `IN ('running','stopped')`;
  - `managed_by text NOT NULL DEFAULT 'registered'` + check `IN ('registered','defined','builtin')`;
  - `version text NULL` (сейчас `NOT NULL` и check `<> ''`); `last_seen_at timestamptz NULL`
    (определение до запуска не имеет факта регистрации).
- `CREATE UNIQUE INDEX ux_integration_instance_app_id ON integration_instance (app_id)` — Dapr app id
  глобально один; пара `(integration_id, app_id)` этому не мешала. Миграция падает явно, если в
  существующих данных есть дубли. Индекс создаётся до FK из таблицы размещения.
- `CREATE TABLE integration_instance_placement`:
  `app_id text PRIMARY KEY REFERENCES integration_instance(app_id) ON DELETE CASCADE`,
  `deployment_node text NOT NULL`, check на формат узла; индекс по `deployment_node` — выборка
  определений для машины при `apply`.
- EF: `DbIntegrationInstance` и `DbIntegrationInstancePlacement` с маппингами;
  `LastSeenAt`/`Version` — nullable.

### 1.2. Синхронизация onvif-экземпляров и backfill камер

- `IntegrationRegistry.SyncOnvifInstancesAsync` (upsert по `(integration_id, app_id)`): вставляет
  builtin-строки из `media_server_node`, обновляет `display_name` и строку размещения, не трогает
  строку, которая уже `registered`; удаляет builtin-строки без узла, у которых нет устройств.
- Вызовы: `Program.cs` после `EnsureBuiltinAsync`; `CfgServiceImpl.EnrollNode` после вставки узла;
  `CfgServiceImpl.RemoveNode` после проверки камер.
- Backfill в том же методе:
  `UPDATE device d SET instance_app_id = n.onvif_id FROM camera_setup c JOIN media_server_node n
   ON n.server_id = c.server_id WHERE d.id = c.camera_id AND d.kind = 'camera'
   AND d.instance_app_id IS NULL`.
- Проверить порядок: `EnsureBuiltinAsync` выполняется после миграций и до первого запроса; seed
  узлов идёт внутри миграции, поэтому проекция — отдельный startup-шаг после `EnsureBuiltinAsync`,
  а не часть SQL seed.

### 1.3. Реестр: CRUD и правила

Новые RPC в `proto/vms_cfg.proto` (без `reserved`):

- `CreateIntegrationInstance(integration_id, app_id, display_name, placement_node, config_json)`
  — интеграция существует; `builtin`-интеграции (камера) создавать нельзя; `app_id` по шаблону и
  глобально свободен; `placement_node`, если задан, — идентификатор известного узла из
  `ListNodes` (читается только id, без видео-колонок и статусов); конфигурация валидна по
  манифесту; `managed_by='defined'`, `desired_state='running'`. Экземпляр и строка размещения
  пишутся одной транзакцией. Если строка `(integration, app_id)` уже есть как `registered`, вызов
  **усыновляет** её: `managed_by='defined'`, заполняет имя/конфиг и строку размещения, не трогая
  `version`/`last_seen_at`.
- `UpdateIntegrationInstance` — имя, размещение (строка `integration_instance_placement`),
  конфигурация; `app_id` неизменяем; только для `defined`, `builtin`/`registered` — отказ (чтобы
  управлять внешним экземпляром, его усыновляют через `Create` с тем же `app_id`). Пустой
  `placement_node` удаляет строку размещения.
- `SetIntegrationInstanceDesiredState` — только `defined`; `builtin`/`registered` — отказ.
- `DeleteIntegrationInstance` — только `defined`; отказ, если есть устройства
  (`SELECT 1 FROM device WHERE integration=$1 AND instance_app_id=$2`). Удаление требует
  `desired_state='stopped'`. Отсутствие свежего heartbeat **не** считается доказательством
  остановки: `last_seen_at` может быть старым, а процесс — работать, если deployment давно не
  выполнял `apply`. Свежий heartbeat, наоборот, доказывает, что процесс жив, и тогда отказ. Если
  процесс всё же работает после удаления, его следующая регистрация воссоздаст строку как
  `registered` — это видно в дереве, а не теряется молча. Удаление — это удаление определения, а
  не гарантия остановки процесса. FK `device_instance_fk ON DELETE SET
  NULL` остаётся страховкой, но API не должен до него доводить.
- `GetIntegrationInstanceConfig(app_id)` — для адаптера; `app_id` сверяется с вызывающим sidecar
  по `dapr-caller-app-id` из метаданных, а не со значением из тела запроса;
  возвращает конфигурацию с применёнными defaults; `NotFound`, если строки нет.
- `ListIntegrationInstances` расширяется полями:
  `display_name`, `placement_node` (из строки размещения; пусто, если строки нет),
  `desired_state`, `managed_by`, `config_json`; `last_seen_at` — отсутствует, если `NULL`.
- `IntegrationSummary`: `title_key`, `repeated DeviceFieldDescriptor instance_fields`.
- `DeviceSummary`: `string instance_app_id = 10`.
- `ListDevicesRequest`: `bool unassigned_instance = 10`.
- `ListIntegrationInstancesRequest`: оставить обязательный `integration_id`; дерево делает по
  одному вызову на группу (экземпляров мало), пустой id не нужен.

### 1.4. Хранилище и web-слой

- `IntegrationRegistry.RegisterAsync`: при вставке строки заполнять `display_name = app_id`,
  `managed_by = 'registered'`; `ON CONFLICT` обновляет только `version`/`last_seen_at` и не затирает
  пользовательские поля. `last_seen_at`/`version` теперь nullable — поправить чтение/сравнение.
- `DeviceRegistryStorage`: фильтр `unassigned_instance` → `AND instance_app_id IS NULL`;
  `instance_app_id` уже фильтруется. `ToSummary` заполняет `InstanceAppId` из строки.
- `DeviceLifecycle`: `ToSummary`/detail — `InstanceAppId`; создание/обновление уже принимают
  `instance_app_id`. Соответствие `device.integration` интеграции экземпляра обеспечивает составной
  FK `(integration, instance_app_id)` — отдельная проверка не нужна. Камера после проекции
  получает его через `CameraAssignmentAsync`.
- `DevicesController`: принять `instanceAppId` и `unassignedInstance` из query и передать в
  `ListDevicesRequest`; `DeviceDto`/`DeviceDetailDto` — `InstanceAppId`.
- `IntegrationsController`: CRUD-эндпоинты (admin-only), `titleKey`/`instanceFields`, слияние
  `available` для builtin-экземпляров со статусом media server.
- `IntegrationHealthProbe`: builtin-интеграция не опрашивается; для onvif-экземпляров
  статус берётся из узла (web-слой), а не из heartbeat.

### 1.5. Манифесты и SDK

- `VmsIntegration.Manifest`: `ManifestIntegration.TitleKey`, `ManifestIntegration.Instance`
  (`List<ManifestField> Config`); валидатор проверяет имена/типы/лимиты; канонический JSON и тесты
  обновляются. `ManifestLimits` — лимит полей экземпляра.
- Builtin-манифест камеры (`VmsCfg.Integrations.camera.manifest.json`): `title_key:
  integration.onvif`, пустая instance-конфигурация.
- `VmsBacnet/manifest.yml`: `title_key: integration.bacnet`; `instance.config` с `local_ip`,
  `poll_interval_seconds`; шаблон `dotnet/templates/ta-vms-integration` — пример instance-конфигурации.
- SDK (`VmsIntegration.Contracts`): загрузка instance-конфигурации до старта воркеров; отдавать её
  хосту через `VmsIntegrationOptions`/сервис. `VmsBacnet` использует её для poll interval и
  `bacnetLocalIp`; при отсутствии определения — явные env-значения (комментарий в Program).
- `IntegrationDeviceSource` уже фильтрует по `InstanceAppId` — не меняется.

### 1.6. Тесты этапа 1

- Миграция на БД с камерами: builtin-экземпляры созданы, `device.instance_app_id = onvif_id`.
- Enroll/remove узла: проекция добавляет/удаляет builtin-экземпляр; удаление узла с камерой
  по-прежнему отказ.
- CRUD: builtin запрещён; дубль `app_id` между интеграциями отклонён; невалидный конфиг отклонён;
  удаление с устройствами и удаление при `desired_state=running` отклонены; удаление при `stopped`
  разрешено независимо от возраста `last_seen_at`; живой процесс после удаления воссоздаёт строку
  как `registered`; `desired_state` только `defined`; `Update`/`SetDesiredState` для `registered`
  отклонены; `Create` с тем же `app_id` усыновляет строку, сохраняя `version`/`last_seen_at`.
- Список устройств: `instanceAppId`, `unassignedInstance`; `DeviceSummary.instance_app_id`.
- Ассайнмент: камера получает `onvif_id`; устройство под определением (ещё не запущенным)
  принимается; 0/1/много экземпляров для generic — прежняя политика сохраняется.
- `GetIntegrationInstanceConfig`: чужой `app_id` — `PermissionDenied`; defaults; `NotFound`.
- Web: DTO-поля, фильтры, admin-only; обновить тест, который запрещал `InstanceAppId` в DTO
  (решение D4 пересмотрено).

## Этап 2 — дерево «Устройства» и единая карточка камеры

Ветка `ui/devices-instance-tree`, `ta_vms` frontend (+ web-фильтры из этапа 1).

- [x] 2.1. Данные дерева.
- [x] 2.2. `DevicesAdminPanel.tsx`.
- [x] 2.3. Выбор, фильтры, DirtyGuard.
- [x] 2.4. Карточка камеры и потоки.
- [x] 2.5. Навигация, deep links, i18n.
- [x] 2.6. Тесты этапа 2.

### 2.1. Данные дерева

- `useDeviceInstances()`: `listIntegrations()` (группы, `titleKey`, `instanceFields`, `builtin`,
  kinds) + `listIntegrationInstances(id)` на группу; отдельно `listMediaServers()` только для
  статуса builtin-экземпляров, не для структуры.
- Группы: все интеграции; для интеграции без манифеста — «Другие устройства» (по строкам
  устройств, если такие появятся). «Не назначено» — отдельный корень.
- Экземпляры сортируются по `display_name`; вторичная строка — `app_id` и статус.
- Дерево не раскрывает все экземпляры сразу: выбранная группа показывает экземпляры, выбранный
  экземпляр — его устройства (постранично). «Все устройства» — глобальный поиск.

### 2.2. `DevicesAdminPanel.tsx`

- Состояние: `selectedGroup` (`integration` | `unassigned` | `all`), `selectedInstance`
  (`integration + app_id`), `selectedDeviceId`.
- Запрос:
  - экземпляр → `instanceAppId`;
  - группа → `integration` (все экземпляры группы);
  - «Все устройства» → без фильтра;
  - «Не назначено» → `unassignedInstance=true`.
- Левая колонка: «Все устройства», группы интеграций, под выбранной группой — экземпляры, под
  выбранным экземпляром — устройства; «Не назначено».
- Выбор экземпляра без устройства показывает в правой панели `InstanceDetail`: статус,
  размещение, конфигурация, start/stop, удаление, подсказка `apply`.
- Строка устройства: `вид · экземпляр` (display name; `app_id` — вторично).
- «+» на группе → диалог создания экземпляра (имя, `app_id` с предложением
  `<integration>`/`<integration>-N`, размещение из существующего `GET /api/deployment/nodes`
  (`deploymentSlice`), поля из `instanceFields`). Для `builtin` (Камеры) кнопка ведёт в
  Deployment — узлы создаются там.
- «+» на экземпляре → виды этой интеграции из манифеста:
  - `camera` → `CameraSetupPanel`; `serverId` — видеосервер, у которого `onvif_id` совпадает с
    `app_id` экземпляра (`listMediaServers()`), а не `placement_node` напрямую: это разные
    сущности, и совпадение строк — не гарантия;
  - остальные → `GenericDeviceForm` с фиксированным `instanceAppId`; выбор экземпляра в форме
    убирается (он уже выбран в дереве).
  - Виды определяются манифестом; камера не предлагается под BACnet и наоборот.
- ONVIF-радар — в `listActions`, `defaultServerId` — тот же видеосервер, найденный по
  `onvif_id == app_id` выбранного экземпляра камер.
- Deep link `/admin/devices?camera=id`: получить устройство, найти `instanceAppId`, выбрать группу
  и экземпляр, очистить фильтры, слить строку в список и выбрать. Для builtin — узел.
- После создания: `putDevice` в текущий список; выбрать созданное устройство.

### 2.3. Выбор, фильтры, DirtyGuard

- `selectionVersion` (ref) инкрементируется при выборе устройства/экземпляра/группы.
- `switchTo(target)` запоминает версию до `applyIfDirty()` и применяет `target` только если версия
  не изменилась. Это закрывает гонку: созданная/сохранённая камера выбирается, а отложенное
  переключение её не затирает.
- Смена группы/экземпляра/поиска сбрасывает выбранное устройство (после dirty-guard). Deep link —
  исключение: сначала согласуются группа/экземпляр/фильтры, затем выбор.
- Смена экземпляра не переиспользует форму другого вида: `key` на редакторе по
  `kind + id/instance`.

### 2.4. Карточка камеры и потоки

- `CameraSetupPanel`: новая вкладка `streams` (последняя) только для существующей камеры.
  В создании `serverId` обязателен; dirty-guard считает форму готовой при `name.trim() && serverId`.
- `StreamForm` выносится из `StreamSetupPanel`: только поля и lookup'ы (ONVIF-профили, RTSP URL,
  профиль записи, путь, WebRTC-превью); **не** регистрирует `useDirtyGuard`, отдаёт `getDraft` и
  `onDirtyChange` родителю.
- `CameraStreamsSection` владеет списком, диалогом, сохранением (проверка дубля имени, сборка
  `CameraStreamDto`, `addCamera({...camera, streams})`, `fetchCameraState`), удалением
  (подтверждение; последний поток — `streams: [], path: ''`) и ошибками.
- Закрытие диалога с несохранёнными изменениями подтверждается; dirty-guard карточки не
  затрагивается. Проверить `StoragePathBrowserDialog` поверх диалога потоков (портал/z-index).
- `StreamSetupPanel.tsx` удаляется после переноса; `CameraControlPanel.tsx` и
  `ServerCameraSetupPanel.tsx` — вместе с разделом.

### 2.5. Навигация, deep links, i18n

- `navGroups.ts`: убрать leaf `cameras`; «Устройства», «ONVIF», «MediaMTX» остаются.
- `AdminView.tsx`: маршрут `cameras` → `<Navigate to="/admin/devices" replace>` с сохранением
  query; `CameraControlPanel` не рендерится.
- `PlacementPanels.tsx`: `/admin/cameras?camera=...` → `/admin/devices?camera=...`.
- 5 локалей: `nav.cameras` удалить; добавить `integration.onvif`/`integration.bacnet` (или ключи из
  манифестов), `devices.tree.*`, `devices.instance.*` (статусы, apply, размещение, удаление),
  `cameras.tabStreams`, `cameras.serverRequired`; `cameraControl.*` для `OnvifDiscoveryDialog`
  сохранить.
- `navGroups.test.ts`: убрать `cameras` из ожидаемых слагов и assertion о родителе.

### 2.6. Тесты этапа 2

- Frontend: построение запроса (`instanceAppId`/`integration`/`unassignedInstance`), сброс выбора,
  `selectionVersion` (юнит на хук/панель, где возможно), deep link, `StreamForm` draft.
- `tsc`/`npm run build`; `npm test`.
- `tests/demo/gui/build_world.cjs`: камера создаётся в `/admin/devices` под экземпляром `vms`;
  потоки — во вкладке; удаление — через «Устройства»; при зарегистрированном `bacnet` в дереве
  есть группа BACnet и экземпляр.
- `tests/demo/gui/README.md` — обновить матрицу.
- `docs/maps/devices.md` — новое дерево, экземпляры, проекция камер, `apply`; зафиксировать
  пересмотр D4.

## Этап 3 — применение экземпляров средствами deployment

Ветка `integration/instance-deployment`; меняются `ta_install` и небольшие места `ta_vms`
(документация, dev-скрипт).

- [x] 3.1. Чтение определений и правила допуска.
- [x] 3.2. Linux: `scripts/instances.sh`, `distributed.sh instances`.
- [x] 3.3. Windows: `TaVmsHost instances apply`, реестр адаптеров, токены.
- [x] 3.4. Dev: `scripts/dev-instances.py`, `dev-up.sh --instances`.
- [x] 3.5a. Тесты рендера, слияния compose и `TaVmsHost`.
- [x] 3.5b. Живой E2E на поднятом стеке (два экземпляра, heartbeat, stop/delete) — выполнен
  2026-12-13 на `scripts/dev-up.sh`: два определения `test` на `vms`, до `apply` — «ожидает
  запуска», после — heartbeat, `version 0.1.0`, `available=true`; устройство под каждым
  экземпляром видно только в своём экземпляре; `stopped` + `apply` останавливает процесс, через
  TTL heartbeat экземпляр становится недоступным; удаление отказано при `running` и при
  устройствах, после остановки и TTL — успешно. Найден и исправлен дефект dev-скрипта: он брал
  `KEYCLOAK_URL` только из `.env` (пуст в dev), тогда как запущенный `dev_stack.py` включает
  Keycloak из `.vscode/launch.json`; теперь скрипт пробует анонимный вызов и при 401 берёт
  настройки из launch-конфигурации web, затем из окружения.

Реализовано так: реестр адаптеров — `ta_install/init_files/instances/adapters.json` (образ, exe,
протокол, переменная порта); токен для sidecar экземпляра выпускает VmsCfg по новому RPC
`IssueAppToken`, который deployment просит через локальный web (admin-эндпоинт
`POST /api/deployment/app-token`) — это заменяет «включить app id в пакет узла». На Windows v1
перезапускает службу после `apply` (флаг `--no-restart` только пишет файл). Правило `bacnet`
считает определения `desired_state=running`; фиксированный сервис `vmsbacnet` установки —
отдельная тема, см. `docs/future_plans/36-fire-panel-discovery-reset-nesting.md`.

### 3.1. Чтение определений

- Источник — существующий admin API web_srv (`/api/integrations`, `/api/integrations/{id}/instances`)
  с Keycloak-токеном; в standalone без Keycloak admin-действия открыты. Прямое чтение БД не
  вводим: VmsCfg остаётся единственным писателем.
- Выбираются `managed_by='defined'` и строки `integration_instance_placement`, у которых
  `deployment_node` совпадает с машиной: `core`/`standalone` → `vms`; узел → `vms-<name>`.
  `desired_state` решает, запускать или нет.
- Если строки размещения нет — определение не применяется ни на одной машине; UI требует
  размещение при создании.
- `apply` проверяет правило интеграции: для `bacnet` на одном `deployment_node` допускается один
  экземпляр. Нарушение — отказ с указанием обоих `app_id`; ни один из них не запускается молча.
- Все проверки (правило `bacnet`, токены, свободные порты) выполняются до изменения процессов:
  отказ не оставляет частично применённое состояние.

### 3.2. Linux (ta_install)

- `scripts/instances.sh apply`:
  - получает определения для этой машины;
  - рендерит `data/instances/docker-compose.instances.yml`: на каждый экземпляр — сервис адаптера
    (`treealarm/<adapter>:latest`) и его daprd, по образцу `docker-compose.yml` (`APP_ID`,
    `app-port`, Dapr-порты, `DAPR_CFG_APP_ID`, `PUBSUB_NAME`, профиль машины);
  - порты выделяются детерминированно из диапазона и фиксируются в
    `data/instances/ports.json`, чтобы `apply` не менял их без нужды;
  - `docker compose -f docker-compose.yml -f data/instances/docker-compose.instances.yml
    --project-name <проект установки> up -d --remove-orphans` запускает новые и останавливает
    удалённые; генерируемый файл только дополняет базовый, и оба входят в один проект, поэтому
    `--remove-orphans` не трогает сервисы установки. `desired_state=stopped` исключает сервис и
    останавливает его.
- `scripts/distributed.sh instances apply|status` — обёртка.
- Образы всех интеграций уже собираются/публикуются; для установки на узел достаточно образа.

### 3.3. Windows (ta_install)

- `TaVmsHost instances apply`:
  - читает определения для этой машины;
  - пишет `data/instances/services.instances.json` (app id, exe, порты, env) и перезапускает
    затронутые процессы; `TaVmsHost run` объединяет его с `services.json` при старте.
  - В v1 допускается перезапуск хоста после `apply`, если динамическое добавление в Supervisor
    окажется слишком большим; это фиксируется в README.
- В установочный пакет добавляются exe всех интеграций (сейчас — только фиксированный набор),
  иначе размещение на узле невозможно.
- Правило интеграции действует и здесь: **один экземпляр `bacnet` на машину** (см. 3.1). На
  Windows оно строже по причине, а не по смыслу: процессы делят сеть хоста, поэтому фиксированный
  UDP-порт 47809 действительно конфликтует, тогда как на Linux контейнеры могли бы изолировать
  сеть. `apply` применяет одно правило на всех платформах; записывается в README и в
  `docs/future_plans/36-fire-panel-discovery-reset-nesting.md`.
- Sentry-токены на новые app id: VmsCfg уже минтит токены для node package; для определений
  добавить выпуск токена по запросу apply (или включить app id в пакет узла). Без токена sidecar
  не поднимется в distributed-режиме.

### 3.4. Dev

- `scripts/dev_stack.py` (или отдельный `scripts/dev-instances.py`) в режиме `instances`:
  читает определения локального web, запускает `dotnet <Adapter>.dll` + `daprd` с теми же env.
  Нужен для GUI/E2E-проверки «создал экземпляр → apply → работает».
- `scripts/dev-up.sh` — флаг `--instances`.

### 3.5. Тесты этапа 3

- Рендер compose: определение → сервис + sidecar, стабильные порты, stopped/removed.
- Compose с базовым и сгенерированным файлами: после `apply` сервисы установки остаются
  работающими; `--remove-orphans` удаляет только то, что было в предыдущем `apply`.
- TaVmsHost: `instances apply` добавляет/убирает процессы, app id/порты/токены.
- Отказ правила `bacnet` не меняет уже запущенные процессы.
- E2E: два экземпляра `VmsTestSensor` (или `bacnet` на Linux) на разных app id; устройство под
  каждым; heartbeat и статус; удаление после остановки.
- Правило `bacnet`: второй экземпляр на той же машине отклоняется `apply` на любой платформе;
  на разных машинах — принимается.

## Проверка целиком

1. `dotnet test dotnet/web_srv.Tests`; `dotnet test dotnet/VmsCfg.Tests` с `VMS_CFG_TEST_DSN`.
2. `cd dotnet/web_srv.client && npm test && npm run build`.
3. Живой прогон (`scripts/dev-up.sh` + VmsBacnet/VmsTestSensor):
   - в дереве группы «Камеры» и «BACnet»; под «Камеры» — узлы, под ними камеры;
   - камера создаётся под конкретным узлом и попадает в свой экземпляр;
   - создание экземпляра BACnet в UI → «ожидает запуска» → `instances apply` → «работает»;
   - второй BACnet на ту же машину → `apply` отказывает и печатает оба `app_id`; на другую машину
     → запускается;
   - создание панели под этим экземпляром; панель не видна под другим экземпляром;
   - stop → apply → «остановлен»; удаление без устройств; удаление с устройствами отклонено;
   - смена конфигурации экземпляра применяется после apply/перезапуска;
   - при недоступном адаптере экземпляр остаётся в дереве, устройства видны, создание разрешено.
4. Deep links: `/admin/cameras?camera=<id>` редиректится и выбирает камеру в её экземпляре.
5. Вкладка «Потоки»: добавить/изменить/удалить поток, превью, профили, последний поток.
6. GUI parity по `tests/demo/gui/README.md` с обновлённым `build_world.cjs`.
7. В навигации нет «Камер»; «ONVIF» и «MediaMTX» на месте.

### Результат проверки (2026-12-13, `integration/instances-stage2-3`)

1. ✅ `web_srv.Tests` — 68/68; `VmsCfg.Tests` с `VMS_CFG_TEST_DSN` (`ta_cfg_test`) — 187/187.
2. ✅ `npm test` — 402/402 (48 файлов); `npm run build` — чисто. Повторено после правки
   `NodeSettingsCard` ниже.
3. ✅ Живой прогон `scripts/dev-up.sh` + `scripts/dev-up.sh --instances` (VmsBacnet, dev-стенд
   `vms`):
   - «Камеры» → `vms`/`vms-2`, под `vms` — камеры; «BACnet» → `vmsbacnet` (`External`);
   - камера, созданная под `vms`, получила `device.instance_app_id = vmsonvif` и
     `camera_setup.server_id = vms`;
   - `bacnet1` создан в UI → «Waiting for apply» → после `apply` — Running, heartbeat, `0.1.0`;
   - `ta_install/scripts/instances.sh render` с двумя `bacnet` на одном узле отказал и назвал оба
     `app_id`; на разных узлах — принял (запуск на второй машине здесь не проверялся);
   - `panel-1` под `bacnet1`; под `vmsbacnet` не виден;
   - `stop` → `apply` → Stopped; `bacnet2` без устройств удалён после TTL; `bacnet1` с `panel-1`
     отклонён (`409 still owns devices`);
   - `poll_interval_seconds` 10 → 20 применился после `apply`: интервал опроса в логе сменился
     с ~15 s на ~25 s;
   - при убитом адаптере экземпляр остался в дереве («Waiting for apply»), устройства видны,
     `panel-2` создан, пока адаптер не отвечал.
4. ✅ `/admin/cameras?camera=<id>` редиректит в `/admin/devices` и выбирает камеру в её экземпляре.
5. ✅ «Потоки»: добавление, изменение (токен профиля), удаление последнего потока (`path` очищен),
   превью, список ONVIF-профилей камеры.
6. ✅ GUI parity: `parity_inventory.py compare` — parity покрывает все 44 дескриптора демо;
   `check_parity.py` — 25/25; `functional_smoke.py` — 7/7.
7. ✅ В навигации нет «Камер»; «ONVIF configuration» и «Media Routers» на месте.

Дополнительно прогнаны тесты сведённого этапа 3: `scripts/tests/instances-render-test.sh` — 20/20,
`windows/TaVmsHost.Tests` — 77/77.

Найдено и исправлено при проверке:

- `NodeSettingsCard` показывал карточку охраны по старому `kind === 'camera'`, тогда как объект
  управления теперь отдаёт `kind: 'device'` и `sourceKind: 'camera'`; карточка не появлялась ни в
  Admin → Nodes, ни на карте. Теперь решение принимается по `capabilities.armingModes`.
- `tests/demo/gui/parity_inventory.py`, `check_parity.py` и `functional_smoke.py` ссылались на
  удалённые `camera_placement`/`cameraId`; заменены на `device_placement`/`camera_geometry` и
  `deviceId`.
- `build_world.cjs` проверял группу BACnet по счётчику до загрузки списка интеграций — гонка;
  теперь ждёт строку.

Исправлено после проверки: внешний (`registered`) экземпляр читал пустую строку определения вместо
env после первой регистрации, из-за чего фиксированный `vmsbacnet` на машине с несколькими
интерфейсами не переживал перезапуск. `GetInstanceConfigAsync` теперь отвечает `NotFound` для
`managed_by != 'defined'` (ветка `integration/instance-external-config`, слита в `master`), на
dev-стенде проверено, что `BACNET_LOCAL_IP` снова применяется. Осталась проверка на Windows —
[43-external-instance-config.md](../future_plans/43-external-instance-config.md).

## Риски и ограничения

- **Запуск не из UI.** `start` — это `desired_state` + `apply` на машине. Это осознанная граница;
  one-click позже отдельным агентом, модель не меняется.
- **Камеры не регистрируются по SDK.** Их экземпляры — проекция узлов; доступность из статуса
  узла. После future plan 40 проекция уступит registration.
- **`bacnet` — один экземпляр на машину.** Это правило `apply` для конкретной интеграции, не
  модели: реестр и API принимают любое число экземпляров с разными `app_id`, в том числе одного
  типа на разных машинах. Причина — один локальный BACnet/IP-контекст и фиксированный UDP 47809;
  на Windows он конфликтует в общей сети хоста. Снимается настраиваемым портом адаптера.
- **Конфигурация экземпляра без живого reload** — применяется при следующем apply.
- **Версия применённой конфигурации не хранится.** UI видит работающий процесс, но не отличает
  сохранённое определение от применённого: после правки конфигурации нужен `apply`, и это
  показывается подсказкой. Отдельные `config_version`/`applied_config_version` — когда появится
  реальная потребность, не сейчас.
- **Секреты в instance config не поддерживаются** (тип `secret` в манифесте пока без семантики);
  секреты остаются в env/deployment.
- **Масштаб**: дерево не грузит устройства всех экземпляров; выбранный экземпляр/группа —
  постранично. Экземпляров немного, они загружаются на группу.
- **Не входит**: универсальный discovery (Who-Is) и другие capability-мастера; per-machine агент
  для запуска в один клик; VmsOnvif по SDK. Ссылки: `docs/future_plans/36-...`,
  `docs/future_plans/40-...`, `docs/future_plans/42-integration-instance-agent.md` (создать, если
  этап 3 закрывается без агента).
