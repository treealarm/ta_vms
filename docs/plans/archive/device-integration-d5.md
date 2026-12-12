# D5. Размещение и палитра — план реализации

> **Веха D5 закрыта и влита в master; файл остаётся историей реализации.**

## Контекст

D4 закрыт и слит в master (HEAD `b6518776`). Устройство уже живёт общим путём: реестр в VmsCfg,
узлы и состояния в VmsMap, универсальная админка в web_srv. Размещение на карте осталось камерным:

- таблица `camera_placement` (`dotnet/VmsMap/Grpc/migrations/0000_init.sql`) хранит `camera_id` и
  геометрию камеры в одной строке; `device_placement` и `camera_geometry` есть только в плане.
- `SpatialDb.UpsertPlacementAsync` проверяет устройство через `ICameraCatalog`, а канонический узел
  создаёт под сервером камеры (`dotnet/VmsMap/Db/Services/SpatialDb.cs`).
- `RightsService`, `ContextScopeQuery`, `ControlObjectQuery`, `StatesUpdateService`, `MapLocks`,
  `CameraIdLookup`, `NodeKindLookup`, `NodeArmingService`, `CameraArmingReconciler`,
  `EffectiveArmingResolver`, `SensorAlarmService`, `DeviceDiagramService` читают `camera_placement`
  напрямую.
- Палитра `Admin → Maps → Devices` (`dotnet/web_srv.client/src/components/maps/MapsSidebar.tsx`)
  строит список из `live.cameraStatesById`: панель на карту можно поставить только через поиск в
  вкладке **Nodes** (`searchDeviceNodes`) и перетаскивание. Состояние устройства в палитре — по
  камерному `cameraMapStatus` (recording/live/quiet), а не по состояниям VmsMap, поэтому
  `OFFLINE`/`DISCONNECTED` в ней не видны.
- Размещение устройства пишет только камерную ветку: `pendingCameraId` ставит камеру, `pendingPart`
  — реплику части; панель как устройство не размещается.

Цель — выполнить критерий готовности D5: камера и панель ставятся на карту одним действием из общей
палитры без поиска; ссылок на `camera_placement` не остаётся; права, контекст и зеркалирование
проходят прежние тесты; состояние видно в палитре, в том числе при остановленном адаптере
(`OFFLINE`/`DISCONNECTED` по виду).

Ветка: `device-integration/d5` от `master` (`b6518776`). Изменения в `../ta_install` не нужны — нет
нового сервиса, портов и env.

## Решения D5

| Вопрос | Решение |
|---|---|
| Схема | `device_placement (object_id, device_id, is_reference)` + `camera_geometry (object_id, height_m, heading_deg, hfov_deg, range_m)`; миграция `0004_device_placement.sql` переносит строки `camera_placement` и удаляет её. Baseline `0000_init.sql` не меняется |
| Опорная реплика | `is_reference` — общий для всех устройств; первая строка размещения становится опорной. Семантика потребителей сохраняется: **камера** — только опорная реплика (права, контекст, зеркалирование, наведение); **не-камерное устройство** — любая гео-реплика, как сейчас |
| Геометрия | Только у камеры, отдельной строкой `camera_geometry`. Запись не-камеры с геометрией и камеры без геометрии отклоняется: `INVALID_ARGUMENT`/400 |
| Проверка существования | `IDeviceCatalog.GetAsync` — единственный источник `kind`, `name`, `container_id`. `ICameraCatalog` остаётся только для камерной калибровки (`GeoFromDevice`) |
| Канонический узел | `EnsureCanonicalNodeAsync` общий: `container_id` непустой (камера — сервер) — узел под сервером, пустой (manifest-driven виды) — в корне |
| Зеркалирование после записи | Камера — `RefreshPlacementMirrorsAsync([deviceId])`, как сейчас. Не-камера — `RefreshGeoReplicaMirrorsAsync([replicaId])` после коммита: тревога, поднятая до размещения, видна на новой реплике сразу |
| gRPC | `ListDevicePlacements` / `UpsertDevicePlacement` / `RemoveDevicePlacement` и сообщение `DevicePlacement` с `device_id`, `kind`, `node_id`, `device_node_id` и `optional`-геометрией. `GetReferencePlacement` удаляется: потребителей нет |
| REST | `GET /api/spatial/placements`, `PUT`/`DELETE /api/spatial/placements/{deviceId}/{spaceId}`; DTO `DevicePlacementDto`. Права: камера — `view_live` по camera id (как было), остальные виды — `view` по каноническому узлу |
| Палитра | Источник — `ListDevices` (страницы по 50, догрузка при появлении последней строки), `ListDeviceKinds` и `useDeviceStates`. Фильтр по виду на сервере, группировка по `container_id` («сервер») и группе «без сервера», точка статуса — `deviceStatus` |
| Поиск и навигация | `ListDevices` получает `name` (регистронезависимая подстрока; `pg_trgm`-индекс) и `unassigned`; REST — `name`, `containerId`, `unassigned`. Палитра — строка поиска с debounce, фильтр вида и выбор сервера / «без сервера»; `Admin → Devices` получает ту же строку поиска. Список остаётся страничным, полного обхода нет |
| Обобщение ControlObjects | `ControlObjectQuery` работает с любым `device_node`: `camera_id` → `device_id`, `camera_name` → `device_name`, вид целого устройства — `device` (не `camera`); фильтр видов параметризован (`= ANY`). Части палитры — любого вида, а не только камеры |
| Одно действие | `pendingCameraId` и `pendingPart` обобщаются до `pendingNode`: клик по строке взводит, клик по карте ставит. Устройство — `upsertPlacement` (реплика + строка размещения), часть — `createReplicaAt` (реплика без размещения, как сейчас) |
| Отображение на карте | Камера — `CameraMarker` и `CameraPlacementPanel` (высота, курс, сектор, эталон, калибровка). Не-камерное устройство — обычная реплика, рисуется `FiguresLayer`; выбранная реплика показывает `DevicePlacementPanel` с «убрать с пространства» |
| Части не-камерных видов | Размещаются из палитры наравне с камерными: `ControlObjectQuery` больше не привязан к `source_kind = 'camera'`. `children_placeable` по-прежнему не используется — список частей берётся из `device_node`, а не из манифеста (`future_plans/39`) |
| Столбец размещения в Admin → Devices | Не вводится; палитра карты — единственное место размещения в D5 |

