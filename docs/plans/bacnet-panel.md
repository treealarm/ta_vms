# Пожарная панель BACnet: от среза к управляемому устройству

> Ветка `bacnet-panel-management` от `fire-panel-snapshot-ordering` (`18f3b13f`): она содержит фикс
> порядка снимков, ещё не слитый в `master`. Если к началу работы фикс будет слит, ветку резать от
> `master`.
>
> Источник — [13-fire-alarm-integration.md](../future_plans/legacy/13-fire-alarm-integration.md)
> («Первый эксперимент» и «Стенд»), §4 [11-devices.md](../future_plans/legacy/11-devices.md) и ревью
> UX от 2026-12-08.
>
> **Цель.** Панель проходит полный жизненный цикл: конфигурация → канонический узел → зоны как
> части → состояния и события → права → тревоги → точка на карте через `geo_objects` → потеря и
> возврат связи → удаление вместе с частями. Панель остаётся источником истины по пожарной логике;
> VMS наблюдает и отображает, но не становится путём оповещения. Универсальный Device Layer,
> `device_class` и общий `RemoveDeviceAsync` не вводятся.
>
> **Две части одного плана.** Часть I — технический срез, проверенный 2026-12-08 на стенде: он
> доказал, что общий путь устройства пригоден. Часть II — превращение панели в управляемое
> устройство: конфигурация в GUI, узел из конфигурации, общая палитра карты. Срез остаётся
> завершённым; часть II начинается с M8.

## Статус

### Часть I. Технический срез — сделано (2026-12-08)

- ☑ **M0. Стенд и спайк.** C# `BACnet` 4.0.0 читает панель через `RoutedSource=(100,01)`;
  `Present_Value` — `quiet=0`, `preAlarm=1`, `alarm=2`, `fault=3`; `LifeSafetyOperation` reset
  снимает защёлку (сначала точка, затем зона); `dcc disable` глушит BACnet, оставляя HTTP.
  Драйвер `state/read/set/reset/dcc` работает. Подтверждён только SME BACnetSim v0.8.1: настоящая
  панель, другой вендор, COV и BACnet alarm/event не проверялись.
- ☑ **M1. Пожарный словарь, состояния, тревоги.** `source='fire'`, четыре строки словаря,
  `FireStateTranslator`, `FireAlarmService`, `NormalFireAsync`; возврат — `returned`, не `closed`.
- ☑ **M2. Общий путь устройства, вид узла, права.** `EnsureDeviceAsync` (панель в корне + зоны),
  `NodeKind.Device`/`Part`, `TreeRules`, гейты подписчика, права через географические реплики с OR
  и согласование с `GetEffectiveAsync`.
- ☑ **M3. Снимок, доступность, зеркалирование, контекст.** `ApplyPanelAsync`,
  `FIRE_PANEL_OFFLINE`, `present`/fault, fire-состояния и тревоги, зеркалирование `alarm_states` на
  гео-реплики и пересчёт при записи фигуры, `ContextScopeQuery`, `source_kind`/`device_id` в
  метаданных. Postgres-тесты: две реплики в разных пространствах, точка после тревоги, диаграммная
  реплика без строки, предтревога/неисправность не агрегируются, каскад удаления.
- ☑ **M4. Сервис `VmsBacnet`.** Читает зоны через маршрутизатор симулятора, публикует снимок через
  Dapr, VmsMap заводит корневую панель и зоны с `CONNECTED`/`NORM`. Обвязка: dev compose + sidecar,
  `.env`, `dapr.yaml`, launch/tasks, solution, CI, `../ta_install`.
- ☑ **M5. Стенд.** `provision`, `alarm`, `prealarm`, `fault`, `point`, `rights`, `outage`, `delete`
  и сквозной `all` — зелёные.
- ☑ **M6. Карта и GUI среза.** Поиск в `MapsSidebar` находит корневую панель, перетаскивание
  создаёт реплику с точкой (`geo_objects`), пространство видит тревогу, инспектор показывает
  `FirePanel-1 rep1 · Device`; `nodeKind='device'` во всех пяти локалях; камерные панели не менялись.
- ☑ **M7. Документы, ревью, `legacy/`.** 11 §4, `maps/devices.md`, `maps/states-and-alarms.md`
  обновлены; 13 перенесён в `future_plans/legacy/`. Ревью «камера vs панель»: камерные ветки
  `EnsureAsync`, `RightsService`, `NodeKindLookup`, `DeviceEventSubscriber`, `AlarmStore` поведения
  не изменили.
- ☑ **Второе ревью (2026-12-08).** `GetVisibleNodesAsync` получил якоря панели на её гео-реплики;
  `ContextScopeQuery.ResolveAsync` требует `geo_objects` так же, как SQL-ветка; publisher сообщает
  о потерянном снимке через `itemDropped`; пустой `objectList`/`Present_Value` — неудачный проход;
  адрес панели резолвит имя хоста и берёт порт из конфигурации. Дополнительно: снимки упорядочены
  по курсору панели, а не только по зонам. `VmsMap.Tests` — 732 зелёных на Postgres,
  `VmsBacnet.Tests` — 21, стенд `all` зелёный.

