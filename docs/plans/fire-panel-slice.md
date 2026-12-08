# Вертикальный срез второго типа устройства: пожарная панель BACnet

> Ветка `fire-panel-slice` от `master` (`5a5940ea`). Источник —
> [13-fire-alarm-integration.md](../future_plans/legacy/13-fire-alarm-integration.md) («Первый эксперимент»
> и «Стенд») и §4 [11-devices.md](../future_plans/legacy/11-devices.md).
>
> **Цель.** Панель проходит полный жизненный цикл: обнаружение → канонический узел → зоны как
> части → состояния и события → права → тревоги → точка на карте через `geo_objects` → потеря и
> возврат связи → удаление вместе с частями. Панель остаётся источником истины по пожарной логике;
> VMS наблюдает и отображает, но не становится путём оповещения. Универсальный Device Layer,
> `device_placement` и общий `RemoveDeviceAsync` не вводятся.

## Статус

- ☑ M0. Стенд, спайк, фиксация решения. Проверено 2026-12-08: C# `BACnet` 4.0.0 читает панель
  через `RoutedSource=(100,01)`; `Present_Value` — `quiet=0`, `preAlarm=1`, `alarm=2`, `fault=3`;
  `LifeSafetyOperation` reset снимает защёлку (сначала точка, затем зона); `dcc disable` глушит
  BACnet, оставляя HTTP. Драйвер `state/read/set/reset/dcc` работает.

  **Границы подтверждённого:** только SME BACnetSim v0.8.1 и `BACnet` 4.0.0 на net10.0. Настоящая
  панель, другой вендор, вендорский шлюз, COV и BACnet alarm/event не проверялись. Совместимость с
  эмулятором нельзя выдавать за поддержку BACnet Life Safety вообще.
- ☑ M1. Пожарный словарь, состояния и тревоги (инертно). Проверено 2026-12-08: `source='fire'`,
  четыре строки словаря, `FireStateTranslator`, `FireAlarmService`, `NormalFireAsync`; fire не
  пишет `ALARM`, возврат — `returned`, не `closed`; `VmsMap.Tests` — 707 зелёных (Postgres-тесты
  не гонялись: контейнер не поднят).
- ☑ M2. Общий путь устройства, вид узла, права (инертно). Проверено 2026-12-08:
  `EnsureDeviceAsync` (панель в корне + зоны), `NodeKind.Device`/`Part`, `TreeRules`, гейты
  подписчика, права через географические реплики с OR и согласование с `GetEffectiveAsync`;
  `VmsMap.Tests` — 714 зелёных.
- ☑ M3. Снимок панели, доступность, зеркалирование тревог, контекстные запросы. Проверено
  2026-12-08: `ApplyPanelAsync`, `FIRE_PANEL_OFFLINE`, `present`/fault, fire-состояния и тревоги,
  зеркалирование `alarm_states` на гео-реплики и пересчёт при записи фигуры, `ContextScopeQuery`,
  `source_kind`/`device_id` в метаданных; `VmsMap.Tests` — 725 зелёных на Postgres
  (`VMS_MAP_TEST_DSN`), включая `FirePanelMirrorPostgresTests`: две гео-реплики в разных
  пространствах, точка после тревоги, диаграммная реплика без строки, предтревога/неисправность
  не агрегируются, каскад удаления панели. 26 фронтенд-тестов. Сквозной стенд — в M5.
- ☑ M4. Сервис `VmsBacnet` и обвязка. Проверено 2026-12-08 на живом стенде: сервис читает две
  зоны через маршрутизатор симулятора, публикует снимок через Dapr, VmsMap заводит корневую панель
  `FirePanel-1` и зоны `Zone-101`/`Zone-102` с `CONNECTED`/`NORM`. 12 тестов сервиса. Обвязка:
  dev compose + sidecar, `.env`, `dapr.yaml`, launch/tasks, solution, CI, `../ta_install`.
  Docker-образ `ta_vms-vmsbacnet:latest` собран (356 MB).
- ☑ M5. Стенд и полный набор сценариев. Проверено 2026-12-08 на живом стеке (bacnetsim, VmsBacnet,
  VmsMap, VmsCfg, web-vms, Keycloak): `provision`, `alarm`, `prealarm`, `fault`, `point`, `rights`,
  `outage`, `delete` проходят по отдельности. Проверки читают карту через REST шлюза, то есть тем
  же путём, что браузер. Повторная доставка снимка, устаревший `observed_at`, перезапуск VmsMap и
  адаптера, ошибка чтения одной зоны — покрыты тестами VmsMap/VmsBacnet, не стендом: водитель не
  управляет жизненным циклом процессов. Сквозной прогон `all` — зелёный 2026-12-08, все восемь
  сценариев подряд.