Сознательные отклонения, которые фиксируются в плане и docs:

- **`camera_placement` не сохраняется как view.** Миграция переносит строки и удаляет таблицу;
  параллельной формы нет, тестовые данные пересоздаются.
- **`GetReferencePlacement` удаляется, а не обобщается.** RPC обслуживал только тест; ссылку на
  опорную реплику даёт `ListDevicePlacements` (`is_reference`) и `GetCameraSpatialModel` для
  наведения. Меньше поверхности — меньше расхождений.
- **`DevicePlacement` несёт три идентификатора.** `device_id` — устройство в реестре; `node_id` —
  реплика, несущая строку размещения (её выбирают и с неё удаляют); `device_node_id` — канонический
  узел (по нему проверяются права не-камерного вида и он же — адрес для `view`). Браузер не может
  вычислить хешированный id узла, поэтому сервер отдаёт его готовым.
- **Пустой `camera_ids` в `map-config-changed` при размещении не-камеры.** Событие остаётся
  адресным, формат не меняется; пустой список камер заставит VmsPtzTrackingSingleton один раз
  сбросить кэши моделей. Это редкая админская операция, отдельное поле ради неё не вводится.
- **Legacy-картинки панелей не усыновляются.** Гео-реплики, созданные до D5, остаются обычными
  репликами без строки размещения; их права и зеркалирование работают как раньше. Тестовое
  окружение пересоздаётся — переходного слоя нет.
- **Права на список размещений остаются в web_srv.** VmsMap не фильтрует список по вызывающему,
  как и сегодня; web_srv применяет камерный `view_live` и видовой `view` раздельно.

## Поведенческие правила

### Хранение и миграция

```sql
CREATE TABLE device_placement (
  object_id    uuid PRIMARY KEY REFERENCES objects (id) ON DELETE CASCADE,
  device_id    uuid NOT NULL,
  is_reference boolean NOT NULL DEFAULT true
);
CREATE INDEX idx_device_placement_device ON device_placement (device_id);
CREATE UNIQUE INDEX idx_device_placement_reference
  ON device_placement (device_id) WHERE is_reference;

CREATE TABLE camera_geometry (
  object_id   uuid PRIMARY KEY REFERENCES device_placement (object_id) ON DELETE CASCADE,
  height_m    double precision NOT NULL DEFAULT 3,
  heading_deg double precision NOT NULL DEFAULT 0,
  hfov_deg    double precision NOT NULL DEFAULT 60,
  range_m     double precision NOT NULL DEFAULT 30
);
```

`0004_device_placement.sql` создаёт обе таблицы, переносит
`SELECT object_id, camera_id, is_reference FROM camera_placement` в `device_placement` и все пять
колонок — в `camera_geometry`, затем `DROP TABLE camera_placement`. Порядок создания и вставки
гарантирует, что FK `camera_geometry → device_placement` уже выполним. Старые индексы уходят вместе
с таблицей.

`device_placement` не имеет FK на устройство: VmsCfg живёт в другой базе, существование проверяет
каталог. Геометрия — типоспецифична: `camera_geometry` сейчас, будущая геометрия радара — своей
таблицей, а не колонками «на всякий случай».

### Запись размещения

`SpatialDb.UpsertPlacementAsync(DevicePlacement)`:

| Проверка | Ответ |
|---|---|
| Пустой `device_id` | `INVALID_ARGUMENT`/400 |
| Устройство не известно каталогу | `INVALID_ARGUMENT`/400 `device '<id>' does not exist` |
| `space_id` не существует | `INVALID_ARGUMENT`/400 |
| Камера без всех четырёх полей геометрии | `INVALID_ARGUMENT`/400 |
| Не-камера с любым полем геометрии | `INVALID_ARGUMENT`/400: у вида нет камерной геометрии |
| `height`/`heading` не число, `hfov` вне (0, 360], `range` ≤ 0 | `INVALID_ARGUMENT`/400 |
| Широта/долгота вне диапазона | `INVALID_ARGUMENT`/400 |
| Второе размещение устройства на том же холсте | Обновляет найденную строку: одна реплика на устройство и холст |
| Второй `is_reference` для устройства | Старая опорная строка сначала теряет флаг, затем новая получает |
| Устройства нет в VmsMap | Канонический узел создаётся: под сервером при непустом `container_id`, иначе в корне |

Порядок (как в нынешнем камерном пути):

1. Проверить `device_id`, геометрию по виду, широту/долготу и `space_id`; прочитать устройство из
   `IDeviceCatalog`.