### Часть II. Управляемое устройство — план

- ☐ **M8. VmsCfg:** таблица, хранение, RPC, событие.
- ☐ **M9. web_srv и Admin → Fire panels.**
- ☐ **M10. VmsBacnet:** конфигурация из VmsCfg, без файла и рестарта.
- ☐ **M11. VmsMap:** конфигурация создаёт канонический узел.
- ☐ **M12. Watchdog свежести и три состояния связи.**
- ☐ **M13. Карта:** единый список устройств в палитре.
- ☐ **M14. Стенд, установка, документы, ревью.**

## Решения

| Вопрос | Решение |
|---|---|
| Адаптер | отдельный сервис `VmsBacnet` по образцу `VmsOnvif`; с M10 без БД и без файла конфигурации |
| `source_kind` | `bacnet` — пространство идентификаторов; `fire_panel` — предметный класс |
| `device_class` | не вводится |
| Идентичность | UUIDv5 от `bacnet\|{network_key}\|{device_instance}`, вычисляется и хранится в VmsCfg (M8) |
| Первичный ключ | `bacnet_panel.id` = `source_id` канонического узла |
| Уникальность | `(network_key, device_instance)`; `network_key` сам по себе **не** уникален |
| Изменяемость | `network_key` и `device_instance` неизменяемы после создания; имя, DNET, DADR, host, port, enabled редактируются |
| Хранение конфигурации | специализированная таблица `bacnet_panel` в БД **VmsCfg**; не общая таблица устройств |
| API | gRPC VmsCfg (`List/Upsert/RemoveBacnetPanel`) + REST web_srv |
| Событие конфигурации | `bacnet-config-changed` + версионный ключ `bacnet-config-version` |
| Дерево | канонический узел панели — корень (`parent_id = null`); зоны — его дети |
| Зоны | части: `part_kind='zone'`, `part_token` = instance `lsz` |
| Пожарные состояния | `FIRE_ALARM`, `FIRE_PREALARM`, `FIRE_FAULT`, `FIRE_PANEL_OFFLINE`, с M12 `FIRE_PANEL_UNKNOWN` |
| Состояния связи | `FIRE_PANEL_UNKNOWN` (конфигурация есть, данных нет) / `CONNECTED` / `FIRE_PANEL_OFFLINE` (нет ответа или нет свежих снимков) |
| Агрегация в пространство | только `FIRE_ALARM` (`alarm=true`); остальные красят зону/панель, но не агрегируются |
| Источник тревоги | `alarms.source='fire'`; серьёзность — отдельно от флага агрегации |
| Потеря связи | `FIRE_PANEL_OFFLINE` (`alarm=false`), не `DISCONNECTED` |
| Права | все **географические** реплики панели с `geo_objects`; доступ по любой (OR) |
| Зеркалирование тревог | `alarm_states` панели — на все её географические реплики |
| Удаление | удаление конфигурации и административный `DeleteObjects` — оба через `RemoveSubtreeAsync`, с проверкой каскада |
| `device-removed` | не вводится |
| Событийный путь | периодический опрос `Present_Value`; COV для `lsp`/`lsz` симулятор отклоняет |
| Страница настройки | Admin → Fire panels, рядом с Admin → Cameras |
| Общее дерево | существующий Admin → Nodes, без изменений |
| Размещение | карта, вкладка Devices: **один** список устройств — камеры и панели — с одним действием размещения |
| Универсальная модель устройств | `device_class`, Device Layer и `device_placement` не вводятся; карта остаётся тип-нейтральной (`objects`, `geo_objects`, состояния, права) |
| Канонический узел и реплики | модель `device_node` + `geo_objects` не меняется |

Почему конфигурация в VmsCfg, а не в VmsBacnet: правило проекта — VmsCfg единственный источник
конфигурации (камеры, хранилища, MediaMTX, профили). Конфигурация панели — такая же аппаратная
настройка, как адрес камеры, и должна переживать контейнер адаптера, попадать в бэкап установки и
иметь GUI-путь. Таблица при этом специализированная: никакой общей таблицы устройств и никакой
универсальной модели не появляется.

### Терминология: `fire_panel` → `bacnet`

`source_kind` — происхождение/пространство идентификаторов (`camera`, `bacnet`); `source_id` —
идентификатор в этом пространстве; `part_kind` — тип логической части (`zone`, позже `loop`);
`device_class` — предметный тип (`fire_panel`), в схему не вводится. Решение зафиксировано в M0.

### Границы пожарной семантики

- `FIRE_FAULT` — сообщение панели о неисправности зоны; он **не подменяет** существующий
  `source='fault'` (часть пропала из манифеста/не отчитывается). Оба могут быть открыты на одном
  узле.