- ☑ M6. Карта и GUI. Проверено 2026-12-08 в браузере (Playwright, headless Chrome): поиск в
  `MapsSidebar`/`NodesTree` находит корневую панель, перетаскивание строки на карту создаёт реплику
  с точкой (`geo_objects`), пространство сразу считает её тревогу (`childrenAlarms=1`), инспектор
  показывает `FirePanel-1 rep1 · Device`. `nodeKind='device'` переведён на все пять локалей.
  Камерные панели не менялись. Скриншот — `/tmp/fire-gui/map.png` (вне репозитория).
- ☑ M7. Сквозной прогон, документы, ревью, `legacy/`. Проверено 2026-12-08: `all` зелёный;
  11 §4, `maps/devices.md`, `maps/states-and-alarms.md` обновлены результатом и ограничениями;
  13 перенесён в `future_plans/legacy/`, ссылки поправлены, строка из индекса убрана. Ревью
  «камера vs панель»: камерные ветки `EnsureAsync`, `RightsService`, `NodeKindLookup`,
  `DeviceEventSubscriber`, `AlarmStore` не изменили поведения — 725 Postgres-тестов VmsMap это
  подтверждают. Найдено и исправлено при ревью: `BacnetSnapshotPublisher.StopAsync` теперь
  досылает очередь вместо мгновенной отмены.
- ☑ Второе ревью (2026-12-08). Исправлено четыре замечания и одна находка живого стенда:
  `GetVisibleNodesAsync` получил якоря панели на её гео-реплики (журнал и `AllowedAsync` снова
  согласованы), `ContextScopeQuery.ResolveAsync` требует `geo_objects` так же, как SQL-ветка,
  publisher сообщает о потерянном снимке через `itemDropped` (при `DropWrite` `TryWrite` всегда
  `true`), пустой `objectList` или `Present_Value` — неудачный проход, а не полный снимок;
  адрес панели резолвит имя хоста и берёт порт из конфигурации (третий аргумент
  `BacnetAddress` — номер сети, не порт). `VmsMap.Tests` — 729 зелёных на Postgres,
  `VmsBacnet.Tests` — 21; стенд `all` зелёный заново.

## Решения

| Вопрос | Решение |
|---|---|
| Адаптер | отдельный сервис `VmsBacnet` по образцу `VmsOnvif` |
| `source_kind` | `bacnet` — пространство идентификаторов; `fire_panel` — предметный класс |
| `device_class` | не вводится |
| Идентичность | UUIDv5 от `bacnet\|{network_key}\|{device_instance}`; `network_key` — стабильный ключ конфигурации, не номер BACnet-сети |
| Дерево | канонический узел панели — корень (`parent_id = null`); зоны — его дети |
| Зоны | части: `part_kind='zone'`, `part_token` = instance `lsz` |
| Пожарные состояния | `FIRE_ALARM`, `FIRE_PREALARM`, `FIRE_FAULT`, `FIRE_PANEL_OFFLINE` |
| Агрегация в пространство | только `FIRE_ALARM` (`alarm=true`); остальные красят зону/панель, но не агрегируются |
| Источник тревоги | `alarms.source='fire'`; серьёзность — отдельно от флага агрегации |
| Потеря связи | `FIRE_PANEL_OFFLINE` (`alarm=false`), не `DISCONNECTED` |
| Права | все **географические** реплики панели с `geo_objects`; доступ по любой (OR) |
| Зеркалирование тревог | `alarm_states` панели — на все её географические реплики |
| Удаление | администратором через `DeleteObjects`/`RemoveSubtreeAsync`, с проверкой каскада |
| `device-removed` | не вводится |
| Событийный путь | периодический опрос `Present_Value`; COV для `lsp`/`lsz` симулятор отклоняет |

### Терминология: `fire_panel` → `bacnet`