2. Открыть транзакцию; взять `MapLocks.AcquireCameraStateAsync` (объектные состояния) и
   `MapLocks.AcquireDevicePlacementAsync(deviceId)` — порядок блокировок карты не меняется, ключ
   размещения переименован из `ta_map_camera_placement` в `ta_map_device_placement`.
3. Убедиться, что пространство существует; вычислить `canonicalId =
   DeviceObjectId.For(kind, deviceId, "device", "")` и вызвать общий `EnsureCanonicalNodeAsync`.
4. Найти старую опорную строку и строку на этом холсте (`geo_objects.canvas_id`); первая строка
   устройства становится опорной, `is_reference` запроса — как просил администратор.
5. Новой реплике сервер даёт имя `ReplicaNames.Next(name, существующие)` и `owner_id = canonicalId`;
   точка — в `geo_objects`, строка — в `device_placement`, геометрия (только камера) — в
   `camera_geometry`.
6. Закоммитить; для камеры вызвать `RefreshPlacementMirrorsAsync([deviceId])` и (вне чужой
   транзакции) `CameraArmingReconciler.ReconcileAsync`; для не-камеры —
   `RefreshGeoReplicaMirrorsAsync([replicaId])`.
7. Опубликовать `map-config-changed`: `object_ids` — изменённые реплики, `camera_ids` — только для
   камеры.

`MoveReferencePointAsync` остаётся камерным (его вызывает `CameraGeoFollower`), читает строку по
`device_id` и пишет курс в `camera_geometry`. `RemovePlacementAsync(deviceId, spaceId)` удаляет
реплику вместе со строкой размещения; канонический узел остаётся.

### Права, контекст и зеркалирование

Семантика не меняется — это условие прохождения прежних тестов:

- **Камера.** `RightsService.ReferenceAnchorsAsync`, `ContextScopeQuery`, `ControlObjectQuery`
  (камерные строки), `StatesUpdateService.WriteMirrorsAsync`, `NodeCapabilitiesQuery`, `NodeArmingService`,
  `CameraArmingReconciler`, `EffectiveArmingResolver`, `SensorAlarmService`, `DeviceDiagramService`,
  `CameraIdLookup`: читают `p.device_id` и по-прежнему только `p.is_reference`. Запросы, которые
  получают id и затем кормят камерную охрану или PTZ, дополнительно фильтруют по
  `device_node.source_kind = 'camera'`, чтобы строка панели не попала в камерный набор.
- **Не-камерное устройство.** `RightsService` (ветка панелей), `ContextScopeQuery` (ветка
  `owner_id` + `geo_objects`) и `StatesUpdateService.WriteGeoMirrorsAsync` продолжают считать
  местом **каждую** гео-реплику, а не только опорную. Строка `device_placement` панели на это не
  влияет: она говорит, что реплика — размещение, а не «опорная точка вида». Фильтр по пространству
  в `ControlObjectQuery` собирает ровно этот `ContextScopeQuery`, поэтому части панели попадают в
  список каждого пространства, где нарисована её реплика.
- `NodeKindLookup` и `CameraIdLookup` перестают называть любую строку размещения камерой: только
  реплика камерного устройства отвечает `camera`/camera id; реплика панели наследует `device` у
  владельца.
- `MapLocks.AcquireCameraPlacementAsync` переименовывается в `AcquireDevicePlacementAsync`, ключ —
  `ta_map_device_placement:{deviceId}`. `camera-state` сохраняет имя: он защищает чтение-запись
  набора состояний объекта, а не размещение.

### Палитра

`MapsSidebar.DevicesList` читает реестр, а не живой камерный список:

- страницы `GET /api/devices?pageSize=50` (sentinel у последней строки, как в `DevicesAdminPanel`);
  фильтр по виду — серверный (`kind`), меню видов из `GET /api/devices/kinds`; виды с
  `placeable = false` не предлагаются;
- строки группируются по `containerId`: серверы — в их порядке из `live.servers`, устройства без
  контейнера — в группе «без сервера»; внутри группы «здесь», затем «ещё не размещено», затем
  «стоит в другом пространстве»;
- точка статуса — `deviceStatus` (`disabled > alarm > offline > ok > unknown`), состояние связи —
  `connectionLossState` вида из дескриптора, узлы — `MapService.GetDeviceNodes` через
  `useDeviceStates`; палитра показывает `OFFLINE`/`DISCONNECTED` и при остановленном адаптере;
- раскрытие строки показывает потоки камеры, если они есть (`live.cameraStatesById`), и части любого
  вида из `listControlObjects({ deviceId })`; страницы частей читаются все до последней — предел в
  200 объектов это размер страницы, а не устройства;
- у строки, размещённой здесь, клик выбирает её; у неразмещённой — взводит `pendingNode`, и
  подсказка над картой называет устройство. Повторный клик по карте ставит реплику.

Палитра не делает полного обхода: 100 000 устройств читаются страницами по мере прокрутки. Сужение
выборки — серверное: поиск по имени, фильтры вида и сервера (ниже); порядок по имени держится на
индексе `(name, id)`, добавленном миграцией `VmsCfg/0005`.

