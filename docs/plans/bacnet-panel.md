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
  снимает защёлку, `dcc disable` глушит BACnet, оставляя HTTP. Подтверждён только SME BACnetSim
  v0.8.1: настоящая панель, другой вендор, COV и BACnet alarm/event не проверялись.
- ☑ **M1. Пожарный словарь, состояния, тревоги.** `source='fire'`, четыре строки словаря,
  `FireStateTranslator`, `FireAlarmService`, `NormalFireAsync`; возврат — `returned`, не `closed`.
- ☑ **M2. Общий путь устройства, вид узла, права.** `EnsureDeviceAsync`, `NodeKind.Device`/`Part`,
  `TreeRules`, права через географические реплики с OR и согласование с `GetEffectiveAsync`.
- ☑ **M3. Снимок, доступность, зеркалирование, контекст.** `ApplyPanelAsync`,
  `FIRE_PANEL_OFFLINE`, зеркалирование `alarm_states` на гео-реплики и пересчёт при записи фигуры,
  `ContextScopeQuery`, `source_kind`/`device_id` в метаданных; postgres-тесты.
- ☑ **M4. Сервис `VmsBacnet`.** Читает зоны через маршрутизатор симулятора, публикует снимок через
  Dapr, VmsMap заводит панель и зоны; обвязка compose/sidecar/`.env`/launch/solution/CI/`../ta_install`.
- ☑ **M5. Стенд.** `provision`, `alarm`, `prealarm`, `fault`, `point`, `rights`, `outage`,
  `delete` и сквозной `all` — зелёные.
- ☑ **M6. Карта и GUI среза.** Поиск в `MapsSidebar` находит панель, перетаскивание создаёт
  реплику с точкой, пространство видит тревогу, `nodeKind='device'` во всех пяти локалях.
- ☑ **M7. Документы, ревью, `legacy/`.** 11 §4, `maps/devices.md`, `maps/states-and-alarms.md`
  обновлены; 13 перенесён в `future_plans/legacy/`; ревью «камера vs панель» поведения камерных
  веток не изменило.
- ☑ **Второе ревью (2026-12-08).** `GetVisibleNodesAsync` получил якоря панели на её гео-реплики;
  `ContextScopeQuery` требует `geo_objects` в обеих ветках; publisher сообщает о потерянном
  снимке; пустой `objectList`/`Present_Value` — неудачный проход; снимки упорядочены по курсору
  панели. `VmsMap.Tests` — 732 зелёных, `VmsBacnet.Tests` — 21, стенд `all` зелёный.

### Часть II. Управляемое устройство — план

- ☐ **M8.** VmsCfg: таблица, хранение, RPC, событие.
- ☐ **M9.** web_srv и Admin → Fire panels.
- ☐ **M10.** VmsBacnet: конфигурация из VmsCfg, без файла и рестарта.
- ☐ **M11.** VmsMap: конфигурация создаёт канонический узел.
- ☐ **M12.** Watchdog свежести и четыре состояния связи.
- ☐ **M13.** Карта: единый список устройств в палитре.
- ☐ **M14.** Стенд, установка, документы, ревью.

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
| Пожарные состояния | `FIRE_ALARM`, `FIRE_PREALARM`, `FIRE_FAULT`, `FIRE_PANEL_OFFLINE`, с M12 `FIRE_PANEL_UNKNOWN` и `FIRE_PANEL_DISABLED` |
| Состояния связи | `FIRE_PANEL_UNKNOWN` (данных ещё нет) / `CONNECTED` / `FIRE_PANEL_OFFLINE` (нет ответа или свежих снимков) / `FIRE_PANEL_DISABLED` (опрос отключён администратором) |
| Поколение конфигурации | `bacnet_panel.generation` — новый UUID при создании; снимок несёт его, VmsMap отбрасывает снимок другого поколения |
| Актуальность настроек | `bacnet_panel.config_revision` растёт при каждом обновлении; снимок несёт его, адаптер и VmsMap отбрасывают результат опроса старой настройки |
| Периодическая сверка | событие — быстрый путь; VmsMap раз в минуту сверяет версию и раз в пять минут делает полную сверку; все запуски reconcile сериализованы |
| Начало наблюдения | `bacnet_panel.created_at`; watchdog считает свежесть как `COALESCE(last_observed_at, created_at)` |
| Миграции | baseline `0000_init.sql` зафиксирован 2026-12-08: изменения — новыми файлами `0001_*.sql` в VmsCfg и VmsMap |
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