В 13 и 11 ранее `fire_panel` назывался кандидатом в `source_kind`. Решение `bacnet` — изменение
формулировки, а не ссылка на уже принятое. `source_kind` — происхождение/пространство
идентификаторов (`camera`, `bacnet`); `source_id` — идентификатор в этом пространстве;
`part_kind` — тип логической части (`zone`, позже `loop`); `device_class` — предметный тип
(`fire_panel`), в схему пока не вводится. Оба документа поправлены в M0.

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

## Стенд

- SME BACnetSim v0.8.1, профиль `bacnet` в dev `docker-compose.yml`; в `../ta_install` не едет.
- Проверенная конфигурация: device 1002, virtual network 100, `lsz Zone-101` (две `lsp`),
  `Zone-102` (одна `lsp`), один `ai`, router 4194000.
- Виртуальные устройства не отвечают на Who-Is: панель задаётся в конфигурации адаптера, состав
  зон читается из `objectList`.
- Routed `ReadProperty` через DNET=100, DADR=01 требует hop count `0xFF` после DADR.
- Reset — `LifeSafetyOperation`; его посылает драйвер сценариев, не адаптер. Сначала все точки в
  `quiet`, затем reset точкам, затем зонам: `Present_Value` защёлкнут, tracking зоны следует
  `Present_Value` членов.
- `dcc disable` глушит BACnet, оставляя HTTP: это сценарий потери связи без остановки контейнера.

### Профиль BACnet в срезе

- Читаются только `objectList`, `objectName` и `Present_Value` панели и зон. Другие свойства
  Life Safety Point/Zone (`mode`, `silenced`, `out_of_service`, `event_state`, `member_list`) в
  срез не входят; это ограничение MVP, а не поддержка всего BACnet Life Safety.
- `Present_Value` 0–3 — профиль SME BACnetSim v0.8.1. Реальная панель может отдавать другие
  перечисления и диагностические свойства; совместимость через вендорский шлюз отдельно.
- Не подтверждено: настоящая панель, другой вендор, COV, BACnet alarm/event, запись и Reset из
  production-адаптера.

## Архитектура

### Идентичность и дерево

- `source_id` — UUIDv5 от `bacnet|{network_key}|{device_instance}`. `network_key` задаётся в
  конфигурации адаптера и **не меняется** при смене маршрутизатора или номера BACnet-сети; поле
  `network` (DNET) остаётся только для маршрутизации. Смена `network_key` — осознанная смена
  идентичности (новое устройство).
- Строка панели в `device_node`: `part_kind='device'` (`DevicePart`) — внутренний маркер
  канонического устройства, как у камеры. Зона: `part_kind='zone'`, `part_token` = instance `lsz`.
- Канонический узел панели — в корне. `TreeRules` явно запрещает перемещать канонический
  не-камерный узел под пространство/план; реплика (`owner_id != null`) свободна. Панель и её зоны —
  самостоятельная ветвь; контейнер площадки — будущая работа.
- `source_id uuid` непрозрачен: BACnet instance из него не восстановить. Текстовый ключ —
  будущая альтернатива.

### VmsBacnet

- `dotnet/VmsBacnet`: без БД, gRPC и protobuf; Dapr pub/sub, healthz, BACnet-клиент.
- Конфигурация: `BACNET_PANELS_FILE` — JSON-список (имя, `network_key`, device instance, network
  DNET, DADR, host, port); пустой массив допустим. Обязательны `APP_ID`, `PUBSUB_NAME`,
  `BACNET_SRV_PORT`, `BACNET_POLL_INTERVAL_SECONDS`, `BACNET_PANELS_FILE`; отсутствие/битый файл —
  падение на старте, без silent fallback.
- `IBacnetPanelClient.ReadAsync` → `PanelReading?`: `objectList`, фильтр `OBJECT_LIFE_SAFETY_ZONE`,
  имя и `Present_Value`. Частичное чтение — неудачный проход. Только чтение: `set`, `reset`, `dcc`
  остаются в тестовом helper и не попадают в production-клиент.
- `PanelPoller`: опрос по интервалу; после 3 подряд неудач — снимок `reachable=false` с пустым
  списком зон; на успехе — обычный снимок. Метод прохода открыт для тестов.
- `DeviceSnapshotPublisher`: один epoch, bounded channel (`DropWrite` + warning), snake_case.
  Per-key sequence не нужен: снимок его не несёт, `DeviceCursor` принимает `seq=null`; sequence
  появится только с `device-event`.
- Dockerfile — по образцу VmsOnvif, без `web_srv.Types`/proto.

### VmsMap: общий путь устройства