**Поиск и навигация по большим спискам (по ревью 2026-12-12).** Одной прокрутки недостаточно:
`ListDevices` получает `name` — регистронезависимую подстроку, ищущуюся по `pg_trgm`-индексу
(миграция `VmsCfg/0004_device_name_search.sql`), — и `unassigned` (устройства без контейнера).
REST `/api/devices` отдаёт `name`, `containerId` и `unassigned`. Палитра: строка поиска с debounce
(300 мс), фильтр вида и выбор сервера из `live.servers` / «без сервера»; любой из них сбрасывает
страницы и спрашивает сервер заново. `Admin → Devices` получает ту же строку поиска, чтобы реестр
на 100 000 устройств не приходилось листать. Список везде остаётся страничным — поиск сужает
выборку на сервере, а не тянет её целиком.

**Никакой привязки к камере там, где функциональность общая (по ревью 2026-12-12).**
`ControlObjectQuery` — единственное оставшееся место, где общий путь списка объектов был привязан к
`source_kind = 'camera'`:

- список и `Find` читают любой `device_node`, а не только камерный;
- параметр `device_id` (был `camera_id`) называет устройство любого вида;
- вид целого устройства — `device`, а не `camera`; `camera_name` переименован в `device_name`;
- фильтр видов параметризован (`part_kind = ANY(...)`), поэтому новый вид части не требует правки
  SQL; части палитры берутся у любого устройства (`kinds` не задан — все части), а не только у
  камеры.

Арминг на строке целого устройства остаётся осмысленным только для камеры (у неё есть флаг
`armed` в VmsCfg); остальные виды получают строку без режима охраны. Это предметная разница, а не
привязка запроса к камере. Диаграммы устройств остаются камерными по источнику модели
(`device_infos` наполняет камера); обобщение — `future_plans/39`.

### Отображение и выбор

- `CameraMarker` рисует камеру и сектор; поля геометрии необязательны и берутся с умолчаниями
  (`headingDeg ?? 0`, `rangeM ?? 0`, `hfovDeg ?? 0`); сектор не рисуется при нулевой геометрии.
- Не-камерная реплика рисуется `FiguresLayer` как обычная точка с состоянием; в `skipIds`
  попадают только реплики камер.
- Выбор реплики размещения даёт `DevicePlacementPanel`: имя устройства/вида, «убрать с
  пространства» (тот же `removePlacement`), «закрыть». Опорность и геометрия у не-камеры не
  показываются — их нет.
- `nodeForPlacement` берёт `nodeId` из DTO, а не ищет реплику по совпадению координат/камеры.

## Контракты

### `proto/vms_map.proto`

```proto
rpc ListDevicePlacements(google.protobuf.Empty) returns (ListDevicePlacementsResponse);
rpc UpsertDevicePlacement(DevicePlacement) returns (OperationStatus);
rpc RemoveDevicePlacement(DevicePlacementRequest) returns (OperationStatus);

// A device drawn on one space. The position is the replica's point in geo_objects; at most one
// placement per device is its reference. Geometry is a camera's alone: another kind carries none.
message DevicePlacement {
  string device_id = 1;
  string space_id  = 2;
  bool   is_reference = 3;
  double lat       = 4;
  double lon       = 5;
  // Present only for a camera: height above the space's floor, compass bearing, view cone.
  optional double height_m    = 6;
  optional double heading_deg = 7;
  optional double hfov_deg    = 8;
  optional double range_m     = 9;
  // The replica carrying this row: the node the editor selects and removes.
  string node_id = 10;
  // The device's canonical node: what a non-camera kind's rights are checked against.
  string device_node_id = 11;
  // The kind the registry gives the device, e.g. camera or fire_panel. Read-only.
  string kind = 12;
}

message DevicePlacementRequest { string device_id = 1; string space_id = 2; }
message ListDevicePlacementsResponse { repeated DevicePlacement placements = 1; }
```

`CameraSpatialModelResponse.placement` меняет тип на `DevicePlacement`; `CameraSpatialModel.Build`
читает `DeviceId` и `HeightM ?? 0`. `GetReferencePlacement` и `GetReferencePlacementResponse`
удаляются.

### VmsMap

- `DBCameraPlacement` → `DBDevicePlacement` (`DBDevicePlacement.cs`) + `DBCameraGeometry`; DbSet'ы
  `DevicePlacements`, `CameraGeometries`; связь one-to-one по `object_id` с каскадом, чтобы EF
  упорядочил вставки.
- `SpatialDb` получает `IDeviceCatalog`; `ICameraCatalog` остаётся для
  `EnsureCameraMayBeCalibratedAsync`. `ListPlacementsAsync` отдаёт `kind`, `node_id`,
  `device_node_id` и геометрию (LEFT JOIN `camera_geometry`).
- `MapServiceImpl.Spatial.cs`: три RPC размещения, без `GetReferencePlacement`.
- `IMapUpdateService` получает `RefreshGeoReplicaMirrorsAsync(nodeIds)` — обёртку над
  `IStatesUpdateService`, чтобы `SpatialDb` мог перезеркалить панель после размещения.
- `Program.cs` уже регистрирует `IDeviceCatalog`; новых env и сервисов нет.

### VmsCfg — поиск устройств

`proto/vms_cfg.proto`:

```proto
message ListDevicesRequest {
  // ...
  // Case-insensitive substring of the name; empty means any. Backed by a pg_trgm index.
  string name = 8;
  // Only devices with no container (a manifest-driven kind has none); the palette's
  // "without server" group. Mutually exclusive with container_id.
  bool   unassigned = 9;
}
```