- `FIRE_ALARM` — единственное пожарное состояние с `alarm=true`: только настоящий пожар
  агрегируется в `children_alarms` и красит пространство. `FIRE_PREALARM` и `FIRE_FAULT` —
  собственная индикация зоны, без агрегации: существующая агрегация бинарная и не различает
  warning/critical. Отдельная агрегация предупреждений — будущая работа.
- `FIRE_PANEL_OFFLINE` — потеря связи VMS с панелью; `alarm=false`, не агрегируется.
  `reachable=false` остаётся техническим признаком; `FIRE_FAULT` — по-прежнему сообщение панели.
  Три факта не смешиваются: пожар, неисправность панели, потеря связи.
- Возврат в норму переводит fire-тревогу в `returned`, но не закрывает: защёлка и Reset —
  панели, VmsMap своей защёлки не заводит. Закрытие — оператором (`false_alarm`/`other` или
  acknowledge возвращённой).
- `SUPERVISORY`, `FIRE_TEST`, `faultPreAlarm(4)`, `faultAlarm(5)` — будущая работа.

## Часть I: что построено и остаётся инвариантом

### Идентичность и дерево

- `source_id` — UUIDv5 от `bacnet|{network_key}|{device_instance}`. `network_key` — стабильный
  логический ключ, не номер BACnet-сети; поле `network` (DNET) остаётся только для маршрутизации.
  Смена `network_key` или instance — осознанная смена идентичности (новое устройство).
- Строка панели в `device_node`: `part_kind='device'` (`DevicePart`) — внутренний маркер
  канонического устройства, как у камеры. Зона: `part_kind='zone'`, `part_token` = instance `lsz`.
- Канонический узел панели — в корне. `TreeRules` запрещает перемещать канонический не-камерный
  узел под пространство/план; реплика (`owner_id != null`) свободна. Панель и её зоны —
  самостоятельная ветвь; контейнер площадки — будущая работа.
- `source_id uuid` непрозрачен: BACnet instance из него не восстановить.

### Снимок и состояния

`ApplyPanelAsync` — единственный обработчик панельного снимка:

1. Валидировать части; при `Reachable=true` вызвать `EnsureDeviceAsync`.
2. Одна транзакция: `reachable` на панели и зонах.
3. `Reachable=false`: на панели `FIRE_PANEL_OFFLINE` (снять `CONNECTED`), событие смены связи;
   `present` зон не трогать, тревоги не закрывать, зоны не помечать offline.
4. `Reachable=true`: снять `FIRE_PANEL_OFFLINE`, поставить `CONNECTED`; курсор по каждой строке;
   `present` перечисленных зон; `FireStateTranslator` + `ObjectStateWriter.ChangeAsync`; событие
   журнала при смене набора; не перечисленные зоны — `present=false`; `DeviceFaultService` для зон.
5. После коммита: снять fire-состояния у отсутствующих зон, вызвать `FireAlarmService.ApplyAsync`
   для перечисленных.

Порядок: `epoch` — на процесс, `observed_at` — время завершения полного опроса; снимок с более
старым `observed_at` не перезаписывает новый. Курсор панели проверяется **до** `EnsureDeviceAsync`,
поэтому устаревший снимок не переименовывает ничего и не меняет состояние связи; курсоры зон
остаются вторым рубежом. Пустой `objectList` или `Present_Value` — неудачный проход, а не полный
снимок. После трёх подряд неудач публикуется `reachable=false` с пустым списком зон.

### Тревоги и зеркалирование

- `FireStateTranslator`: `quiet(0)`→NORM, `preAlarm(1)`→FIRE_PREALARM, `alarm(2)`→FIRE_ALARM,
  `fault(3)`→FIRE_FAULT; неизвестное/`null` — без изменения.
- `AlarmStore`: `RaiseAsync` для `Fire` не ищет определение VmsCfg и не пишет warning;
  `NormalFireAsync` ставит `condition_active=false`, `cleared_at`, `status=Returned` и **никогда не
  `closed`**; `CloseAsync` для `Fire` не синхронизирует `alarm_states`.
- `FireAlarmService`: ключи `fire:alarm:{objectId}`, `fire:prealarm:{objectId}`,
  `fire:fault:{objectId}`; critical для alarm, warning для prealarm/fault; идемпотентно, один
  запрос открытых тревог на панель, вызов после транзакции снимка.
- `StatesUpdateService` после `AlarmAggregation.Compute` зеркалирует `alarm_states` канонической
  панели на **все** её реплики с `geo_objects`; реплики без геометрии строку не получают, утратившие
  геометрию — теряют. При создании/изменении/удалении точки зеркало пересчитывается, поэтому точка,
  поставленная после тревоги, показывает её сразу.
- `FIRE_PANEL_OFFLINE` — состояние и событие смены связи; отдельной тревоги в срезе нет.
- Reset панели (`LifeSafetyOperation`) и закрытие тревоги в VMS — разные операции.