- `EnsureAsync` остаётся камерным. Новый `EnsureDeviceAsync(sourceKind, sourceId, name, parts, ct)`
  — вход манифеста панели: канонический узел в корне + зоны, идемпотентно. Общий
  `EnsureMarkerAsync`; `EnsureDeviceNodeRowAsync` обобщается по `sourceKind/sourceId`.
- `RemoveDeviceAsync` не вводим: административное удаление идёт через `DeleteObjects`, а
  `RemoveCameraAsync` остаётся для VmsCfg. Удаление панели **не** переиспользует камерный метод
  вслепую: `RemoveSubtreeAsync` собирает поддерево, реплики по `owner_id` до неподвижной точки,
  `geo_objects`, диаграммы; `device_node`, `object_states`, `alarms`, события уходят каскадом FK.
  M3/M5 обязаны проверить полный набор; если найдётся связь без FK — добавить точечную очистку,
  а не общий `RemoveDeviceAsync`.
- `DeviceMessages`: `DeviceSnapshotMessage.Name`, `DeviceSnapshotPartMessage.Name`/`State`,
  `DevicePayload.IsZone`; trailing-параметры, чтобы старые конструкторы компилировались.
- `DeviceEventReconciler.ApplyAsync` — переключатель `camera`/`bacnet`; камерное тело без
  изменений, панельное — `ApplyPanelAsync`, остальное отбрасывается.
- `NodeKindLookup`:
  - `camera` + `part_kind='device'` → `NodeKind.Camera`;
  - **не-камера** + `part_kind='device'` → `NodeKind.Device`;
  - остальные строки `device_node` (зоны) → `NodeKind.Part`;
  - реплика наследует вид владельца.
- `RightActions.NodeKind.Device` (имя `"device"`), действия — просмотр/редактирование в объёме
  размещения и удаления; без arm/control. `MapNodeKind='device'` в DTO, `KIND_ORDER`, `KindIcon`,
  i18n.
- `DeviceEventSubscriber` — три места только для камеры:
  1. `HandleEventAsync`: `_presence.Enqueue` и обработка `device-event`; не-камерный событийный
     поток отбрасывается (панель публикует только снимки);
  2. `HandleSnapshotAsync`: `_presence.Enqueue` при `Reachable`;
  3. `HandleSnapshotAsync`: `ReconcileDeviceAsync` диаграмм.
  Обработчик `device-settings-changed` остаётся камерным по смыслу топика.

### Снимок панели

`ApplyPanelAsync`:

1. Валидировать части; при `Reachable=true` вызвать `EnsureDeviceAsync`.
2. Одна транзакция: `reachable` на панели и зонах.
3. `Reachable=false`: на панели `FIRE_PANEL_OFFLINE` (снять `CONNECTED`), событие смены связи;
   `present` зон не трогать, тревоги не закрывать, зоны не помечать offline.
4. `Reachable=true`: снять `FIRE_PANEL_OFFLINE`, поставить `CONNECTED`; курсор по каждой строке;
   `present` перечисленных зон; `FireStateTranslator` + `ObjectStateWriter.ChangeAsync`; событие
   журнала при смене набора; не перечисленные зоны — `present=false`;
   `DeviceFaultService.ApplyAsync` для зон.
5. После коммита: снять fire-состояния у отсутствующих зон, вызвать `FireAlarmService.ApplyAsync`
   для перечисленных.
6. `SaveDeviceInfoAsync` остаётся камерным; снимок панели несёт `Device=null`.

### Состояния, события, тревоги

- `0000_init.sql`: `alarms.source` CHECK + `'fire'`; строки словаря:
  - `FIRE_ALARM` — `#FF0000`, `alarm=true`;
  - `FIRE_PREALARM` — `#FF9900`, `alarm=false`;
  - `FIRE_FAULT` — `#FFC107`, `alarm=false`;
  - `FIRE_PANEL_OFFLINE` — `#FFC107`, `alarm=false`.
  Baseline свёрнут: dev-базу `ta_map` пересоздать; отдельного файла миграции нет.
- `DBAlarm.AlarmSource.Fire = "fire"`.
- `FireStateTranslator`: `quiet(0)`→NORM, `preAlarm(1)`→FIRE_PREALARM, `alarm(2)`→FIRE_ALARM,
  `fault(3)`→FIRE_FAULT; неизвестное/`null` — без изменения; возвращает add/remove/event.
