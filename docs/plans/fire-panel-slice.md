# Вертикальный срез второго типа устройства: пожарная панель BACnet

> Ветка `fire-panel-slice` от `master` (`5a5940ea`). Источник —
> [13-fire-alarm-integration.md](../future_plans/13-fire-alarm-integration.md) («Первый эксперимент»
> и «Стенд») и §4 [11-devices.md](../future_plans/11-devices.md).
>
> **Цель.** Панель проходит полный жизненный цикл: обнаружение → канонический узел → зоны как
> части → состояния и события → права → тревоги → точка на карте через `geo_objects` → потеря и
> возврат связи → удаление вместе с частями. Панель остаётся источником истины по пожарной логике;
> VMS наблюдает и отображает, но не становится путём оповещения.

## Сделано

- ☑ M0. Стенд, спайк, фиксация решения. Проверено 2026-12-08: C# `BACnet` 4.0.0 читает панель
  через `RoutedSource=(100,01)`; `Present_Value` — `quiet=0`, `preAlarm=1`, `alarm=2`, `fault=3`;
  `LifeSafetyOperation` reset снимает защёлку (сначала точка, затем зона); `dcc disable` глушит
  BACnet, оставляя HTTP. Драйвер `state/read/set/reset/dcc` работает.
- ☐ M1. Пожарный словарь и тревоги (инертно).
- ☐ M2. Общий путь устройства (инертно).
- ☐ M3. Снимок панели, права, метаданные тревог.
- ☐ M4. Сервис `VmsBacnet` и обвязка.
- ☐ M5. Стенд и драйвер сценариев.
- ☐ M6. Карта и GUI.
- ☐ M7. Сквозной прогон, документы, ревью.

## Решения

| Вопрос | Решение |
|---|---|
| Адаптер | отдельный сервис `VmsBacnet` по образцу `VmsOnvif` |
| `source_kind` | `bacnet` — пространство идентификаторов; `fire_panel` — предметный класс |
| `device_class` | не вводится |
| Зоны | части: `part_kind='zone'`, `part_token` = instance `lsz` |
| Пожарные состояния | `FIRE_ALARM` (critical), `FIRE_PREALARM` (warning), `FIRE_FAULT` |
| Источник тревоги | `alarms.source='fire'` |
| Удаление | администратором через `DeleteObjects`/`RemoveSubtreeAsync` |
| `device-removed` | не вводится |
| Событийный путь | периодический опрос `Present_Value`; COV для `lsp`/`lsz` симулятор отклоняет |

`FIRE_FAULT` — сообщение панели о неисправности зоны; он не подменяет `source='fault'` (пропажа
части из манифеста). Возврат в норму переводит пожарную тревогу в `returned`, но не закрывает её:
защёлка и Reset принадлежат панели, VmsMap своей защёлки не заводит.

## Стенд

- SME BACnetSim v0.8.1, профиль `bacnet` в dev `docker-compose.yml`; в `../ta_install` не едет.
- Проверенная конфигурация: device 1002, virtual network 100, `lsz Zone-101`, две `lsp`, один
  `ai`, router 4194000.
- Виртуальные устройства не отвечают на Who-Is: панель задаётся в конфигурации адаптера, состав
  зон читается из `objectList`.
- Routed `ReadProperty` через DNET=100, DADR=01 требует hop count `0xFF` после DADR.
- Reset — `LifeSafetyOperation`; его посылает драйвер сценариев, не адаптер. Сначала все точки
  переводятся в `quiet`, затем reset получают точки, затем зоны: `Present_Value` защёлкнут, а
  tracking зоны следует `Present_Value` её членов.

## Вехи

### M0. Стенд, спайк, фиксация решения

- Поправить 13 и 11: `source_kind='bacnet'`, `fire_panel` — предметный класс, `device_class` не
  вводится; отдельная пометка об изменении терминологии.
- Профиль `bacnet` в dev compose, конфиг `tests/fire-panel/bacnetsim/config.yaml`, каркас драйвера.
- Спайк `BACnet` 4.0.0: routed address (`RoutedSource=(100, 0x01)`), `objectList`, `objectName`,
  `Present_Value`; при провале — сырой UDP-клиент за тем же интерфейсом.
- Проверить HTTP-сценарии симулятора и reset через сырой BACnet.

**Готово, когда:** выбранный клиент читает панель и зону, драйвер переводит зону в
alarm/prealarm/fault и обратно.

### M1. Пожарный словарь и тревоги (инертно)

- `0000_init.sql`: `alarms.source` + `'fire'`; строки `FIRE_ALARM`/`FIRE_PREALARM`/`FIRE_FAULT`
  (alarm=true только у `FIRE_ALARM`); `DBAlarm.AlarmSource.Fire`.
- `FireStateTranslator`: `quiet(0)`→NORM, `preAlarm(1)`→FIRE_PREALARM, `alarm(2)`→FIRE_ALARM,
  `fault(3)`→FIRE_FAULT; `faultPreAlarm(4)`/`faultAlarm(5)` — будущая работа.