### Права и контекст

- `RightsService.ReferenceAnchorsAsync` возвращает список якорей: камера — единственный
  `camera_placement.is_reference`; не-камерное устройство и его части — все географические реплики
  (`objects.owner_id` + строка `geo_objects`). `AllowedAsync` разрешает по любому якорю (OR);
  `GetEffectiveAsync` согласуется тем же якорем.
- `GetVisibleNodesAsync` строит те же якоря, поэтому журнал и `AllowedAsync` не расходятся.
- `ContextScopeQuery`: семейство устройства по `(source_kind, source_id)`; ветка `includeDevices`
  дополнена не-камерными гео-репликами; SQL и in-memory ветки требуют `geo_objects` одинаково.
- `MetadataAsync` отдаёт `source_kind` и общий `device_id`; `CameraId` заполняется только камере.
  Для `nodeKind='device'` инспектор показывает тревоги всей семьи устройства, для зоны — её
  собственные.

### Адаптер и стенд

- `IBacnetPanelClient.ReadAsync`: `objectList`, фильтр `OBJECT_LIFE_SAFETY_ZONE`, имя и
  `Present_Value`. Только чтение: `set`, `reset`, `dcc` остаются в тестовом helper.
- `PanelPoller`: интервал опроса, три неудачи → `reachable=false`; полный снимок или ничего.
- `DeviceSnapshotPublisher`: один epoch, bounded channel (`DropWrite` + `itemDropped` warning,
  потому что при `DropWrite` `TryWrite` всегда `true`), snake_case; остановка досылает очередь.
- Адрес панели: host может быть DNS-именем, порт кодируется в `BacnetAddress`, третий аргумент —
  номер сети, не порт.
- `DeviceEventSubscriber` гоняет presence и диаграммы только для камеры; панельный снимок идёт в
  `ApplyPanelAsync`, не-камерный `device-event` отбрасывается.
- Стенд: SME BACnetSim v0.8.1, device 1002, virtual network 100, `lsz Zone-101`/`Zone-102`, router
  4194000; `dcc disable` — потеря связи без остановки контейнера; reset посылает драйвер
  сценариев, не адаптер.

### Карта и GUI среза

- Панель ставится обычной репликой `createReplicaAt` (`geo_objects`, без `camera_placement`).
- Функциональное изменение среза — поиск в `MapsSidebar` (`NodesTree`): debounce-поле,
  `mapApi.searchDeviceNodes`, draggable-строки с `NODE_DRAG_TYPE`.
- `DevicesList` остаётся камерной палитрой; часть II делает её общим списком.

## Часть II: управляемое устройство

### 1. Конфигурация в VmsCfg

В `dotnet/VmsCfg/Grpc/migrations/0000_init.sql` (baseline свёрнут, отдельного файла миграции нет):

```sql
-- Пожарные панели BACnet: аппаратная конфигурация интеграции, не универсальный реестр устройств.
-- network_key — логическая идентичность, а не номер BACnet-сети: смена маршрутизатора или DNET
-- не создаёт новое устройство, а смена ключа или instance — создаёт. Пара (network_key,
-- device_instance) поэтому неизменяема после создания, а id выводится из неё.
CREATE TABLE bacnet_panel (
  id              uuid    PRIMARY KEY,
  network_key     text    NOT NULL,
  name            text    NOT NULL,
  device_instance integer NOT NULL,
  network         integer NOT NULL,
  address         text    NOT NULL,
  host            text    NOT NULL,
  port            integer NOT NULL DEFAULT 47808,
  enabled         boolean NOT NULL DEFAULT true,
  UNIQUE (network_key, device_instance),
  CHECK (device_instance BETWEEN 0 AND 4194302),
  CHECK (network BETWEEN 1 AND 65534),
  CHECK (port BETWEEN 1 AND 65535)
);
```

- `id` вычисляется при создании тем же алгоритмом и в том же пространстве имён, что
  `dotnet/VmsBacnet/BacnetIdentity.cs`, и **переносится в VmsCfg**: реализация должна остаться
  единственной. Совместимость обязательна: уже существующие узлы в `ta_map` должны совпасть по
  `source_id`, иначе повторное добавление той же панели создаст второй узел. Класс переезжает в
  `dotnet/VmsCfg/Grpc/BacnetIdentity.cs` вместе с тестом на фиксированные значения.
- `address` — DADR в hex (`"01"`), проверяется как чётная hex-строка.
- `enabled=false` — панель не опрашивается, но узел и реплики остаются.

Слой хранения `dotnet/VmsCfg/Grpc/BacnetPanelStorage.cs` (по образцу `CameraStorage`/`StorageDb`):
`ListAsync`, `CreateAsync` (валидация, вычисление `id`, отказ на дубликат пары), `UpdateAsync`
(находит по `id`, **отклоняет** изменение `network_key`/`device_instance`, обновляет остальное),
`RemoveAsync`; после каждого успешного write — `BacnetPanelNotifier.NotifyAsync`.