- `AlarmStore`:
  - `RaiseAsync` для `Fire` не ищет определение VmsCfg, не пишет warning об отсутствии и не
    вызывает `SetAlarmStateAsync` (создание и оживление);
  - `NormalAsync` отказывает `Fire`; `NormalFireAsync` ставит `condition_active=false`,
    `cleared_at`, `status=Returned`, пишет `alarm_returned`, **никогда не `closed`**;
  - `CloseAsync` для `Fire` не вызывает `SyncObjectAlarmStateAsync`;
  - `SyncObjectAlarmStateAsync` исключает `Fire` из `stillAlarming`.
- `FireAlarmService`: ключи `fire:alarm:{objectId}`, `fire:prealarm:{objectId}`,
  `fire:fault:{objectId}`; severity critical для alarm, warning для prealarm/fault; идемпотентно,
  один запрос открытых тревог на панель, вызов после транзакции снимка. Переход состояния
  нормализует несовпавшие fire-ключи в `returned`, не закрывая их.
- `DeviceFaultService` не меняется: `source='fault'`, `fault:{objectId}`.
- `FIRE_PANEL_OFFLINE` — состояние + событие смены связи; отдельной тревоги в срезе не заводим.
- Reset панели (`LifeSafetyOperation`) и закрытие тревоги в VMS — **разные операции**: закрытие
  оператором не делает Reset панели, а Reset панели не закрывает строку VMS. Если позже появится
  интеграция Reset, это отдельная операция с правом и аудитом.

### Зеркалирование тревог на географические реплики

Это обязательная часть среза, а не следствие размещения.

- `StatesUpdateService` после `AlarmAggregation.Compute` зеркалирует `alarm_states` канонической
  панели (`part_kind='device'`, `source_kind!='camera'`) на **все** её реплики, у которых есть
  `geo_objects`. Реплики без геометрии (диаграммы) строку не получают; утратившие геометрию —
  теряют строку.
- `alarm` и `children_alarms` копируются как есть. Только `FIRE_ALARM` даёт `alarm=true`; пожар на
  зоне поднимает `children_alarms` панели, и пространство видит его через реплику.
- Отдельный путь обновления: при создании/изменении/удалении фигуры-точки реплики
  (`MapUpdateService.UpdateFigures`, `CreateReplica`) зеркало пересчитывается. Точка, поставленная
  **после** тревоги, обязана сразу показать тревогу, а не ждать следующего изменения состояния.
- Тест: тревога зоны → панель → каждая географическая реплика → пространство; предтревога и
  неисправность не агрегируются.

### Права

- `RightsService.ReferenceAnchorsAsync` возвращает **список** якорей на узел:
  - камера — единственный `camera_placement.is_reference`, как сейчас;
  - не-камерное устройство и его части (зоны) — все географические реплики канонического
    устройства (`objects.owner_id = device.object_id` **и** строка `geo_objects`).
- `AllowedAsync` разрешает узел, если разрешён **любой** якорь (OR): доступ к одному плану с
  панелью открывает саму панель, её состояния и тревоги. Камерная семантика не меняется.
- `GetEffectiveAsync` проверяется тем же тестом: право на пространство должно появляться в
  эффективных правах панели/зоны; если механизм расходится с `AllowedAsync` — расширить его тем же
  якорем, не вводя `device_placement`.
- Реплика на диаграмме без `geo_objects` основанием для доступа не является.

### Контекстные запросы

- `ContextScopeQuery.BuildScope`/`ResolveAsync`: семейство устройства по
  `(source_kind, source_id)` уже тип-нейтрально; ветку `includeDevices` дополнить не-камерными
  географическими репликами (тот же критерий `geo_objects`), не трогая камерную
  `camera_placement.is_reference`.
- `alarmsForNode` и метаданные тревог:
  - `MetadataAsync` отдаёт `source_kind` и общий `device_id`; `CameraId` заполняется **только**
    камере, иначе GUID панели выдаётся за id камеры;
  - `MapAlarm`/`MapMarker` получают `sourceKind`/`deviceId` (не перегружая `cameraId`);
  - для `nodeKind='device'` инспектор показывает тревоги всей семьи устройства (панель + зоны);
  - выбор зоны показывает её собственные тревоги;
  - `ContextScopeQuery` для пространства с панелью включает панель и зоны.

### Карта и GUI