`DeviceRegistryStorage.ListAsync` добавляет `AND name ILIKE '%' || @name || '%'` (или
`unassigned`, что значит «нет строки `camera_setup` для этого устройства»). Миграция
`VmsCfg/0004_device_name_search.sql`: `CREATE EXTENSION IF NOT EXISTS pg_trgm` и
`CREATE INDEX idx_device_name_trgm ON device USING gin (name gin_trgm_ops)`. Keyset-страницы по
`(name, id)` сохраняются; фильтр сужает выборку до `ORDER BY`/`LIMIT`.

### Стол управления — без камеры

`proto/vms_map.proto`, `ControlObject`:

```proto
// "device" for the whole device itself, otherwise its part kind.
string kind = 2;
string source_kind = 3;  // camera, fire_panel, ...
string source_id   = 4;
string device_name = 8;  // was camera_name: the device the part belongs to
```

`ListControlObjectsRequest.camera_id` переименовывается в `device_id`. `ParseKinds` принимает
`device`, `digital_input`, `relay` и любой другой `part_kind` по формату
`^[a-z][a-z0-9_]*$`; SQL использует `dn.part_kind = ANY(@parts)`, а не склейку строк. Пустой
список видов означает все строки `device_node` (устройство и его части) — это запрос палитры.

### web_srv

| Маршрут | Назначение |
|---|---|
| `GET /api/devices` | + `name`, `containerId`, `unassigned` — навигация по большим спискам |
| `GET /api/spatial/placements` | `DevicePlacementDto[]`; фильтр: камера — `view_live` по `deviceId`, прочие — `view` по `deviceNodeId` |
| `PUT /api/spatial/placements/{deviceId}/{spaceId}` | Upsert; тело `DevicePlacementDto` |
| `DELETE /api/spatial/placements/{deviceId}/{spaceId}` | Снять с пространства |
| `GET /api/control/objects` | `deviceId` вместо `cameraId`; `kinds` — любые виды частей |

`DevicePlacementDto`:

```csharp
public sealed record DevicePlacementDto
{
  public string DeviceId { get; init; } = "";
  public string Kind { get; init; } = "";
  public string NodeId { get; init; } = "";
  public string DeviceNodeId { get; init; } = "";
  public string SpaceId { get; init; } = "";
  public bool IsReference { get; init; }
  public double Lat { get; init; }
  public double Lon { get; init; }
  public double? HeightM { get; init; }
  public double? HeadingDeg { get; init; }
  public double? HfovDeg { get; init; }
  public double? RangeM { get; init; }
}
```

Контроллер переименовывается в `DevicePlacementController`; `RequiresRight(ViewLive,
Source = Action)` остаётся — проверка обоих прав внутри действия.

### Frontend

| Файл | Что |
|---|---|
| `dto/dtos.tsx` | `CameraPlacementDto` → `DevicePlacementDto` (`deviceId`, `kind`, `nodeId`, `deviceNodeId`, `spaceId`, `isReference`, `lat`, `lon`, `heightM?`, `headingDeg?`, `hfovDeg?`, `rangeM?`) |
| `store/spatialSlice.ts` | `upsertPlacement`/`removePlacement` по `deviceId`; после записи — `loadPlacements` |
| `components/maps/editorState.ts` | `PendingNode { nodeId, name, kind, deviceId? }`; `pendingNode`/`setPendingNode` вместо `pendingCameraId`+`pendingPart` |
| `components/maps/MapsSidebar.tsx` | палитра из `listDevices`/`listDeviceKinds`, страницы, строка поиска (debounce), фильтр вида, выбор сервера/«без сервера», группы, `useDeviceStates`; части любого вида через `listControlObjects({ deviceId })` |
| `components/DevicesAdminPanel.tsx` | строка поиска по имени рядом с фильтром вида |
| `api/controlApi.ts`, `components/control/ObjectControl.tsx`, `components/operator/groupControl.ts` | `cameraId` → `deviceId`, `cameraName` → `deviceName`, вид целого устройства `device` вместо `camera` |
| `components/maps/SpaceEditor.tsx` | одно действие размещения, `nodeForPlacement` по `nodeId`, `DevicePlacementPanel` для не-камерной реплики |
| `components/maps/PlacementPanels.tsx` | камерная панель читает `?? 0`; новый `DevicePlacementPanel` |
| `map/markers.tsx`, `map/geo.ts` | необязательная геометрия, сектор только при ней |
| `components/operator/*`, `map/DetectionsLayer.tsx`, `map/geo.ts`, `maps/spatialUtils.ts` | `cameraId` → `deviceId` в размещениях; оператор по-прежнему берёт только камеры (`camerasById[p.deviceId]`) |
| `components/maps/devicePalette.ts` | чистая функция группировки/ранжирования строк палитры + vitest |

## Шаги (каждый — отдельный коммит)

Чекбокс отмечается в этом файле сразу после проверки шага, в том же коммите. Пуш и мерж — только по
просьбе пользователя.

- [x] **1. План в репозитории.** Этот файл, ссылка из раздела D5 `docs/plans/device-integration.md`,
  строка в `docs/README.md`; `docs/future_plans/39-map-palette-scale-and-part-placement.md` и строка
  в его README. Кода нет.
- [x] **2. VmsMap: схема и общий тип размещения.** Миграция `0004_device_placement.sql`,
  `DBDevicePlacement`/`DBCameraGeometry`, DbContext, миграция всех запросов с `camera_placement` на
  `device_placement`/`camera_geometry` (RightsService, ContextScopeQuery, ControlObjectQuery,
  StatesUpdateService, MapLocks, CameraIdLookup, NodeKindLookup, NodeArmingService,
  CameraArmingReconciler, EffectiveArmingResolver, SensorAlarmService, DeviceDiagramService,
  IDeviceRemovalHandler, SpatialDb), камерные фильтры там, где id кормят охрану/PTZ; обновление
  тестов и raw-SQL вставок. Поведение камеры не меняется.