`BacnetPanelNotifier` (по образцу `DeviceSettingsNotifier`) пишет новый `bacnet-config-version` в
state store и публикует `bacnet-config-changed` с `{ "source_id": "..." }`; пустой payload —
«изменилось всё». Событие — сигнал, не состояние: подписчик перечитывает список.

В `proto/vms_cfg.proto`:

```proto
message BacnetPanel {
  string id = 1;                 // назначен сервером, при создании пуст
  string name = 2;
  string network_key = 3;
  uint32 device_instance = 4;
  uint32 network = 5;            // DNET
  string address = 6;            // DADR, hex
  string host = 7;
  uint32 port = 8;
  bool   enabled = 9;
}
message ListBacnetPanelsRequest {}
message ListBacnetPanelsResponse { repeated BacnetPanel panels = 1; }
message BacnetPanelRequest { string id = 1; }
```

`CfgService`: `ListBacnetPanels`, `UpsertBacnetPanel(BacnetPanel) returns (OperationStatus)`,
`RemoveBacnetPanel(BacnetPanelRequest) returns (OperationStatus)`. `Upsert` с пустым `id` создаёт,
с непустым — правит. Реализация — `BacnetPanelStorage` через `CfgServiceImpl`.

Тесты: создание вычисляет `id` и он совпадает с зафиксированным UUIDv5; дубликат пары отклоняется,
одинаковый `network_key` с разными instance разрешён; `Update` с изменённой идентичностью
отклоняется; валидация границ и пустых полей; удаление; notifier публикует событие и бампает
версию.

### 2. web_srv и Admin → Fire panels

`dotnet/web_srv.Server/Controllers/BacnetPanelsController.cs`, `[Authorize(Policy =
AuthPolicies.AdminOnly)]`, `Route("api/bacnet/panels")`, клиент `CfgService.CfgServiceClient`
(зарегистрирован в `Program.cs`):

- `GET /api/bacnet/panels` → список;
- `POST /api/bacnet/panels` → создать (id в теле игнорируется);
- `PUT /api/bacnet/panels/{id}` → изменить; несовпадение `network_key`/`device_instance` с
  существующей строкой → `400` с текстом «identity is immutable»;
- `DELETE /api/bacnet/panels/{id}` → удалить.

DTO — `BacnetPanelDto` в `web_srv.Types`; ошибки gRPC `OperationStatus` → `400` с `error`, как в
`StorageController`.

Страница `src/components/fire/FirePanelsPanel.tsx` — `MasterDetailLayout`: список слева, форма
справа; кнопка «+» в `listActions` (правило «контрол рядом с тем, на что действует»). Поля:
`name`, `network_key`, `device_instance`, `network`, `address`, `host`, `port`, `enabled`. В режиме
редактирования `network_key` и `device_instance` заблокированы с подсказкой «удалите и создайте
заново, чтобы сменить идентичность». Удаление — через `DetailToolbar`, с подтверждением: удаляются
конфигурация, узел, зоны, все реплики на картах, состояния и тревоги.

Статус связи в списке: `FIRE_PANEL_UNKNOWN` / `CONNECTED` / `FIRE_PANEL_OFFLINE`, из VmsMap
существующим путём: `loadVisualStates(ids)` + `useMapLive(mapLiveUrl({ ids }))`, как в
`NodesAdminPanel`.

Навигация: `navGroups.ts`, группа `devices`, лист `leaf('fire-panels', 'nav.firePanels', '/admin')`
между `cameras` и `onvif-settings`; маршрут в `AdminView.tsx`. i18n: `nav.firePanels`,
`firePanels.*` во всех локалях (`en`, `ru`, `de`, `es`, `zh`). Vitest: блокировка полей
идентичности в edit, валидация формы, рендер статусов, подтверждение удаления.

### 3. VmsBacnet без файла конфигурации

- `dotnet/VmsBacnet/VmsBacnet.csproj`: `Protobuf Include="..\..\proto\vms_cfg.proto"
  GrpcServices="Client"`, пакеты `Google.Protobuf`, `Grpc.Tools`; клиент создаётся через
  `DaprClient.CreateInvocationInvoker(cfgAppId)`, как в VmsMap.
- Новый обязательный env — `DAPR_CFG_APP_ID` (в `.env` уже есть, добавить в launch-конфиги
  VmsBacnet). Удалить `BACNET_PANELS_FILE` из `Program.cs`, `.env`, `docker-compose.yml`,
  `.vscode/launch.json`, `../ta_install/.env`, compose и `init_files/bacnet/panels.json`.
- `PanelConfig` остаётся DTO, но приходит из gRPC; `id` берётся из конфигурации, `BacnetIdentity`
  больше не нужен в адаптере.