## Часть I: инварианты, которые Часть II не ломает

Полное описание устройства и пожарных состояний — в [maps/devices.md](../maps/devices.md) и
[states-and-alarms.md](../maps/states-and-alarms.md).

- **Идентичность и дерево.** `source_id` — UUIDv5 от `bacnet|{network_key}|{device_instance}`;
  `network` (DNET) — только маршрутизация. Панель — корневой узел (`part_kind='device'`), зона —
  `part_kind='zone'`, `part_token` = instance `lsz`. `TreeRules` не пускает канонический
  не-камерный узел под пространство/план; реплика (`owner_id != null`) свободна.
- **Снимок.** `ApplyPanelAsync` — единственный обработчик. Сначала валидация частей и курсор
  панели (устаревший снимок не переименовывает и не меняет состояние связи), затем
  `EnsureDeviceAsync`, одна транзакция `reachable`/`present`/состояний, после коммита — снятие
  fire-состояний у пропавших зон и `FireAlarmService.ApplyAsync`. `observed_at` — время завершения
  полного опроса; более старый снимок не перезаписывает новый. `Reachable=false` не трогает
  `present` зон и не закрывает тревоги.
- **Тревоги.** Возврат в норму — `returned`, не `closed`; `CloseAsync` для `Fire` не
  синхронизирует `alarm_states`. `StatesUpdateService` зеркалирует `alarm_states` канонической
  панели на все её гео-реплики и пересчитывает при записи фигуры, поэтому точка, поставленная
  после тревоги, показывает её сразу.
- **Права и контекст.** Якоря — все географические реплики панели с `geo_objects`, доступ по
  любой (OR); `GetVisibleNodesAsync` и `GetEffectiveAsync` строят те же якоря. `ContextScopeQuery`
  — семейство по `(source_kind, source_id)`. `MetadataAsync` отдаёт `source_kind` и `device_id`;
  `CameraId` заполняется только камере.
- **Адаптер.** `PanelPoller` — периодический опрос, три неудачи → `reachable=false`;
  `DeviceSnapshotPublisher` — один epoch, bounded channel (`DropWrite` + `itemDropped`), остановка
  досылает очередь. Не-камерный `device-event` отбрасывается; панельный снимок идёт в
  `ApplyPanelAsync`.

## Часть II: управляемое устройство

### 1. Конфигурация в VmsCfg (M8)

В **новом** файле `dotnet/VmsCfg/Grpc/migrations/0001_bacnet_panel.sql`: baseline `0000_init.sql`
зафиксирован 2026-12-08 и не трогается.

```sql
-- Пожарные панели BACnet: аппаратная конфигурация интеграции, не универсальный реестр устройств.
-- network_key — логическая идентичность, а не номер BACnet-сети. Пара (network_key,
-- device_instance) неизменяема, id выводится из неё. generation отличает жизненные циклы одной
-- идентичности; config_revision — актуальность настроек; created_at — начало наблюдения.
CREATE TABLE bacnet_panel (
  id              uuid        PRIMARY KEY,
  generation      uuid        NOT NULL,
  config_revision bigint      NOT NULL DEFAULT 1,
  network_key     text        NOT NULL,
  name            text        NOT NULL,
  device_instance integer     NOT NULL,
  network         integer     NOT NULL,
  address         text        NOT NULL,
  host            text        NOT NULL,
  port            integer     NOT NULL DEFAULT 47808,
  enabled         boolean     NOT NULL DEFAULT true,
  created_at      timestamptz NOT NULL DEFAULT now(),
  UNIQUE (network_key, device_instance),
  CHECK (config_revision > 0),
  CHECK (char_length(network_key) BETWEEN 1 AND 64),
  CHECK (network_key ~ '^[A-Za-z0-9._:-]+$'),
  CHECK (device_instance BETWEEN 0 AND 4194302),
  CHECK (network BETWEEN 1 AND 65534),
  CHECK (port BETWEEN 1 AND 65535)
);
```