- Панель ставится обычной репликой: `POST /api/map/admin/replicas` + `PUT /api/map/admin/figures`
  с `Point` — ровно то, что делает `createReplicaAt`. Это `geo_objects`, без `camera_placement`.
- `SpaceEditor.onNodeDrop`, `store/mapEditsSlice.ts`, `FiguresLayer.tsx` не меняются:
  `onNodeDrop` уже создаёт реплику для любого node id.
- Фронтенд: `MapNodeKind='device'`, `KIND_ORDER`, `KindIcon`, i18n; **единственное функциональное
  изменение** — поиск в `MapsSidebar` (`NodesTree`): debounce-поле,
  `mapApi.searchDeviceNodes` (`/api/map/objects/search`), draggable-строки с `NODE_DRAG_TYPE`.
  Канонический узел панели в корне, а вкладка Nodes показывает только детей пространства.
- `DevicesList` (камерная палитра) не меняется.

### Удаление

- Администратор удаляет узел панели через `DeleteObjects` → `RemoveSubtreeAsync`.
- Проверить, что уходят: панель, зоны, все реплики (включая точки), `geo_objects`,
  `alarm_states`, `object_states`, события, тревоги, строки `device_node`. Камерные
  `camera_placement`/наблюдения к панели не относятся.
- Не предполагать, что камерный `RemoveCameraAsync` покрывает панель: он собирает связи вручную,
  потому что не все FK каскадные. Если `RemoveSubtreeAsync` чего-то не уносит — точечная очистка
  в общем пути удаления, без `RemoveDeviceAsync`.
- Сценарий: очистить `panels.json`, перезапустить адаптер, удалить узел, перезапустить снова —
  панель не появляется.

## Вехи

### M0. Стенд, спайк, фиксация решения — сделано

См. «Статус». Коммит `4668559d` в локальной ветке (не запушен).

### M1. Пожарный словарь, состояния и тревоги (инертно)

- `0000_init.sql`: CHECK `source='fire'`, четыре строки словаря; `DBAlarm.Fire`.
- `FireStateTranslator`, `AlarmStore` (`NormalFireAsync` и исключения), `FireAlarmService`, DI.
- Тесты: переводчик; fire raise/ack/normal/close; `returned` не `closed`; fire и fault
  сосуществуют; `FIRE_ALARM` — единственный `alarm=true`; все допустимые значения `alarms.source`;
  `FIRE_PANEL_OFFLINE` не агрегируется.

**Таблица переходов fire-тревоги.** Поведение не должно быть случайным следствием `AlarmStore`:

| Событие | Результат |
|---|---|
| `quiet → alarm` | создать активную `source='fire'`, severity critical |
| `alarm → quiet` | `condition_active=false`, `cleared_at`, `status=returned`, **не** `closed` |
| повторный `alarm` до закрытия | второй строки нет: `RaiseAsync` возвращает `Unchanged` |
| `returned → alarm` | та же строка снова `active` — существующая семантика `RaiseAsync`; покрыть тестом |
| оператор закрывает `returned` | `closed`, `false_alarm`/`other` (или acknowledge возвращённой) |
| `alarm` при активном условии | оператор не может закрыть: `CloseAsync` отказывает |
| `fault` вместо `alarm` | `fire:fault`, **не** `fire:alarm`; критической тревоги нет |
| `preAlarm` | `fire:prealarm`, warning; не critical и не агрегируется |

Три механизма не смешивать: `object_state_values` (состояние узла), `alarms` (запись оператору),
`alarm_states` (агрегат дерева). Общую модель тревог сверх необходимого не меняем.

**Готово, когда:** тесты зелёные, камеры не изменились, fire ещё никто не публикует.

### M2. Общий путь устройства, вид узла, права (инертно)

- `EnsureDeviceAsync` + `EnsureMarkerAsync`, DTO снимка, `NodeKindLookup`, `NodeKind.Device`,
  `TreeRules` (каноническая панель — корень), гейты `DeviceEventSubscriber`.
- `EnsureAsync` остаётся камерным; BACnet-сообщение не должно попасть в него даже на короткое
  время: не-камерный `device-event` отбрасывается подписчиком, снимок идёт в `EnsureDeviceAsync`.
  Тест: BACnet-событие не вызывает `ICameraCatalog`.
- `NodeKindLookup` явно: `bacnet` + `part_kind='device'` → `Device`; `bacnet` + `part_kind='zone'`
  → `Part`; камера — как сейчас. Иначе панель станет частью.