- `BacnetPanelConfigSource`: стартовое чтение с ретраями (VmsCfg может быть недоступен —
  публиковать нечего, но сервис не падает), подписка на `bacnet-config-changed`, периодическое
  перечитывание как страховка. **Атомарная замена**: новый список валидируется целиком, и только
  затем подменяет текущий; ошибка чтения оставляет старый набор.
- `PanelPoller` читает текущий набор на каждом проходе; счётчики неудач — по `source_id`, записи
  удалённых панелей забываются. `enabled=false` не опрашивается.
- Снимок содержит `source_id` из конфигурации; `network_key`/instance в payload не нужны.
- Тесты: старт без VmsCfg (ретраи, без паники), событие подменяет набор, удалённая панель
  перестаёт опрашиваться, отключённая не опрашивается, ошибка чтения не оставляет половину
  набора, payload несёт id из конфигурации.

### 4. VmsMap: конфигурация создаёт устройство

**Каталог.** `dotnet/VmsMap/Clients/BacnetPanelCatalog.cs` (+ `IBacnetPanelCatalog`): gRPC
`ListBacnetPanels`, кэш со **версионным ключом** `bacnet-config-version` (по образцу
`DeviceSettingsCache` и `RightsService.EnsureFreshAsync`): проверка ключа не чаще раза в несколько
секунд, TTL как запасной путь. Это важно, потому что VmsMap реплицируется, а pub/sub доставляет
событие только одной реплике.

**Синхронизация.** `BacnetPanelResyncService` (BackgroundService, по образцу
`StartupResyncService`) и `BacnetPanelChangeSubscriber` (topic `bacnet-config-changed`):

- на старте и по событию — прочитать каталог, для каждой панели вызвать
  `EnsureDeviceAsync(BacnetSource, id, name, parts: [])`;
- канонический узел создаётся **сразу**, зоны — позже из манифеста;
- новая панель получает состояние `FIRE_PANEL_UNKNOWN`;
- панели, которых больше нет в конфигурации, удаляются через `RemoveSubtreeAsync([canonicalId])`:
  уходят узел, зоны, все реплики (`owner_id`), `geo_objects`, состояния и тревоги каскадом;
- `RemoveUnknown` для `source_kind='bacnet'`, `part_kind='device'` — как у камер.

**Имя.** Имя из конфигурации — главное. `EnsureDeviceAsync` получает `name`; `null` означает «не
переименовывать существующий узел». Снимок передаёт `name: null` для канонической панели (зоны
по-прежнему именуются из манифеста), синхронизация конфигурации передаёт имя из строки. Так
`objectName` панели не перетирает имя, заданное администратором.

**Гейт снимка.** `ApplyPanelAsync` перед работой проверяет каталог: панели нет в конфигурации →
снимок отбрасывается с debug-логом. Это закрывает два случая: удалённую панель не воскрешает
запоздавший снимок, а снимок неизвестной панели не создаёт узел в обход конфигурации. Если каталог
временно недоступен, снимок отбрасывается (следующий опрос придёт через интервал); это осознанный
выбор в пользу конфигурации как источника истины.

**Состояния связи.** В словарь `object_state_descriptions` добавляется `FIRE_PANEL_UNKNOWN`
(`#808080`, `alarm=false`, «Connection unknown»):

| Состояние | Когда |
|---|---|
| `FIRE_PANEL_UNKNOWN` | узел создан из конфигурации, достоверных данных о связи ещё нет |
| `CONNECTED` | последний снимок `reachable=true` |
| `FIRE_PANEL_OFFLINE` | последний снимок `reachable=false` **или** снимков нет дольше порога |

Имя `FIRE_PANEL_UNKNOWN`, а не голый `UNKNOWN`: состояние принадлежит панели, а не объявляет общий
смысл для всех устройств. `PanelPresenceSweep` (BackgroundService, по образцу
`CameraPresenceSweep`): раз в интервал читает канонические строки `bacnet`, у которых
`last_observed_at` старше порога, и ставит `FIRE_PANEL_OFFLINE`. Без этого остановленный адаптер
оставил бы панель навсегда `CONNECTED` с последнего снимка — событие о потере связи ему отправить
некому. Порог — именованная константа (например, три минуты) с комментарием; интервал опроса
адаптера по умолчанию 10 секунд, порог должен быть заметно больше трёх неудачных опросов. Свежий
снимок снимает `FIRE_PANEL_OFFLINE` и `FIRE_PANEL_UNKNOWN`, ставит `CONNECTED`. `reachable` и
`present` сохраняют прежний смысл; `FIRE_PANEL_OFFLINE` — по-прежнему не тревога.

**Удаление.** Удаление конфигурации — полноценное удаление устройства. Проверить, что уходят:
канонический узел, зоны, реплики (включая точки), `geo_objects`, `alarm_states`, `object_states`,
события, тревоги, строки `device_node`. Запоздавший снимок после удаления узел не восстанавливает
(гейт).