- `id` — UUIDv5 тем же алгоритмом и в том же пространстве имён, что
  `dotnet/VmsBacnet/BacnetIdentity.cs`, и **переносится в VmsCfg**
  (`dotnet/VmsCfg/Grpc/BacnetIdentity.cs` + тест на фиксированные значения): реализация остаётся
  единственной, существующие узлы в `ta_map` совпадают по `source_id`.
- `generation` — новый UUID при создании, при обновлении не меняется: панель, удалённую и
  созданную заново с той же парой, отличает от предыдущего жизненного цикла.
- `config_revision` — с 1, растёт только при реальном изменении настроек (имя, DNET, DADR, host,
  port, enabled); no-op его не двигает. Это актуальность настроек, не поколение: результат
  опроса, начатого до правки, не должен быть принят после неё.
- `created_at` — начало наблюдения для панели, у которой `last_observed_at` ещё `NULL`.
- `network_key`: обрезаются пробелы, пустая строка запрещена, регистр значим (`net10` ≠
  `Net10`), допустимы ASCII-буквы, цифры, `.`, `_`, `-`, `:`; длина 1–64. То же закреплено
  CHECK-ами; API нормализует и отвечает понятной ошибкой.
- `address` — DADR в hex (`"01"`), проверяется как чётная hex-строка. `enabled=false` — панель
  не опрашивается, узел и реплики остаются, видимое состояние — `FIRE_PANEL_DISABLED`.

`BacnetPanelStorage` (по образцу `CameraStorage`/`StorageDb`): `ListAsync`, `CreateAsync`
(нормализация и валидация, `id`, новый `generation`, `config_revision = 1`, `created_at = now()`,
отказ на дубликат пары), `UpdateAsync` (по `id`, **отклоняет** смену
`network_key`/`device_instance`, `generation` не трогает, `config_revision` увеличивает только при
реальном изменении), `RemoveAsync`. Присланные клиентом серверные поля игнорируются. Валидация
живёт в хранилище, поэтому инварианты проверяются и на in-memory провайдере, где CHECK-и не
действуют. После каждого успешного write — `BacnetPanelNotifier.NotifyAsync`.

`BacnetPanelNotifier` (по образцу `DeviceSettingsNotifier`) пишет новый `bacnet-config-version` в
state store и публикует `bacnet-config-changed` с `{ "source_id": "..." }`; пустой payload —
«изменилось всё». Событие — сигнал, не состояние: подписчик перечитывает список.

В `proto/vms_cfg.proto`:

```proto
message BacnetPanel {
  string id = 1;                 // назначен сервером, при создании пуст
  string generation = 2;         // назначен сервером, меняется только при создании
  uint64 config_revision = 3;    // растёт при каждом обновлении настроек
  google.protobuf.Timestamp created_at = 4;
  string name = 5;
  string network_key = 6;
  uint32 device_instance = 7;
  uint32 network = 8;            // DNET
  string address = 9;            // DADR, hex
  string host = 10;
  uint32 port = 11;
  bool   enabled = 12;
}
message ListBacnetPanelsRequest {}
message ListBacnetPanelsResponse { repeated BacnetPanel panels = 1; }
message BacnetPanelRequest { string id = 1; }
message UpsertBacnetPanelResponse {
  OperationStatus status = 1;
  BacnetPanel panel = 2;         // сохранённая строка: id и generation назначены сервером
}
```