- `RightsService.ReferenceAnchorsAsync` — список якорей; `AllowedAsync` OR; `GetEffectiveAsync`
  согласуется тем же якорем.
- Тесты: панель + зоны в корне, имена, идемпотентность; `NodeKind`; запрет перемещения
  канонической панели; право на панель, зоны, тревоги и **все** географические реплики; право на
  одну реплику при отсутствии на другой; диаграммная реплика права не даёт; эффективные права
  совпадают с `AllowedAsync`.

**Готово, когда:** синтетический снимок создаёт панель и зоны; права работают; камерный путь не
изменился.

### M3. Снимок панели, доступность, зеркалирование, контекст

M3 делится на четыре части, чтобы ошибки локализовались:

1. **Идентичность и структура.** `EnsureDeviceAsync` на снимке; имена панели/зон; `present`;
   пропавшая зона — `present=false` и `source='fault'`, без удаления узла; удаление панели
   проверяется отдельно (см. «Удаление»).
2. **Состояния.** `ApplyPanelAsync`: `CONNECTED`/`FIRE_PANEL_OFFLINE`, `reachable`, fire-состояния
   зон, события; восстановление связи снимает только `FIRE_PANEL_OFFLINE` и **не** закрывает
   fire-тревоги и не снимает `FIRE_FAULT`, если панель его всё ещё сообщает.
3. **Тревоги.** `FireAlarmService` после коммита, `AlarmStore`, `FIRE_ALARM`/`FIRE_PREALARM`/
   `FIRE_FAULT`; зеркалирование `alarm_states` панели на все географические реплики;
   пересчёт при создании/изменении/удалении точки и удаление зеркала вместе с геометрией/репликой.
4. **Чтение.** `MetadataAsync` (`CameraId` только камере), `ContextScopeQuery` (ветка
   `includeDevices` для не-камерных гео-реплик), `alarmsForNode` (семья устройства для `device`,
   собственные тревоги для зоны); права.

- Тесты: переходы состояний, потеря/возврат, пропажа зоны, `present` при unreachable; тревога
  зоны → панель → реплика → пространство; точка после тревоги; две реплики в разных пространствах;
  контекст пространства и панели; выдача после перезапуска VmsMap; каскад удаления при активной
  тревоге.

**Готово, когда:** жизненный цикл панели проходит в in-memory/Postgres тестах, включая
зеркалирование и контекстные запросы.

### M4. Сервис VmsBacnet и обвязка

- Проект `dotnet/VmsBacnet` + `dotnet/VmsBacnet.Tests`, Dockerfile, конфигурация без silent
  fallbacks, клиент только на чтение, poller, publisher, healthz.
- `.env`, dev compose + sidecar `profiles: [app]`, launch/tasks, solution.
- `../ta_install`: compose, `.env`, `push-images.sh`, `windows/config/services.json`, пустой
  `init_files/bacnet/panels.json`; симулятор туда не добавляется.
- CI: tests и images.
- Управление (`set`, `reset`, `dcc`) остаётся в `tests/fire-panel`, не в production-клиенте.
- Две записи конфигурации с одинаковыми `network_key` + `device_instance` — ошибка старта, а не
  два poller-а за один канонический узел.

**Ошибки опроса.** Неудача — ошибка транспорта, ошибка чтения обязательного объекта или частично
полученный манифест. Полный снимок не публикуется, если обязательные объекты не прочитаны; одна
нечитаемая зона не делает всю панель offline и не помечает зоны отсутствующими. Счётчик
сбрасывается после полного успешного чтения; после трёх неудач — `reachable=false`. Два уровня:
доступность панели и достоверность отдельной точки; в срезе достаточно правила «нет полного
снимка — нет публикации».

**Порядок снимков.** `epoch` создаётся на старте процесса и один для всех сообщений; `observed_at`
— время **завершения** полного опроса, не его начала. Снимок с более старым `observed_at` не
перезаписывает более новый (`DeviceCursor`). Для BACnet `device-event` не публикуется, поэтому
гонка «снимок против события» в срезе не возникает; тест всё равно проверяет, что устаревший
снимок не затирает новое состояние, и правило остаётся для будущего event-пути.

**Эксплуатация.** Bounded channel ограничивает память при медленном/недоступном брокере; при
заполнении теряется публикация с warning, но следующий полный снимок восстанавливает состояние —
зависания и бесконечного накопления быть не должно. Остановка сервиса корректно завершает текущий
опрос и публикацию.