- [x] **3. VmsMap и web_srv: размещение любого вида.** Proto `DevicePlacement`/RPC,
  `UpsertPlacementAsync` через `IDeviceCatalog`, общий `EnsureCanonicalNodeAsync`,
  `kind`/`node_id`/`device_node_id` в списке, геометрия только у камеры, перезеркаливание
  не-камеры после коммита, удаление `GetReferencePlacement`, обновление `CameraSpatialModel` в
  VmsPtzTrackingSingleton; `DevicePlacementDto`, `DevicePlacementController`, раздельная проверка
  прав. Шаги 3 и 4 в первоначальной нумерации легли одним коммитом: proto меняет форму
  `CameraPlacement`, и web_srv не собрался бы между ними.
- [x] **4. web_srv: тесты размещений.** Сериализация `DevicePlacementDto` без геометрии,
  отображение геометрии камеры и обратный маппинг (`SpatialPlacementMappingTests`).
- [x] **5. VmsCfg: поиск по имени и «без сервера».** `ListDevicesRequest.name`/`unassigned`,
  `pg_trgm`-миграция `VmsCfg/0004_device_name_search.sql`, `DeviceRegistryStorage` (filter, keyset,
  unassigned), `DevicesController` (`name`, `containerId`, `unassigned`), Postgres-тесты поиска
  (регистр, подстрока, комбинация с видом и страницами) и «без сервера».
- [x] **6. ControlObjects без камеры.** Proto (`device_id`, `device_name`, `kind = device`),
  `ControlObjectQuery`: любой `device_node`, параметризованный `part_kind = ANY`, `device_id`,
  `Find` без камерной проверки; `ControlController` и `controlApi`/UI (`cameraId` → `deviceId`,
  `cameraName` → `deviceName`, `camera` → `device` в видах и `groupControl`); тесты списка частей
  панели.
- [x] **7. Frontend: контракт и одно действие.** `DevicePlacementDto`, API/store, `pendingNode`,
  `SpaceEditor` (камера — панель с геометрией, прочее — `DevicePlacementPanel`), `CameraMarker` с
  необязательной геометрией, операторские вызовы; `tsc` и `vitest` зелёные.
- [x] **8. Frontend: палитра и навигация.** `MapsSidebar.DevicesList` из
  `listDevices`/`listDeviceKinds`: страницы, строка поиска с debounce, фильтр вида, выбор
  сервера/«без сервера», группы по контейнеру, `useDeviceStates`/`deviceStatus`, раскрытие частей
  любого вида; `DevicesAdminPanel` — строка поиска; `devicePalette.ts` + vitest.
- [x] **9. Финализация.** Документы (`docs/maps-and-plans.md`, `docs/maps/devices.md`,
  `docs/maps/locks.md`, `docs/maps/states-and-alarms.md` при необходимости), чекбоксы плана,
  полный прогон тестов и живая проверка ниже.

## Тесты

- `dotnet build dotnet/ta_vms.sln`.
- `VmsMap.Tests` (InMemory + с `VMS_MAP_TEST_DSN`):
  - миграция и модель: реплика камеры и панели несут `device_placement.object_id`; удаление
    реплики каскадит строку; `camera_geometry` есть только у камеры;
  - `FirstPlacementBecomesTheReferenceOnAReplica` (камера) — без изменения поведения;
  - панель: первая реплика — опорная, канонический узел в корне, `geo_objects` есть,
    `camera_geometry` нет; вторая реплика — картинка (`is_reference = false`);
  - тревога панели, поднятая до размещения, появляется на реплике сразу после `upsert`;
  - отказы: неизвестное устройство, камера без геометрии, панель с геометрией, второе пространство
    не существует;
  - `ListPlacementsAsync` отдаёт `kind`, `node_id`, `device_node_id`, геометрию камеры;
  - `RemovePlacementAsync` снимает панель и камеру, канонический узел остаётся;
  - права/контекст/зеркалирование: прежние `RightsServiceTests`, `RightsVisibilityParityTests`,
    `OperatorContext*`, `FirePanelMirrorPostgresTests` проходят с новыми именами; камерная
    reference-семантика не расширилась на панели;
  - блокировки: `PlacementRacePostgresTests` ждёт `ta_map_device_placement:{id}` и SQL
    `FROM device_placement`; `MapLockTransactionTests` — новый ключ.
- `VmsCfg.Tests` (с `VMS_CFG_TEST_DSN`): `ListDevicesSearchesByNameAndWithoutAContainer` — поиск
  регистронезависимой подстрокой, сужение видом, `unassigned` возвращает устройство без
  `camera_setup` и не возвращает камеру.
- `VmsPtzTrackingSingleton.Tests` — компиляция и `CameraSpatialModel` с `DevicePlacement`.
- `VmsMap.Tests`: `ADeviceOfAnotherKindIsListedWithItsParts` — панель и её зона в
  `ControlObjectQuery`, строка устройства имеет вид `device` и не предлагает охрану.
- `web_srv.Tests`: сериализация `DevicePlacementDto` без геометрии, отображение геометрии камеры и
  обратный маппинг (`SpatialPlacementMappingTests`); существующие `DeviceApiTests` не регрессируют.