**Тесты VmsMap.** Панель из конфигурации создаёт узел без единого снимка, имя из конфигурации,
состояние `FIRE_PANEL_UNKNOWN`; снимок `objectName` не переименовывает узел, имя конфигурации
переименовывает; событие конфигурации добавляет, переименовывает, удаляет; удаление уносит зоны и
реплики; снимок незаконфигурированной панели отбрасывается; запоздавший снимок после удаления не
воскрешает узел; `reachable=false` → `FIRE_PANEL_OFFLINE`, online → `CONNECTED`, watchdog по
устаревшему `last_observed_at` → `FIRE_PANEL_OFFLINE`; online снимает оба; права и зеркалирование
тревог не изменились; реплика, не получившая событие, видит изменение после `EnsureFreshAsync`.

### 5. Карта: один список устройств, тип-нейтральная карта

Здесь действует не только «как у камер», но и план унификации
([11-devices.md §3–4](../future_plans/legacy/11-devices.md)): карта знает только `objects`,
`geo_objects`, состояния и права; тип устройства меняет источник конфигурации, боковую таблицу
размещения и маркер, но не сам путь до карты. Панель — второй пример после камеры, и её срез
показал: точечному устройству боковая таблица не нужна, достаточно реплики с `geo_objects`.

- **Палитра — один список, а не «камеры + отдельная секция панелей».** `DevicesList` остаётся
  списком устройств: камеры группируются по серверам, панели попадают в существующую группу «без
  сервера» (у них нет серверной идентичности). Строка одна по смыслу: иконка вида, имя, состояние,
  «размещено здесь / не размещено», раскрываемые части. Для панели части — зоны.
- **Источник данных.** Камеры — `live.cameraStatesById` + `spatial.placements` (как сейчас);
  панели — корневые маркеры `nodeKind === 'device'` из `loadRoots`/`objects.roots`. Оба набора
  сводятся в один `MapObjectSection`, чтобы список не обрастал вторым набором канонических
  устройств (то же требование плана унификации).
- **Размещение — одно действие.** Клик по строке ставит устройство в режим размещения, клик по
  карте создаёт реплику. У камеры это `savePlacement` (эталон + геометрия), у панели —
  `createReplicaAt({ ownerId, parentId: spaceId, ... })`: обычная точка `geo_objects` без
  `camera_placement`. Внутри `SpaceEditor` обобщить `pendingPart` до `pendingNode`; это тот же
  путь, которым уже ставится часть по id узла.
- **Границы камерного.** `camera_placement` (эталон, высота, курс, `hfov`/`range`) не расширяется
  на панели и не заменяется сейчас на `device_placement`: у панели нет ни наведения, ни сектора, и
  общая таблица только ради одной точки была бы угадыванием. Миграция `camera_placement` →
  `device_placement` остаётся следующим шагом плана унификации и делается, когда появится тип с
  собственной геометрией (радар); интерфейс палитры и действия уже тип-нейтральны, поэтому миграция
  не потребует менять UX.
- **Дерево.** Отдельного списка устройств не появляется: канонические узлы панелей уже видны в
  Admin → Nodes (`NodeKind.Device`), зоны — как части. Поиск там остаётся для больших деревьев, но
  перестаёт быть обязательным способом найти панель.
- Playwright: панель видна в палитре без поиска и ставится тем же действием, что камера; показывает
  состояние; при остановленном адаптере узел остаётся в дереве и в палитре с `FIRE_PANEL_OFFLINE`.

### 6. Стенд, установка, документы

- `tests/fire-panel`: `panels.json` и `panels.bench.json` удаляются; `provision` создаёт панель
  через `POST /api/bacnet/panels`, `delete` — через `DELETE` и проверяет, что узла больше нет;
  `compose.bench.yml` больше не монтирует файл; README описывает новый путь.
- `docker-compose.yml`: убрать `BACNET_PANELS_FILE` и volume; `.vscode/launch.json`,
  `../ta_install/.env` и compose, `../ta_install/init_files/bacnet/` — убрать файл; добавить
  `DAPR_CFG_APP_ID` туда, где запускается VmsBacnet.
- `docs/future_plans/legacy/13-fire-alarm-integration.md`: «Первый эксперимент» дополняется —
  панель теперь управляемое устройство; конфигурация живёт в VmsCfg.
- Этот план заменяет ограничение среза «GUI-путь для настройки отсутствует»: оно снимается в M14.
- GUI-путь есть у каждой новой возможности (правило проекта), поэтому отдельной записи в
  `docs/future_plans/` не требуется.

## Вехи

### Часть I (M0–M7) — сделано

См. «Статус»: спайк, словарь и тревоги, общий путь устройства и права, снимок/доступность/
зеркалирование/контекст, сервис `VmsBacnet`, стенд `all`, GUI поиска и перетаскивания, документы и
два ревью.

### M8. VmsCfg: таблица, хранение, RPC, событие

Таблица в baseline, `BacnetIdentity` (перенос с сохранением значений), `BacnetPanelStorage`,
`BacnetPanelNotifier`, три RPC, тесты.