`CfgService`: `ListBacnetPanels`, `UpsertBacnetPanel` (пустой `id` — создать, непустой — править;
ответ несёт сохранённую строку, поэтому и gRPC-клиент, и `POST`/`PUT` получают `id` и `generation`
сразу), `RemoveBacnetPanel`. Реализация — `BacnetPanelStorage` через `CfgServiceImpl`.

**Тесты:** серверные `id`/`generation`/`config_revision = 1` при создании, `id` совпадает с
зафиксированным UUIDv5; дубликат пары отклоняется, тот же `network_key` с разными instance
разрешён; смена идентичности отклоняется, `generation` не меняется, no-op update не двигает
`config_revision`; нормализация `network_key` и CHECK-и на уровне БД (и на in-memory, где их
нет); границы и пустые поля; `created_at` не меняется; удаление и повторное создание дают новый
`generation` при том же `id`; notifier публикует событие и бампает версию.

**Готово, когда:** тесты зелёные, `Upsert` возвращает серверные `id`, `generation` и
`config_revision`, `id` совпадает с прежним UUIDv5, дубликат и смена идентичности отклоняются,
`config_revision` растёт при обновлении, `network_key` нормализуется и запирается CHECK-ами,
`created_at` не меняется, событие публикуется.

### 2. web_srv и Admin → Fire panels (M9)

`BacnetPanelsController` в `dotnet/web_srv.Server/Controllers/`, `[Authorize(Policy =
AuthPolicies.AdminOnly)]`, `Route("api/bacnet/panels")`, клиент `CfgService` (зарегистрирован в
`Program.cs`):

- `GET /api/bacnet/panels` → список;
- `POST /api/bacnet/panels` → создать (id в теле игнорируется), ответ — сохранённая панель;
- `PUT /api/bacnet/panels/{id}` → изменить, ответ — сохранённая панель; несовпадение
  `network_key`/`device_instance` → `400` «identity is immutable»;
- `DELETE /api/bacnet/panels/{id}` → удалить.

DTO — `BacnetPanelDto` в `web_srv.Types`; ошибки `OperationStatus` → `400` с `error`, как в
`StorageController`.

Страница `src/components/fire/FirePanelsPanel.tsx` — `MasterDetailLayout`: список слева, форма
справа, «+» в `listActions` (правило «контрол рядом с тем, на что действует»). Поля: `name`,
`network_key`, `device_instance`, `network`, `address`, `host`, `port`, `enabled`; в режиме
редактирования идентичность заблокирована с подсказкой «удалите и создайте заново». Удаление —
через `DetailToolbar`, с подтверждением каскада: конфигурация, узел, зоны, реплики, состояния и
тревоги.

Статус связи в списке — четыре состояния из VmsMap существующим путём:
`loadVisualStates(ids)` + `useMapLive(mapLiveUrl({ ids }))`, как в `NodesAdminPanel`.

Навигация: `navGroups.ts`, группа `devices`, лист `leaf('fire-panels', 'nav.firePanels', '/admin')`
между `cameras` и `onvif-settings`; маршрут в `AdminView.tsx`. i18n: `nav.firePanels`,
`firePanels.*` во всех локалях (`en`, `ru`, `de`, `es`, `zh`). Vitest: блокировка полей
идентичности в edit, валидация формы, рендер статусов, подтверждение удаления.

**Готово, когда:** администратор создаёт, правит, отключает и удаляет панель из браузера; поля
идентичности в edit заблокированы; удаление предупреждает о каскаде.

### 3. VmsBacnet без файла конфигурации (M10)

- `dotnet/VmsBacnet/VmsBacnet.csproj`: `Protobuf Include="..\..\proto\vms_cfg.proto"
  GrpcServices="Client"`, пакеты `Google.Protobuf`, `Grpc.Tools`; клиент —
  `DaprClient.CreateInvocationInvoker(cfgAppId)`, как в VmsMap.