- Frontend: `npm test` — `devicePalette` (группы по контейнеру, порядок «здесь → не размещено →
  стоит в другом пространстве», неизвестный контейнер перед «без сервера»), `deviceStatus`
  (существующий), `geo.test` (сектор при необязательной геометрии); `npm run build` (`tsc -b`,
  vite).

## Проверка вживую

Инфраструктура: `docker compose up -d postgres rabbitmq mediamtx db-init`, Keycloak :8080,
`scripts/dev-up.sh --build`; для панели — `docker compose --profile bacnet up -d bacnetsim` или
остановленный адаптер для проверки `OFFLINE`.

1. `Admin → Maps` → пространство: вкладка **Devices** показывает камеры и панель в общей палитре;
   фильтр по виду `fire_panel` оставляет панель; точка статуса — зелёная/серая по состояниям карты.
2. Навигация: поиск по имени находит устройство по части имени в любом регистре; фильтр сервера
   оставляет устройства этого сервера, «без сервера» — панель и другие manifest-driven виды;
   список догружается прокруткой, запрос уходит с `name`/`kind`/`containerId`/`unassigned`.
3. Панель ставится кликом по строке и кликом по карте без поиска в **Nodes**; реплика появляется на
   холсте, палитра говорит «здесь»; раскрытие панели показывает её зоны, зона ставится на карту
   так же, как I/O-часть камеры.
4. Камера по-прежнему ставится так же; панель выделения показывает высоту/курс/сектор, эталон,
   калибровку; перетаскивание и правка сохраняются.
5. `Admin → Devices`: строка поиска сужает реестр; фильтр вида и прокрутка по-прежнему работают.
6. Панель с тревогой: поднять тревогу (стенд или `curl` снимка), поставить панель — реплика и
   пространство сразу считают тревогу.
7. Остановить `VmsBacnet`: через ~90 с палитра показывает `OFFLINE` у панели (`DISCONNECTED` у
   камеры), страница не зависает; состояния видны в детали и в дереве.
8. «Убрать с пространства» на панели удаляет реплику и строку размещения; канонический узел и
   история остаются; повторная постановка создаёт новую реплику.
9. `psql`: в `ta_map` нет таблицы `camera_placement`; строки камер перенесены в
   `device_placement`/`camera_geometry` (проверено на копии схемы до D5 с двумя строками).
10. `python3 tests/fire-panel/fire_panel_bench.py all` (если стенд поднят) и
    `node tests/demo/gui/check_gui.cjs` не регрессируют.
11. Точечная Playwright-проверка (ad-hoc, не коммитится): палитра, поиск/фильтры, постановка
    панели и её зоны, состояние при остановленном адаптере.

**Выполнено 2026-12-12 на dev-стеке** (`scripts/dev-up.sh --build`, Keycloak, Postgres,
RabbitMQ, MediaMTX): `GET /api/devices?name=cam3` и `?kind=camera&containerId=vms&name=CAM`
сужают выборку, `?unassigned=true` возвращает `FirePanel-1`; панель ставится через
`PUT /api/spatial/placements/{id}/{space}` (с геометрией — 400 `A 'fire_panel' has no camera
geometry`, без — 200), список отдаёт `kind`/`nodeId`/`deviceNodeId`, геометрия в
`camera_geometry` отсутствует; `GET /api/control/objects?deviceId=` возвращает устройство и его
зоны. В браузере палитра показала группы `vms` и «No server», поиск `firepanel` оставил одну
строку, раскрытие показало `Zone-101`/`Zone-102`, а постановка панели кликом по строке и кликом
по карте дала `Fire panel · Here, where it really stands` и панель `FirePanel-1 rep1`.
Остановленный `VmsBacnet` дал `OFFLINE` в `object_state_values` и цвет `#455a64` у точки в
палитре. Миграция `0004` проверена на копии схемы до D5: две строки `camera_placement`
перенесены в `device_placement`/`camera_geometry`, старая таблица удалена. `Playwright` —
`playwright-core` в `/tmp`, запуск `/usr/bin/google-chrome`.

## Документация и future_plans

- `docs/plans/device-integration.md` — раздел D5: ссылка на этот план, решения/чекбоксы.
- `docs/README.md` — D5 как открытый план (D4 — merged).
- `docs/maps-and-plans.md` — таблица сущностей: `device_placement` + `camera_geometry`; правило
  «устройство — канонический узел, реплики и опорная» распространяется на все виды; палитра.
- `docs/maps/devices.md` — панель размещается как устройство, `device_placement`, палитра из
  реестра, состояние в палитре, ограничения частей.
- `docs/maps/control.md` — фильтр по пространству: камера по опорной реплике, другой вид по любой.
- `docs/maps/locks.md` — ключ `ta_map_device_placement`, таблица операций размещения.
- `docs/maps/states-and-alarms.md` — при необходимости уточнить, что камерное зеркалирование идёт
  по опорной реплике, а не-камерное — по всем гео-репликам.
- `docs/future_plans/39-map-palette-scale-and-part-placement.md` — серверный поиск по имени в
  палитре, полный обход при 100k, `children_placeable` и части не-камерных видов, столбец
  размещения на `Admin → Devices`, усыновление legacy-картинок.
- `../ta_install` — изменений нет.

## Исправления после ревью (2026-12-12)

Ревью ветки нашло пять замечаний; все исправлены здесь же.