**Готово, когда:** тесты зелёные, `id` совпадает с прежним UUIDv5, дубликат и смена идентичности
отклоняются, событие публикуется.

### M9. web_srv и страница Fire panels

Контроллер, DTO, тесты; страница, навигация, i18n, vitest; статус связи из VmsMap.

**Готово, когда:** администратор создаёт, правит, отключает и удаляет панель из браузера; поля
идентичности в edit заблокированы; удаление предупреждает о каскаде.

### M10. VmsBacnet: конфигурация из VmsCfg

gRPC-клиент, стартовые ретраи, подписка, атомарная замена, удаление файла и env, обновление
compose/launch/ta_install, тесты.

**Готово, когда:** панель, созданная через REST, начинает опрашиваться без рестарта; удалённая
перестаёт; `BACNET_PANELS_FILE` нигде не осталось; VmsBacnet поднимается при недоступном VmsCfg.

### M11. VmsMap: конфигурация создаёт устройство

Каталог с версионным ключом, resync и подписчик, `EnsureDeviceAsync` из конфигурации,
`FIRE_PANEL_UNKNOWN`, политика имени, гейт снимка, удаление, тесты.

**Готово, когда:** узел появляется без снимка и без адаптера; удаление конфигурации уносит
поддерево; запоздавший снимок ничего не воскрешает.

### M12. Watchdog свежести и состояния связи

`PanelPresenceSweep`, три состояния, тесты перехода online/offline/unknown.

**Готово, когда:** остановка адаптера переводит панель в `FIRE_PANEL_OFFLINE` за порог, возврат
адаптера — в `CONNECTED`.

### M13. Карта

Единый список устройств в палитре (камеры по серверам + панели в группе «без сервера»),
`pendingNode`, размещение реплики панели, Playwright.

**Готово, когда:** панель находится в общем списке и ставится на карту тем же действием, что
камера, без поиска; состояние видно; карта не получила камерной геометрии для панели.

### M14. Стенд, документы, ревью

`fire_panel_bench.py all` через REST-провижининг, полный сквозной прогон, обновление документов,
ревью «камера vs панель», снятие ограничения среза.

**Готово, когда:** `all` зелёный, Playwright-проверка пройдена, документы не противоречат коду.

## Ограничения

- Идентичность панели неизменяема: смена `network_key`/`device_instance` — удаление и создание
  заново (новый узел, новая история).
- `source_id` непрозрачен; BACnet instance из него не восстановить.
- Панель — корневой узел, не под сервером.
- У панели нет опорной реплики: право даёт любая географическая реплика (OR), включая план без
  «эталона».
- `FIRE_PANEL_OFFLINE` не агрегируется; отдельной тревоги о потере связи нет.
- Опрос периодический; COV и BACnet event не входят. Без COV события видны с точностью до
  интервала опроса.
- `Present_Value` 0–3 — профиль SME BACnetSim, не универсальная модель BACnet Life Safety; другие
  свойства и состояния не читаются.
- Временная ошибка чтения одной зоны не публикует частичный манифест и не помечает зоны
  отсутствующими; после трёх неудач панель offline.
- Снимок с более старым `observed_at` не перезаписывает новое состояние; `epoch` — на процесс.
- Порог watchdog — константа карты; при экстремально большом интервале опроса его нужно
  пересмотреть (комментарий и README).
- VmsBacnet остаётся одним экземпляром на установку; несколько реплик дали бы двойную публикацию
  снимков.
- `enabled=false` не опрашивается; узел остаётся и показывает `FIRE_PANEL_OFFLINE`.
- Существующая панель из старого `panels.json` после обновления не опрашивается, пока её не
  добавят через GUI; `source_id` при повторном добавлении совпадёт, поэтому узел и история
  сохранятся.
- `SUPERVISORY`, `FIRE_TEST`, `faultPreAlarm`, `faultAlarm`, шлейфы, `lsp`-точки, Reset из VMS,
  cause-and-effect и `device_class` — вне плана.
- Универсальная модель устройств, `device_class`, Device Layer и общий `RemoveDeviceAsync` не
  вводятся. `device_placement` не вводится сейчас: панели достаточно реплики с `geo_objects`, а
  миграция `camera_placement` остаётся следующим шагом плана унификации — после типа с собственной
  геометрией (радар).

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsCfg, VmsBacnet, VmsMap (с `VMS_MAP_TEST_DSN`)
  и web_srv.
- Фронтенд: `npm test` (vitest) и `tsc`.
- `docker compose --profile bacnet up -d bacnetsim`; dev-стек; `python3
  tests/fire-panel/fire_panel_bench.py all`.
- Playwright: Admin → Fire panels (создание/правка/удаление), общая палитра карты, дерево при
  остановленном адаптере.
- Dev-база `ta_map`/`ta_cfg` пересоздаётся: baseline VmsCfg меняется, отдельного файла миграции нет.