**Готово, когда:** сервис публикует снимки, VmsMap заводит панель и зоны.

### M5. Стенд и полный набор сценариев

- `panels.json = []` по умолчанию; `panels.bench.json` с `network_key`.
- `fire_panel_bench.py`: `up/provision/alarm/prealarm/fault/reset/outage/point/rights/delete/all`.
- Сквозные проверки: тревога на зоне видна на панели, на точке и в пространстве; предтревога и
  неисправность — нет; потеря/возврат связи; удаление без пересоздания.
- Дополнительно: повторная доставка одного снимка; снимок старше принятого состояния; перезапуск
  VmsMap при работающем адаптере; перезапуск адаптера при активной тревоге; временная ошибка чтения
  одной зоны; восстановление связи не закрывает fire-тревогу; **две географические реплики в разных
  пространствах**; право на одну реплику при отсутствии на другой; удаление панели при активной
  тревоге и при in-flight снимке — запоздавшее сообщение не воскрешает узел.
- Тесты M1–M3 уже в своих вехах; M5 — именно сквозные сценарии на эмуляторе.

**Готово, когда:** `all` зелёный.

### M6. Карта и GUI

- `MapNodeKind='device'`, `KIND_ORDER`, `KindIcon`, i18n.
- Поиск/перетаскивание в `MapsSidebar`; точка через существующий `createReplicaAt`.
- Playwright: найти панель, перетащить, увидеть точку, состояние зоны и тревогу.
- Проверить: панель на карте, её тревога, агрегация в пространстве, зоны в дереве, поиск корневого
  узла, несколько географических реплик, отсутствие изменений в существующих камерных панелях.
  Отдельный `FirePanelMarker` не вводим.

**Готово, когда:** панель ставится из GUI, права с пространства действуют.

### M7. Сквозной прогон, документы, ревью

- `fire_panel_bench.py all`, ручная проверка в GUI.
- Обновить 13 и §4 11 результатами и ограничениями; ревью «камера vs панель».
- Устранить противоречия документов с реализацией: `fire_panel` vs `bacnet`; `device_class` не
  вводится; общее размещение отложено, используется `geo_objects`; адаптер read-only, Reset — не
  часть MVP; обновить архитектурные документы (states/alarms, devices), а не только план.
- После среза 13 переезжает в `legacy/`, сохраняя историю концепции.

## Ограничения среза

- `source_id uuid` непрозрачен; instance не восстановить. `network_key` стабилен, но смена ключа —
  новое устройство.
- Панель в корне, не под сервером.
- У панели нет опорной реплики: право даёт любая географическая реплика (OR), включая план без
  «эталона».
- `FIRE_PANEL_OFFLINE` не агрегируется; отдельной тревоги о потере связи в срезе нет.
- Без COV события видны с точностью до интервала опроса.
- `Present_Value` 0–3 — профиль SME BACnetSim, не универсальная модель BACnet Life Safety; другие
  свойства и состояния не читаются.
- Временная ошибка чтения одной зоны не публикует частичный манифест и не помечает зоны
  отсутствующими; после трёх неудач панель offline.
- Снимок с более старым `observed_at` не перезаписывает новое состояние; `epoch` — на процесс.
- Две записи конфигурации с одинаковыми `network_key` + `device_instance` — ошибка старта.
- Пока панель в конфиге адаптера, удалённый узел пересоздаётся; тест очищает конфигурацию.
- `SUPERVISORY`, `FIRE_TEST`, `faultPreAlarm`, `faultAlarm`, шлейфы, `lsp`-точки, Reset из VMS,
  cause-and-effect и `device_class` — вне среза.
- Настройка адреса/ключей панели — аппаратная конфигурация (файл/env), GUI-путь для неё
  сознательно отсутствует; GUI даёт поиск/размещение и удаление.

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsMap (с `VMS_MAP_TEST_DSN`) и VmsBacnet.
- `docker compose --profile bacnet up -d bacnetsim`; `docker compose --profile app up -d`.
- `python3 tests/fire-panel/fire_panel_bench.py all`.
- Playwright/ручная проверка точки, прав, состояний, тревоги и удаления.
- Перед M1 пересоздать dev-базу `ta_map`: baseline свёрнут, отдельной миграции нет.
