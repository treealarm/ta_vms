# Полноценная интеграция BACnet: конфигурация панели из GUI

> Ветка `bacnet-panel-management` от `fire-panel-snapshot-ordering` (`18f3b13f`): она содержит фикс
> порядка снимков, ещё не слитый в `master`. Если к началу работы фикс будет слит, ветку резать от
> `master`.
>
> Источник — ревью UX от 2026-12-08 и зафиксированные решения ниже. Предыдущий этап —
> [fire-panel-slice.md](fire-panel-slice.md): он остаётся завершённым техническим срезом, здесь
> начинается управляемое устройство.
>
> **Цель.** Панель заводится администратором в GUI, хранится в VmsCfg и появляется в дереве сразу
> после сохранения — независимо от того, запущен ли адаптер и отвечает ли панель. Адаптер не знает
> о файле конфигурации и применяет изменения без рестарта. Карта показывает панель в общей палитре
> устройств, а поиск по дереву перестаёт быть единственным способом её найти.

## Решения

| Вопрос | Решение |
|---|---|
| Хранение конфигурации | специализированная таблица `bacnet_panel` в БД **VmsCfg** |
| Источник идентичности | UUIDv5 от `bacnet\|{network_key}\|{device_instance}`, вычисляется и хранится в VmsCfg |
| Первичный ключ | `bacnet_panel.id` = `source_id` канонического узла |
| Уникальность | `(network_key, device_instance)`; `network_key` сам по себе **не** уникален |
| Изменяемость | `network_key` и `device_instance` неизменяемы после создания; имя, DNET, DADR, host, port, enabled редактируются |
| API | gRPC VmsCfg (`List/Upsert/RemoveBacnetPanel`) + REST web_srv |
| Событие конфигурации | `bacnet-config-changed` + версионный ключ `bacnet-config-version` |
| Адаптер | VmsBacnet без собственной БД и без JSON-файла; читает VmsCfg, применяет набор атомарно |
| Страница настройки | Admin → Fire panels, рядом с Admin → Cameras |
| Общее дерево | существующий Admin → Nodes, без изменений |
| Размещение | карта, вкладка Devices: **один** список устройств — камеры и панели — с одним действием размещения |
| Универсальная модель устройств | `device_class`, Device Layer и `device_placement` не вводятся; карта остаётся тип-нейтральной (`objects`, `geo_objects`, состояния, права) |
| Канонический узел и реплики | модель `device_node` + `geo_objects` не меняется |

Почему VmsCfg, а не VmsBacnet: правило проекта — VmsCfg единственный источник конфигурации
(камеры, хранилища, MediaMTX, профили). Конфигурация панели — такая же аппаратная настройка, как
адрес камеры, и должна переживать контейнер адаптера, попадать в бэкап установки и иметь GUI-путь.
Таблица при этом специализированная: никакой общей таблицы устройств и никакой универсальной
модели не появляется.

## 1. Конфигурация в VmsCfg

### Таблица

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

### Слой хранения

`dotnet/VmsCfg/Grpc/BacnetPanelStorage.cs` (по образцу `CameraStorage`/`StorageDb`):

- `ListAsync` — все строки;
- `CreateAsync` — проверяет поля, вычисляет `id`, отклоняет дубликат пары;
- `UpdateAsync` — находит по `id`, **отклоняет** изменение `network_key`/`device_instance`
  (`InvalidOperationException` с внятным текстом), обновляет остальное;
- `RemoveAsync`;
- после каждого успешного write — `BacnetPanelNotifier.NotifyAsync`.

`BacnetPanelNotifier` (по образцу `DeviceSettingsNotifier`): пишет новый `bacnet-config-version` в
state store и публикует `bacnet-config-changed` с `{ "source_id": "..." }`; пустой payload —
«изменилось всё». Событие — сигнал, не состояние: подписчик перечитывает список.

### gRPC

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

В `CfgService`: `ListBacnetPanels`, `UpsertBacnetPanel(BacnetPanel) returns (OperationStatus)`,
`RemoveBacnetPanel(BacnetPanelRequest) returns (OperationStatus)`. `Upsert` с пустым `id` создаёт,
с непустым — правит. Реализация — `BacnetPanelStorage` через `CfgServiceImpl`.

### Тесты VmsCfg

- создание вычисляет `id` и он совпадает с зафиксированным UUIDv5;
- дубликат `(network_key, device_instance)` отклоняется, одинаковый `network_key` с разными
  instance — разрешён;
- `Update` с изменённым `network_key`/`device_instance` отклоняется;
- валидация границ (instance, network, port, address) и пустых полей;
- удаление;
- notifier публикует событие и бампает версию.