- Новый обязательный env — `DAPR_CFG_APP_ID` (в `.env` уже есть, добавить в launch-конфиги
  VmsBacnet). Удалить `BACNET_PANELS_FILE` из `Program.cs`, `.env`, `docker-compose.yml`,
  `.vscode/launch.json`, `../ta_install/.env`, compose и `init_files/bacnet/panels.json`.
- `PanelConfig` остаётся DTO, но приходит из gRPC; `id` берётся из конфигурации, `BacnetIdentity`
  адаптеру больше не нужен.
- `BacnetPanelConfigSource`: стартовое чтение с ретраями (VmsCfg недоступен — публиковать нечего,
  но сервис не падает), подписка на `bacnet-config-changed`, периодическое перечитывание как
  страховка. **Атомарная замена**: новый список валидируется целиком и только затем подменяет
  текущий; ошибка чтения оставляет старый. Новый набор — со **следующего** цикла опроса.
- `PanelPoller` берёт **один неизменяемый снимок** набора на цикл; счётчики неудач — по
  `source_id`, записи удалённых забываются; `enabled=false` не опрашивается.
- Снимок несёт `source_id`, `generation` и `config_revision` (поля в `DeviceSnapshotPayload` и
  `DeviceSnapshotMessage`). Перед публикацией адаптер сверяет панель с **текущим** набором: нет
  панели, `enabled=false`, другой `generation` или `config_revision` — результат отбрасывается.
  Первая защита от запоздавшего снимка; вторая — гейт VmsMap.

**Тесты:** старт без VmsCfg (ретраи, без паники), событие подменяет набор, новый набор вступает
со следующего цикла, удалённая/отключённая не опрашивается, ошибка чтения не оставляет половину
набора, payload несёт id/generation/config_revision, снимок панели, удалённой посреди цикла, не
публикуется, снимок старого поколения после повторного создания отбрасывается, снимок, начатый
до смены адреса или выключения, не публикуется.

**Готово, когда:** панель, созданная через REST, опрашивается без рестарта; удалённая перестаёт;
снимок изменённой посреди цикла панели не публикуется; `BACNET_PANELS_FILE` нигде не осталось;
VmsBacnet поднимается при недоступном VmsCfg.

### 4. VmsMap: конфигурация создаёт устройство (M11, M12)

**Каталог.** `Clients/BacnetPanelCatalog.cs` (+ `IBacnetPanelCatalog`): gRPC `ListBacnetPanels`,
кэш с **версионным ключом** `bacnet-config-version` (по образцу `DeviceSettingsCache` и
`RightsService.EnsureFreshAsync`): проверка ключа не чаще раза в несколько секунд, TTL — запасной
путь. Это важно, потому что VmsMap реплицируется, а pub/sub доставляет событие только одной
реплике. Каталог отдаёт `id`/`name`/`enabled`, `generation`, `config_revision`, `created_at`.

**Синхронизация.** `BacnetPanelResyncService` (BackgroundService, по образцу
`StartupResyncService`) и `BacnetPanelChangeSubscriber` (topic `bacnet-config-changed`): на старте и
по событию — прочитать каталог и для каждой панели вызвать
`EnsureDeviceAsync(BacnetSource, id, name, parts: [])`. Канонический узел создаётся сразу, зоны —
позже из манифеста; новая панель — `FIRE_PANEL_UNKNOWN`, отключённая — `FIRE_PANEL_DISABLED`.
Панели, которых больше нет в конфигурации, удаляются через `RemoveSubtreeAsync([canonicalId])`:
уходят узел, зоны, все реплики, `geo_objects`, состояния и тревоги. `RemoveUnknown` — для
`source_kind='bacnet'`, `part_kind='device'`.