- **Пространство и не-камеры.** `ControlObjectQuery` отдаёт строки в том же наборе, что
  `ContextScopeQuery`: камера — по опорной реплике, другой вид — по любой гео-реплике. SQL собирает
  CTE `BuildScope`, in-memory — `ResolveAsync`; правило одно для списка, прав и тревог. Тесты:
  `ANonCameraDeviceIsListedInEverySpaceItIsPicturedIn` (InMemory) и
  `ControlObjectPostgresTests` (SQL: панель на двух планах, камера только на опорной).
- **Сортировка реестра.** Палитра и `Admin → Devices` сортируют по `(name, id)` без фильтра вида, а
  `idx_device_kind_name` ведёт с `kind`. Миграция `VmsCfg/0005_device_name_order.sql` добавляет
  индекс `(name, id)`: замер на 100 000 строк — ~15 мс на страницу против ~0,06 мс с ним.
- **Части больше страницы.** `loadAllControlObjects` (`devices/deviceParts.ts`) читает курсор до
  конца; палитра больше не обрезает устройство на 200 частях. Тест `deviceParts.test.ts`.
- **Устаревшие ответы поиска.** `useDeviceList` — общий для палитры и `Admin → Devices`: номер
  поколения отбрасывает страницы, запрошенные под прежним фильтром, курсор очищается сразу при его
  смене, а `loadingMoreRef` не даёт двум подгрузкам идти одновременно.
- **Escape.** Выход из режима размещения по `Escape` сбрасывает `pendingNode`, как кнопка Cancel.

Второй проход ревью (тот же день) нашёл ещё два дефекта и одно замечание к тесту:

- **Пространство строки не-камеры.** Фильтр включал панель второго этажа, а `space_id`/`space_name`
  брались из опорной реплики первого. Теперь SQL-ветка собирает CTE `matched` — реплику, через
  которую устройство попало в область (опорная, если она внутри), — а in-memory делает тот же выбор
  по `owner_id`; `FindAsync` по выбранной реплике отдаёт её пространство. У камеры всегда опорная.
  Тест проверяет `SpaceId`/`SpaceName` на обоих этажах и прямой выбор реплики, SQL-тест — то же на
  PostgreSQL.
- **Блокировка подгрузки на поколение.** Вместо общего флага — `inFlightGeneration`: подгрузка,
  начатая под прежним фильтром, больше не запрещает новой выборке догрузить вторую страницу; слот
  снимает только её собственный запрос.
- **Повтор курсора.** `loadAllControlObjects` проверяет повтор до добавления страницы: страница с
  неподвижным курсором отбрасывается, а не дублируется; тест ожидает одну строку.
- Попутно `DeviceNodesReadTests` и `DeviceSchemaPostgresTests` переведены в коллекцию `postgis`:
  оба стартуют с `fresh: true` на общей scratch-базе и могли валить друг друга в параллельном
  прогоне.

## Вне D5

- Универсальный `Discover` и маршрутизация поиска при нескольких экземплярах — `future_plans/36`.
- Геометрия радара и других видов — отдельной таблицей, когда появится вид.
- `children_placeable`: поле манифеста не применяется, части берутся из `device_node` —
  `future_plans/39`.
- Столбец/фильтр размещения на `Admin → Devices` — `future_plans/39`.
- Виртуализация палитры и ленивая загрузка группы — `future_plans/39`.
- Диаграммы не-камерных видов (нужен источник модели) — `future_plans/39`.
- Автоматическое усыновление реплик, созданных до D5, — нет: данные пересоздаются.

## Риски

- **Семантика `is_reference` у не-камерных видов.** Схема требует одну опорную строку на устройство,
  но потребители панели её не читают. Если позже понадобится «опорная точка панели», она уже есть;
  сейчас менять права/зеркалирование панелей на reference-only нельзя — это сломает прежние тесты и
  поведение «любая гео-реплика — место».
- **Камерные фильтры в общих запросах.** Замена таблицы делает любую строку размещения видимой
  камерным запросам; пропущенный фильтр по `source_kind = 'camera'` в охране/PTZ/`CameraIdLookup`
  тихо включит панель в камерный набор. Фильтры перечислены в шаге 2 и проверяются тестами.
- **Пустой `camera_ids` при размещении панели** сбрасывает кэши моделей PTZ. Операция редкая, формат
  события не меняется; при появлении частых не-камерных правок это станет заметно.
- **Палитра и масштаб.** Поиск и фильтры исполняются на сервере, но открытие палитры без фильтра
  на 100 000 устройств всё равно требует прокрутки; виртуализация и ленивая загрузка группы —
  `future_plans/39`. Поиск `ILIKE '%…%'` держится на `pg_trgm`-индексе; без него он деградирует до
  последовательного скана.
- **Общий `ControlObjectQuery`.** Пустой список видов теперь значит «все `device_node`», а не три
  известных вида; ответ на строку целого устройства — `device`, и клиент, ждавший `camera`, должен
  читать `sourceKind` для конкретного вида. Старый фильтр видов с неизвестным значением больше не
  отвергается, а считается видом части — опечатка в `kind` даёт пустой список, а не 400.
- **Геометрия `optional`.** `CameraSpatialModel.Build` обязан переживать отсутствующую геометрию
  (`?? 0`); камерная запись её требует, поэтому это страховка от старого/битого клиента, а не штатный
  путь.
- **Миграция.** `0004` копирует данные и удаляет таблицу в одном прогоне; на установке с большим
  числом размещений это обычная DDL-операция под мигратором, но отката нет — как и у прежних
  номерных миграций. Тестовые данные пересоздаются.