## 2. web_srv и Admin → Fire panels

### REST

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

### Страница

- `src/components/fire/FirePanelsPanel.tsx` — `MasterDetailLayout`: список слева, форма справа.
  Кнопка «+» — в `listActions` (правило «контрол рядом с тем, на что действует»).
- Поля формы: `name`, `network_key`, `device_instance`, `network`, `address`, `host`, `port`,
  `enabled`. В режиме редактирования `network_key` и `device_instance` заблокированы с подсказкой
  «удалите и создайте заново, чтобы сменить идентичность».
- Удаление — через `DetailToolbar`, с подтверждением: удаляются конфигурация, узел, зоны, все
  реплики на картах, состояния и тревоги.
- Статус связи в списке: `FIRE_PANEL_UNKNOWN` / `CONNECTED` / `FIRE_PANEL_OFFLINE`. Читается из
  VmsMap существующим путём: `loadVisualStates(ids)` + `useMapLive(mapLiveUrl({ ids }))`, как в
  `NodesAdminPanel`.
- Навигация: `navGroups.ts`, группа `devices`, лист `leaf('fire-panels', 'nav.firePanels',
  '/admin')` между `cameras` и `onvif-settings`; маршрут в `AdminView.tsx`.
- i18n: ключи `nav.firePanels`, `firePanels.*` во всех локалях (`en`, `ru`, `de`, `es`, `zh`).
- Vitest: блокировка полей идентичности в edit, валидация формы, рендер статусов, подтверждение
  удаления.

## 3. VmsBacnet без файла конфигурации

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

## 4. VmsMap: конфигурация создаёт устройство

### Каталог

`dotnet/VmsMap/Clients/BacnetPanelCatalog.cs` (+ `IBacnetPanelCatalog`): gRPC `ListBacnetPanels`,
кэш со **версионным ключом** `bacnet-config-version` (по образцу `DeviceSettingsCache` и
`RightsService.EnsureFreshAsync`): проверка ключа не чаще раза в несколько секунд, TTL как
запасной путь. Это важно, потому что VmsMap реплицируется, а pub/sub доставляет событие только
одной реплике.

### Синхронизация

`BacnetPanelResyncService` (BackgroundService, по образцу `StartupResyncService`) и
`BacnetPanelChangeSubscriber` (topic `bacnet-config-changed`):

- на старте и по событию — прочитать каталог, для каждой панели вызвать
  `EnsureDeviceAsync(BacnetSource, id, name, parts: [])`;
- канонический узел создаётся **сразу**, зоны — позже из манифеста;
- новая панель получает состояние `FIRE_PANEL_UNKNOWN` (см. ниже);
- панели, которых больше нет в конфигурации, удаляются через `RemoveSubtreeAsync([canonicalId])`:
  уходят узел, зоны, все реплики (`owner_id`), `geo_objects`, состояния и тревоги каскадом;
- `RemoveUnknown` для `source_kind='bacnet'`, `part_kind='device'` — как у камер.

### Имя

Имя из конфигурации — главное. `EnsureDeviceAsync` получает `name`; `null` означает «не
переименовывать существующий узел». Снимок передаёт `name: null` для канонической панели (зоны
по-прежнему именуются из манифеста), синхронизация конфигурации передаёт имя из строки. Так
`objectName` панели не перетирает имя, заданное администратором.

### Гейт снимка

`ApplyPanelAsync` перед работой проверяет каталог: панели нет в конфигурации → снимок
отбрасывается с debug-логом. Это закрывает два случая: удалённую панель не воскрешает
запоздавший снимок, а снимок неизвестной панели не создаёт узел в обход конфигурации. Если
каталог временно недоступен, снимок отбрасывается (следующий опрос придёт через интервал); это
осознанный выбор в пользу конфигурации как источника истины.

### Состояния связи

В словарь `object_state_descriptions` добавляется `FIRE_PANEL_UNKNOWN` (`#808080`, `alarm=false`,
«Connection unknown»). Три состояния панели:

| Состояние | Когда |
|---|---|
| `FIRE_PANEL_UNKNOWN` | узел создан из конфигурации, достоверных данных о связи ещё нет |
| `CONNECTED` | последний снимок `reachable=true` |
| `FIRE_PANEL_OFFLINE` | последний снимок `reachable=false` **или** снимков нет дольше порога |

Имя `FIRE_PANEL_UNKNOWN`, а не голый `UNKNOWN`: состояние принадлежит панели, а не объявляет
общий смысл для всех устройств.