**Периодическая сверка.** Событие — быстрый путь, но не единственный: потерянная публикация или
реплика, её не увидевшая, оставили бы дерево без панели. Поэтому сервис раз в минуту читает
`bacnet-config-version` и при сдвиге перечитывает каталог; раз в пять минут делает полную сверку
**независимо** от версии (запись версии тоже может не дойти). Все три источника — старт, событие
и тик — проходят через **один сериализованный reconcile** (`SemaphoreSlim` или канал запросов):
несколько событий подряд схлопываются в «перечитай актуальный список», а не очередь устаревших
операций. Reconcile идемпотентен и пишет только расхождения.

**Имя.** Имя из конфигурации — главное. `EnsureDeviceAsync` получает `name`; `null` — «не
переименовывать существующий узел». Снимок передаёт `name: null` для канонической панели (зоны
по-прежнему именуются из манифеста), синхронизация конфигурации — имя из строки. Так `objectName`
панели не перетирает имя, заданное администратором.

**Гейт снимка.** `ApplyPanelAsync` перед работой проверяет каталог: панели нет, каталог временно
недоступен, `enabled=false`, `generation` или `config_revision` не совпадают — снимок
отбрасывается с debug-логом. Это закрывает удалённую панель (запоздавший снимок не воскрешает
узел), неизвестную панель (узел не создаётся в обход конфигурации) и результат опроса старой
настройки. `source_id` одного поколения недостаточно: после удаления узел и курсоры исчезают, и
запоздавший снимок выглядел бы как первый снимок новой панели. Сценарий «удалить → создать заново
с той же парой → приходит снимок предыдущего жизненного цикла» покрывается отдельным тестом,
включая случай, когда тот снимок уже был принят до удаления: он не должен сдвинуть курсор новой
панели.

**Состояния связи (M12).** В `object_state_descriptions` (новый файл
`VmsMap/Grpc/migrations/0001_bacnet_panel_states.sql`) добавляются `FIRE_PANEL_UNKNOWN`
(`#808080`, «Connection unknown») и `FIRE_PANEL_DISABLED` (`#808080`, «Polling disabled»); обе
`alarm=false`:

| Состояние | Когда |
|---|---|
| `FIRE_PANEL_UNKNOWN` | узел создан из конфигурации, достоверных данных о связи ещё нет; либо панель включили заново |
| `CONNECTED` | последний снимок `reachable=true` |
| `FIRE_PANEL_OFFLINE` | последний снимок `reachable=false` **или** снимков нет дольше порога |
| `FIRE_PANEL_DISABLED` | администратор отключил опрос (`enabled=false`) |

`OFFLINE` и `DISABLED` — разные факты: «хотели опросить, но не смогли» и «опрос сознательно
выключен»; показывать отключённую как неисправную значит сообщать о проблеме, которой нет.
Синхронизация ставит `DISABLED` сразу при `enabled=false` и снимает его при включении, возвращая
`UNKNOWN` до первого успешного снимка. `PanelPresenceSweep` (BackgroundService, по образцу
`CameraPresenceSweep`) раз в интервал читает канонические строки `bacnet` и ставит
`FIRE_PANEL_OFFLINE`, когда снимков нет дольше порога; отключённые панели пропускает. Свежесть
считается как `COALESCE(last_observed_at, config.created_at)`: иначе панель без единого снимка
навсегда осталась бы в `UNKNOWN`. Порог — именованная константа (например, три минуты) заметно
больше трёх неудачных опросов при интервале 10 секунд. Свежий снимок снимает
`OFFLINE`/`UNKNOWN` и ставит `CONNECTED`. Ни одно из четырёх состояний не создаёт пожарную
тревогу; `reachable` и `present` сохраняют прежний смысл.