- `AlarmStore`: `Fire` без определения VmsCfg и без `ALARM`-состояния; `NormalAsync` отказывает;
  `NormalFireAsync` → `returned`, никогда `closed`; `SyncObjectAlarmStateAsync` исключает fire.
- `FireAlarmService`: ключи `fire:alarm:{id}`, `fire:prealarm:{id}`, `fire:fault:{id}`.

**Готово, когда:** тесты зелёные, камеры не изменились, fire ещё никто не публикует.

### M2. Общий путь устройства (инертно)

- `DeviceObjectId`: `BacnetSource`, `ZonePart`.
- `DeviceNodeService.EnsureDeviceAsync` — панель в корне + зоны; `EnsureAsync` остаётся камерным;
  общий `EnsureMarkerAsync`.
- `DeviceMessages`: `Name`, `State`, `IsZone`; `NodeKindLookup` → `NodeKind.Device` для
  `part_kind='device' && source_kind!='camera'`; `RightActions.Device`; `TreeRules`; гейт
  `DeviceEventSubscriber`.

**Готово, когда:** синтетический снимок создаёт панель и зоны, камерный путь не изменился.

### M3. Снимок панели, права, метаданные тревог

- `DeviceEventReconciler.ApplyPanelAsync`: `reachable`, `CONNECTED`/`DISCONNECTED`, `present`,
  `FireStateTranslator`, событие журнала, `DeviceFaultService`, `FireAlarmService` после коммита.
- `RightsService.ReferenceAnchorsAsync`: камера — `camera_placement.is_reference`; не-камера — все
  реплики устройства.
- `MapServiceImpl.Alarms.MetadataAsync`: `source_kind`, `CameraId` только камере.

**Готово, когда:** жизненный цикл панели проходит в in-memory/Postgres тестах.

### M4. Сервис VmsBacnet и обвязка

- `dotnet/VmsBacnet`: config без silent fallbacks, `IBacnetPanelClient`, poller (N=3 неудачи →
  `reachable=false`), publisher (один epoch, bounded channel, snake_case), healthz.
- `.env`, dev compose + sidecar `profiles: [app]`, launch/tasks, solution.
- `../ta_install`: compose, `.env`, `push-images.sh`, `windows/config/services.json`,
  `init_files/bacnet/panels.json`; симулятор туда не добавляется.
- CI: tests и images.

**Готово, когда:** сервис публикует снимки, VmsMap заводит панель и зоны.

### M5. Стенд и драйвер сценариев

- `panels.json = []` по умолчанию; `panels.bench.json` для стенда.
- `fire_panel_bench.py`: `up/provision/alarm/prealarm/fault/reset/outage/point/rights/delete/all`.
- Удаление: очистить `panels.json`, перезапустить адаптер, удалить узел, перезапустить снова —
  панель не появляется.

**Готово, когда:** сценарии проходят, включая потерю/возврат связи и удаление без пересоздания.

### M6. Карта и GUI

- `MapNodeKind='device'`, `KIND_ORDER`, `KindIcon`, i18n.
- Поиск/перетаскивание в `MapsSidebar`; точка через существующий `createReplicaAt`;
  `SpaceEditor`/`mapEditsSlice`/`FiguresLayer` не меняются.
- Playwright: найти панель, перетащить, увидеть точку и состояние зоны.

**Готово, когда:** панель ставится на карту из GUI, права с пространства действуют.

### M7. Сквозной прогон, документы, ревью

- `fire_panel_bench.py all`, ручная проверка в GUI.
- Обновить 13 и §4 11: результаты, ограничения, пять состояний vs три, закрытие тревоги,
  `source_id`, права на всех репликах, `ContextScopeQuery`/`alarmsForNode`, отсутствие GUI-настройки
  панели как аппаратной конфигурации.
- Ревью «камера vs панель»; после среза 13 переезжает в `legacy/`.

## Ограничения среза

- `source_id uuid` непрозрачен: BACnet instance не восстановить; дубли за разными
  маршрутизаторами потребуют текстового ключа.
- Панель в корне дерева, не под сервером.
- У панели нет опорной реплики: право даёт любая её реплика, включая картинку на другом плане.
- `DISCONNECTED` уже `alarm=true`: потеря связи агрегируется и красит пространство.
- Без COV события видны с точностью до интервала опроса.
- Пока панель в конфиге адаптера, удалённый узел пересоздаётся; тест обязан очистить конфигурацию.
- `SUPERVISORY`, `FIRE_TEST`, шлейфы, `lsp`-точки, Reset из VMS, cause-and-effect и
  `device_class` — вне среза.

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsMap (с `VMS_MAP_TEST_DSN`) и VmsBacnet.
- `docker compose --profile bacnet up -d bacnetsim`; `docker compose --profile app up -d`.
- `python tests/fire-panel/fire_panel_bench.py all`.
- Playwright/ручная проверка точки, прав, состояний, тревоги и удаления.
- Перед M1 пересоздать dev-базу `ta_map`: baseline свёрнут, отдельной миграции нет.