`PanelPresenceSweep` (BackgroundService, по образцу `CameraPresenceSweep`): раз в интервал читает
канонические строки `bacnet`, у которых `last_observed_at` старше порога, и ставит
`FIRE_PANEL_OFFLINE`. Без этого остановленный адаптер оставил бы панель навсегда `CONNECTED` с
последнего снимка — событие о потере связи ему отправить некому. Порог — именованная константа
(например, три минуты) с комментарием; интервал опроса адаптера по умолчанию 10 секунд, порог
должен быть заметно больше трёх неудачных опросов. Свежий снимок снимает `FIRE_PANEL_OFFLINE`
и `FIRE_PANEL_UNKNOWN`, ставит `CONNECTED`.

`reachable` и `present` сохраняют прежний смысл; `FIRE_PANEL_OFFLINE` — по-прежнему не тревога.

### Удаление

Удаление конфигурации — полноценное удаление устройства. Проверить, что уходят: канонический
узел, зоны, реплики (включая точки), `geo_objects`, `alarm_states`, `object_states`, события,
тревоги, строки `device_node`. Запоздавший снимок после удаления узел не восстанавливает (гейт).

### Тесты VmsMap

- панель из конфигурации создаёт узел без единого снимка, имя из конфигурации, состояние
  `FIRE_PANEL_UNKNOWN`;
- снимок `objectName` не переименовывает узел, имя конфигурации переименовывает;
- событие конфигурации добавляет, переименовывает, удаляет; удаление уносит зоны и реплики;
- снимок незаконфигурированной панели отбрасывается; запоздавший снимок после удаления не
  воскрешает узел;
- `reachable=false` → `FIRE_PANEL_OFFLINE`, online → `CONNECTED`, watchdog по устаревшему
  `last_observed_at` → `FIRE_PANEL_OFFLINE`; online снимает оба;
- права и зеркалирование тревог на реплики не изменились;
- версионный ключ: реплика, не получившая событие, видит изменение после `EnsureFreshAsync`.

## 5. Карта: один список устройств, тип-нейтральная карта

Здесь действует не только «как у камер», но и план унификации
([11-devices.md §3–4](../future_plans/legacy/11-devices.md)): карта знает только `objects`,
`geo_objects`, состояния и права; тип устройства меняет источник конфигурации, боковую таблицу
размещения и маркер, но не сам путь до карты. Панель — второй пример после камеры, и её срез
показал: точечному устройству боковая таблица не нужна, достаточно реплики с `geo_objects`.

- **Палитра — один список, а не «камеры + отдельная секция панелей».** `DevicesList` остаётся
  списком устройств: камеры группируются по серверам, панели попадают в существующую группу
  «без сервера» (у них нет серверной идентичности). Строка одна по смыслу: иконка вида, имя,
  состояние, «размещено здесь / не размещено», раскрываемые части. Для панели части — зоны.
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
  на панели и не заменяется сейчас на `device_placement`: у панели нет ни наведения, ни сектора,
  и общая таблица только ради одной точки была бы угадыванием. Миграция `camera_placement` →
  `device_placement` остаётся следующим шагом плана унификации и делается, когда появится тип с
  собственной геометрией (радар); интерфейс палитры и действия уже тип-нейтральны, поэтому
  миграция не потребует менять UX.
- **Дерево.** Отдельного списка устройств не появляется: канонические узлы панелей уже видны в
  Admin → Nodes (`NodeKind.Device`), зоны — как части. Поиск там остаётся для больших деревьев,
  но перестаёт быть обязательным способом найти панель.
- Playwright: панель видна в палитре без поиска и ставится тем же действием, что камера;
  показывает состояние; при остановленном адаптере узел остаётся в дереве и в палитре с
  `FIRE_PANEL_OFFLINE`.

## 6. Стенд, установка, документы

- `tests/fire-panel`: `panels.json` и `panels.bench.json` удаляются; `provision` создаёт панель
  через `POST /api/bacnet/panels`, `delete` — через `DELETE` и проверяет, что узла больше нет;
  `compose.bench.yml` больше не монтирует файл; README описывает новый путь.
- `docker-compose.yml`: убрать `BACNET_PANELS_FILE` и volume; `.vscode/launch.json`,
  `../ta_install/.env` и compose, `../ta_install/init_files/bacnet/` — убрать файл; добавить
  `DAPR_CFG_APP_ID` туда, где запускается VmsBacnet.
- `docs/future_plans/13-fire-alarm-integration.md`: «Первый эксперимент» дополняется — панель
  теперь управляемое устройство; конфигурация живёт в VmsCfg.