**Тесты VmsMap.** Панель из конфигурации создаёт узел без единого снимка, имя из конфигурации,
состояние `FIRE_PANEL_UNKNOWN`; снимок `objectName` не переименовывает узел, имя конфигурации
переименовывает; событие конфигурации добавляет, переименовывает, удаляет; удаление уносит зоны и
реплики; снимок незаконфигурированной панели и запоздавший снимок после удаления отбрасываются;
**потерянное событие компенсируется периодической сверкой**; **параллельные reconcile дают то же
дерево, что последовательные**; `enabled=false` сразу даёт `FIRE_PANEL_DISABLED`, watchdog такую
панель не трогает, повторное включение начинает с `UNKNOWN`; `reachable=false` → `OFFLINE`,
online → `CONNECTED`, устаревший `last_observed_at` → `OFFLINE`; **панель без единого снимка
(`last_observed_at IS NULL`) переводится `UNKNOWN` → `OFFLINE` по `created_at`**; online снимает
`OFFLINE`/`UNKNOWN`; **удаление и повторное создание с той же идентичностью не принимает снимок
старого `generation`, в том числе если тот уже был принят до удаления — курсор новой панели не
сдвигается**; снимок с устаревшим `config_revision` отбрасывается; права и зеркалирование тревог
не изменились; реплика, не получившая событие, видит изменение после `EnsureFreshAsync`.

**Готово, когда:** узел появляется без снимка и без адаптера; потерянное событие компенсируется
периодической сверкой; параллельные сверки не дают гонки; удаление конфигурации уносит поддерево;
запоздавший снимок — в том числе от удалённой и созданной заново панели — ничего не воскрешает и
не перетирает состояние; остановка адаптера за порог даёт `OFFLINE`, возврат — `CONNECTED`,
отключённая панель остаётся `DISABLED` и watchdog её пропускает.

### 5. Карта: один список устройств (M13)

- **Палитра — один список, а не «камеры + секция панелей».** `DevicesList` в
  [`MapsSidebar.tsx`](../../dotnet/web_srv.client/src/components/maps/MapsSidebar.tsx) остаётся
  списком устройств: камеры группируются по серверам, панели попадают в существующую группу «без
  сервера» (`maps.noServer`). Строка одна по смыслу: иконка вида, имя, состояние, «размещено
  здесь / не размещено», раскрываемые части (у панели — зоны).
- **Источник данных.** Камеры — `live.cameraStatesById` + `spatial.placements` (как сейчас);
  панели — корневые маркеры `nodeKind === 'device'` из `loadRoots`/`objects.roots`. Оба набора
  сводятся в один `MapObjectSection`.
- **Размещение — одно действие.** Клик по строке — режим размещения, клик по карте — реплика. У
  камеры это `savePlacement` (эталон + геометрия), у панели —
  `createReplicaAt({ ownerId, parentId: spaceId, ... })`: обычная точка `geo_objects` без
  `camera_placement`. В `SpaceEditor` `pendingPart` обобщается до `pendingNode`.
- **Границы камерного.** `camera_placement` (эталон, высота, курс, `hfov`/`range`) не расширяется
  на панели и не заменяется сейчас на `device_placement`: у панели нет наведения и сектора, а
  общая таблица ради одной точки была бы угадыванием. Миграция — следующий шаг после появления
  типа с собственной геометрией (радар); интерфейс палитры уже тип-нейтрален.
- **Дерево.** Отдельного списка устройств нет: панели видны в Admin → Nodes (`NodeKind.Device`),
  зоны — как части. Поиск остаётся для больших деревьев, но перестаёт быть обязательным способом
  найти панель.
- Playwright: панель видна в палитре без поиска и ставится тем же действием, что камера;
  показывает состояние; при остановленном адаптере узел остаётся с `FIRE_PANEL_OFFLINE`.

**Готово, когда:** панель находится в общем списке и ставится на карту тем же действием, что
камера, без поиска; состояние видно; карта не получила камерной геометрии для панели.

### 6. Стенд, установка, документы (M14)

- `tests/fire-panel`: `panels.json` и `panels.bench.json` удаляются; `provision` создаёт панель
  через `POST /api/bacnet/panels`, `delete` — через `DELETE` и проверяет, что узла больше нет;
  `compose.bench.yml` больше не монтирует файл; README описывает новый путь.
- `docker-compose.yml`, `.vscode/launch.json`, `../ta_install/.env`/compose/`init_files/bacnet/` —
  убрать файл; добавить `DAPR_CFG_APP_ID` туда, где запускается VmsBacnet.
- `docs/future_plans/legacy/13-fire-alarm-integration.md`: «Первый эксперимент» дополняется —
  панель теперь управляемое устройство, конфигурация в VmsCfg. Ограничение среза «GUI-путь для
  настройки отсутствует» снимается.
- Сквозные сценарии сверх `all`: создание панели через GUI при **остановленном** VmsBacnet (узел
  в дереве, `UNKNOWN`, затем `OFFLINE` по watchdog); включение адаптера после создания
  (`CONNECTED`); удаление и повторное создание с той же идентичностью (новый `generation`, старый
  снимок не применяется); смена адреса во время активного опроса; отключение (`DISABLED`,
  watchdog не трогает) и повторное включение.

**Готово, когда:** `fire_panel_bench.py all` зелёный через REST-провижининг, Playwright-проверка
пройдена, документы не противоречат коду.

## Ограничения

- `source_id` непрозрачен; BACnet instance из него не восстановить.
- Опрос периодический; COV и BACnet event не входят. Без COV события видны с точностью до
  интервала опроса.
- `Present_Value` 0–3 — профиль SME BACnetSim, не универсальная модель BACnet Life Safety; другие
  свойства и состояния не читаются.
- Временная ошибка чтения одной зоны не публикует частичный манифест и не помечает зоны
  отсутствующими; после трёх неудач панель offline.
- Снимок с более старым `observed_at` не перезаписывает новое состояние; `epoch` — на процесс.
- Порог watchdog — константа карты; при экстремально большом интервале опроса его нужно
  пересмотреть (комментарий и README).
- VmsBacnet — один экземпляр на установку: несколько реплик дали бы двойную публикацию снимков.
- Окно расхождения VmsCfg ↔ VmsMap: событие — секунды, проверка версии — до минуты, полная
  сверка — до пяти минут. В этом окне реплика может ещё не знать о новой панели; снимки для неё
  отбрасываются, следующий опрос догоняет.
- Проверка `generation`/`config_revision` требует обновить оба сервиса: сначала VmsBacnet (старая
  карта игнорирует новые поля), затем VmsMap. Снимок без поколения или ревизии от панельного
  обработчика отбрасывается — старый адаптер не должен перетирать состояние после удаления,
  повторного создания или правки настроек.
- `created_at` — часы VmsCfg; расхождение с VmsMap слегка сдвигает первое решение watchdog для
  панели без снимков, но не влияет на последующие (их определяет `last_observed_at`).
- Сериализация reconcile — в пределах реплики; между репликами её роль играют идемпотентность и
  блокировки записи VmsMap.
- Существующая панель из старого `panels.json` после обновления не опрашивается, пока её не
  добавят через GUI; `source_id` при повторном добавлении совпадёт, поэтому узел и история
  сохранятся.

## Проверка

- `dotnet build dotnet/ta_vms.sln`; `dotnet test` VmsCfg, VmsBacnet, VmsMap (с `VMS_MAP_TEST_DSN`)
  и web_srv.
- Фронтенд: `npm test` (vitest) и `tsc`.
- `docker compose --profile bacnet up -d bacnetsim`; dev-стек; `python3
  tests/fire-panel/fire_panel_bench.py all`.
- Playwright: Admin → Fire panels (создание/правка/удаление), общая палитра карты, дерево при
  остановленном адаптере.
- Миграции применяются номерными файлами (`VmsCfg/0001_bacnet_panel.sql`,
  `VmsMap/0001_bacnet_panel_states.sql`); baseline не меняется, dev-базы обновляются на месте.