- `docs/plans/fire-panel-slice.md`: ограничение «GUI-путь для настройки отсутствует» помечается
  как снятое этим планом.
- GUI-путь есть у каждой новой возможности (правило проекта), поэтому отдельной записи в
  `docs/future_plans/` не требуется.

## Вехи

### M1. VmsCfg: таблица, хранение, RPC, событие

Таблица в baseline, `BacnetIdentity` (перенос с сохранением значений), `BacnetPanelStorage`,
`BacnetPanelNotifier`, три RPC, тесты.

**Готово, когда:** тесты зелёные, `id` совпадает с прежним UUIDv5, дубликат и смена идентичности
отклоняются, событие публикуется.

### M2. web_srv и страница Fire panels

Контроллер, DTO, тесты; страница, навигация, i18n, vitest; статус связи из VmsMap.

**Готово, когда:** администратор создаёт, правит, отключает и удаляет панель из браузера; поля
идентичности в edit заблокированы; удаление предупреждает о каскаде.

### M3. VmsBacnet: конфигурация из VmsCfg

gRPC-клиент, стартовые ретраи, подписка, атомарная замена, удаление файла и env, обновление
compose/launch/ta_install, тесты.

**Готово, когда:** панель, созданная через REST, начинает опрашиваться без рестарта; удалённая
перестаёт; `BACNET_PANELS_FILE` нигде не осталось; VmsBacnet поднимается при недоступном VmsCfg.

### M4. VmsMap: конфигурация → дерево

Каталог с версионным ключом, resync и подписчик, `EnsureDeviceAsync` из конфигурации,
`FIRE_PANEL_UNKNOWN`, политика имени, гейт снимка, удаление, тесты.

**Готово, когда:** узел появляется без снимка и без адаптера; удаление конфигурации уносит
поддерево; запоздавший снимок ничего не воскрешает.

### M5. Watchdog свежести

`PanelPresenceSweep`, три состояния, тесты перехода online/offline/unknown.

**Готово, когда:** остановка адаптера переводит панель в `FIRE_PANEL_OFFLINE` за порог, возврат
адаптера — в `CONNECTED`.

### M6. Карта

Единый список устройств в палитре (камеры по серверам + панели в группе «без сервера»),
`pendingNode`, размещение реплики панели, Playwright.

**Готово, когда:** панель находится в общем списке и ставится на карту тем же действием, что
камера, без поиска; состояние видно; карта не получила камерной геометрии для панели.

### M7. Стенд, документы, ревью

`fire_panel_bench.py all` через REST-провижининг, полный сквозной прогон, обновление документов,
ревью «камера vs панель», при необходимости — `legacy/` для 13.

**Готово, когда:** `all` зелёный, Playwright-проверка пройдена, документы не противоречат коду.

## Ограничения

- Идентичность панели неизменяема: смена `network_key`/`device_instance` — удаление и создание
  заново (новый узел, новая история).
- `source_id` непрозрачен; BACnet instance из него не восстановить.
- Панель — корневой узел, не под сервером.
- Опрос остаётся периодическим; COV и BACnet event не входят.
- Порог watchdog — константа карты; при экстремально большом интервале опроса его нужно
  пересмотреть (записать в комментарии и README).
- VmsBacnet остаётся одним экземпляром на установку; несколько реплик дали бы двойную
  публикацию снимков.
- Существующая панель из старого `panels.json` после обновления не опрашивается, пока её не
  добавят через GUI; `source_id` при повторном добавлении совпадёт, поэтому узел и история
  сохранятся.
- `enabled=false` не опрашивается; узел остаётся и показывает `FIRE_PANEL_OFFLINE`.
- Универсальная модель устройств, `device_class`, Device Layer и общий `RemoveDeviceAsync` не
  вводятся. `device_placement` не вводится сейчас: панели достаточно реплики с `geo_objects`,
  а миграция `camera_placement` остаётся следующим шагом плана унификации — после типа с
  собственной геометрией (радар).

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsCfg, VmsBacnet, VmsMap (с `VMS_MAP_TEST_DSN`)
  и web_srv.
- Фронтенд: `npm test` (vitest) и `tsc`.
- `docker compose --profile bacnet up -d bacnetsim`; dev-стек; `python3
  tests/fire-panel/fire_panel_bench.py all`.
- Playwright: Admin → Fire panels (создание/правка/удаление), палитра карты, дерево при
  остановленном адаптере.
- Dev-база `ta_map`/`ta_cfg` пересоздаётся: baseline VmsCfg меняется, отдельного файла миграции
  нет.
