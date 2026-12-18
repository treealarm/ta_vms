# 35 — Порядок в событиях конфигурации камер и runtime

**Начат 2026-12-18. Закрыт 2026-12-18.** Ветки этапов: `camera-config-events-m1`, `-m2`, …

**Найдено 2026-12-10** при планировании D1/D2 интеграции устройств. План восстановлен и
переписан 2026-12-18 после разбора состояния подписок: прежняя формулировка («переключить
четырёх оставшихся подписчиков на `device-config-changed`») была неверна — она не покрывала
источники записей и сломала бы PTZ, video_srv и VmsUtils.

`VmsAnalyticsSingleton` уже переведён на `device-config-changed` отдельным коммитом
(`1278442a`); в этом плане он только проверяется.

## Что не так сейчас

1. **Две темы для камер с неясной границей.**
   - `device-config-changed` (`{kind, integration, device_ids, container_ids}`) публикуется только
     на `CreateDevice`/`UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice`, демо-установщик и
     `EnrollNode`/`RemoveNode` — через `DeviceLifecycle`/`CameraConfigService`. Это неполный
     сигнал: потоки и профили, ONVIF-настройки, PTZ-калибровка/привязки/политика, назначение
     расписаний и первое назначение MediaMTX идут отдельными RPC и не публикуют его.
   - `server-config-changed` (`{server_id, camera_ids}`) — общая свалка: туда до сих пор идут и
     эти конфигурационные записи (`ConfigNotifier.InvalidateFsCache`), и строки MediaMTX
     (`NotifyAllMediaServersAsync`), и runtime (`NotifyCamerasChangedAsync`: границы расписаний,
     активация/истечение alarm override). Отличить конфигурацию от runtime по событию нельзя.
   - D1/D2 записал в решение 6: `InvalidateFsCache`/`NotifyCameraChanged` остаются
     `server-config-changed`, а PTZ-политика — runtime. На практике она хранится в VmsCfg и
     кэшируется подписчиком так же, как конфигурация.
2. **Подписчики разъехались.**
   - `device-config-changed`: VmsFs (конфигурация), VmsOnvif, VmsMap, web_srv (через
     `device-config-version`), VmsAnalyticsSingleton.
   - `server-config-changed`: VmsFs (runtime), video_srv, VmsPtzTrackingSingleton, VmsUtils.
3. **video_srv не использует адресацию.** `config_subscriber.cpp` читает только `server_id` и на
   любое событие перезагружает все камеры узла (`ListDevices` + `GetDevice` на каждую). При
   адресном событии по одной камере это лишние запросы и перезапуск чужих камер.
4. **VmsUtils реплицируется, а инвалидация у него по pub/sub.** Все реплики делят один Dapr
   app id — событие получает одна реплика; у `MediaMtxServerCache` нет ни TTL, ни чтения версии,
   поэтому у остальных реплик кэш «камера → MediaMTX» может оставаться устаревшим бесконечно.
   `VmsUtils` упомянут в CLAUDE.md среди реплицируемых сервисов.
5. **Документация описывает старую схему.** CLAUDE.md («Config-change events…»),
   `docs/maps/states-and-alarms.md`, `docs/maps/tracks.md`, `docs/maps-and-plans.md`,
   `docs/test-camera-from-file.md`, `docs/archive-gap-recovery-testing.md` и
   `scripts/set-file-camera-clip.sh` ссылаются на `server-config-changed`; в
   `docs/maps/states-and-alarms.md` даже написано, что VmsOnvif на него подписан (уже нет).

## Целевая модель

Два события с одной границей — **декларация против эффективного runtime**:

- **`device-config-changed`** — единственное событие декларативной конфигурации и маршрутизации
  для всех видов устройств, включая камеры. Схема прежняя:
  `{kind, integration, device_ids, container_ids}`, snake_case, `device_ids=[]` — весь
  вид/интеграция, пустой `kind` и `integration` — всё, `container_ids` — адресация
  (`server_id` камеры, при переносе/удалении — старый и новый). На каждую публикацию
  `DeviceConfigNotifier` поднимает `device-config-version` в state store.
  Публикуется на **любую** запись, меняющую то, что подписчик перечитывает из VmsCfg: потоки и
  профили, ONVIF-настройки, PTZ-калибровка/привязки/политика, назначение расписаний, первое
  назначение MediaMTX, строки MediaMTX, зачисление/удаление узла.
- **`camera-runtime-changed`** (новая тема, `server-config-changed` удаляется) — изменение
  эффективного состояния, которое не меняет декларацию: границы окна расписания
  (`schedule_active`), активация и истечение alarm override. Схема та же:
  `{server_id, camera_ids}`; `camera_ids=[]` — все камеры узла, `server_id=""` — все узлы.
  Публикуется только из runtime-путей; `device-config-version` не трогает.

Решения:

1. **PTZ-политика, калибровка и привязки — конфигурация.** Они хранятся в VmsCfg и кэшируются
   VmsPtzTrackingSingleton; их запись публикует `device-config-changed`. Это уточняет решение 6
   D1/D2 (архивный план остаётся историей, правила в CLAUDE.md обновляются).
2. **`config_revision` двигается на декларативных камерных записях в той же транзакции.**
   Каждая запись, чей результат входит в `CameraSetup` или маршрутизацию MediaMTX (профили
   записи, override и профиль потока, ONVIF-настройки, PTZ, назначение и изменение/удаление
   расписания, первое назначение MediaMTX, строки MediaMTX), поднимает `device.config_revision`
   затронутых камер атомарно с записью. Иначе периодическая сверка по `config_revision` не видит
   такие изменения при потерянном событии. Runtime-переходы (граница окна расписания,
   активация/истечение alarm override) ревизию не двигают.
3. **Смена имени runtime-темы.** Раз релиза ещё не было, `server-config-changed` переименовывается
   в `camera-runtime-changed`, а не остаётся с новым смыслом под старым именем.
4. **Строки MediaMTX** меняются редко (администратор), но влияют на маршрутизацию камер любого
   узла: публикуется событие `kind=camera, integration=onvif, device_ids=[], container_ids=[]` —
   «все камеры могут быть устаревшими», плюс поднимается версия.
5. **RPC `NotifyCamerasChanged`** переименовывается в `NotifyCameraRuntimeChanged` (proto меняется
   без `reserved`) — его вызывают только те два runtime-пути VmsSingleton.
6. **Повторная инвалидация безопасна.** Все обработчики — только сброс кэшей; лишнее событие
   стоит одного перечитывания по следующему обращению.

## Кто на чём подписан в итоге

| Сервис | `device-config-changed` | `camera-runtime-changed` | Прочее |
|---|---|---|---|
| VmsFs | да (конфигурация) | да (runtime) | — |
| VmsOnvif | да | нет | `camera-state-changed` |
| VmsMap | да | нет | `device-config-version` + периодический resync |
| web_srv | нет | нет | `device-config-version` (`OnvifRouter`) |
| VmsAnalyticsSingleton | да (уже) | нет | `analytics-watch-changed`, `camera-state-changed`, `storage-config-changed` |
| VmsPtzTrackingSingleton | да (новое) | нет | `map-config-changed` |
| VmsUtils | да (новое) + версия | нет | — |
| video_srv | да (новое, с адресацией) | да (новое, с адресацией) | `storage-config-changed` |

## Классификация записей VmsCfg

Все места, которые сегодня зовут `ConfigNotifier.InvalidateFsCache`,
`NotifyCameraChanged`/`PublishServerConfigChangedAsync` (камерная часть) или
`NotifyCamerasChangedAsync`:

| Запись / RPC | Событие | Адресация |
|---|---|---|
| `CreateDevice`/`UpdateDevice`/`SetDeviceEnabled`/`DeleteDevice` (в т. ч. камера) | `device-config-changed` (уже) | `device_ids=[id]`, `container_ids` = старый+новый узел (`DeviceConfigNotifier.Containers`) |
| `CameraConfigService.ConfigureCameraAsync` (демо) | `device-config-changed` (уже) | `device_ids=[id]`, `container_ids` |
| `CameraConfigService.AfterCommitAsync` | убрать публикацию в `server-config-changed`; старая нода уже в `container_ids` из `DeviceLifecycle`/демо | — |
| `SetStreamOverride`, `ClearStreamOverride`, `SetStreamRecordingProfile`, `SetCameraContinuousRecording` | `device-config-changed` | камера |
| `UpsertOnvifAlarmFilter`, `RemoveOnvifAlarmFilter`, `SubscribeOnvifEvents`, `UnsubscribeOnvifEvents`, `SetOnvifSubscribed`, `SetOnvifPollConfig` | `device-config-changed` | камера |
| `UpsertPtzCalibration`, `RemovePtzCalibration` | `device-config-changed` | камера |
| `UpsertPtzTrackingPolicy`, `UpsertPtzSlaveBinding`, `RemovePtzSlaveBinding` | `device-config-changed` | камера |
| `GetOrAssignMediaMtxServer` при `assigned=true` | `device-config-changed` | камера |
| `UpsertRecordingProfile` | `device-config-changed` | камеры, у которых этот профиль — основной или override; при создании нового профиля (никто не использует) — не публикуется; встроенный профиль не меняется (`is_builtin=false`) |
| `RemoveRecordingProfile` | `device-config-changed` | камеры, использовавшие профиль до удаления (FK `ON DELETE SET NULL`); список собрать до `DELETE` |
| `UpsertMediaMtxServer`, `RemoveMediaMtxServer` | `device-config-changed` | камера, `device_ids=[]`, `container_ids=[]` |
| `EnrollNode`, `RemoveNode` | `device-config-changed` пустой (уже) | всё; старый `NotifyAllMediaServersAsync` больше не нужен |
| `SetCameraSchedules` | `device-config-changed` **и** `camera-runtime-changed` | камера (назначение — декларация, активное окно могло смениться сразу) |
| `UpsertRecordingSchedule`, `RemoveRecordingSchedule` | `camera-runtime-changed` для камер, использующих расписание | камеры, сгруппированные по `server_id` |
| `ActivateAlarmOverride` (`Started`) | `camera-runtime-changed` | камера |
| `ExpireAlarmOverrides` → RPC `NotifyCameraRuntimeChanged` из VmsSingleton | `camera-runtime-changed` | камеры, сгруппированные по `server_id` |
| Граница окна расписания (VmsSingleton → RPC `NotifyCameraRuntimeChanged`) | `camera-runtime-changed` | камеры, сгруппированные по `server_id` |
| `SetCamArmed` | `camera-state-changed` (без изменений) | — |
| `SetDeviceSettings`, analytics watch, storage | свои темы (без изменений) | — |

Публикация после commit, best-effort, как и сейчас: ошибка публикации не откатывает запись;
`device-config-version` и периодические backstop-и подписчиков (VmsFs — 5 мин, VmsOnvif — 1 мин,
VmsMap — resync, web_srv — версия) восстанавливают пропуск. Для `camera-runtime-changed`
отказ публикации уже обрабатывается вызывающими: `RecordingScheduleService` и
`AlarmOverrideExpiryService` держат переход до успешной публикации.

## Этапы

### M1. VmsCfg: полная публикация конфигурации и новая runtime-тема

- [x] `DeviceConfigNotifier`: добавить хелпер публикации камерной конфигурации —
      `NotifyCameraConfigAsync(cameraIds, oldServerIdsByCamera?, ct)` — резолвит `server_id`
      камер через `ScheduleDb.ListCameraServersAsync` (как `InvalidateFsCache`), для переноса/
      удаления добавляет старый узел, для пакетов группирует по `container_id`.
      Пустой/неизвестный узел — `container_ids=[]` (unscoped), чтобы событие не потерялось.
- [x] Новый `RuntimeConfigNotifier` (`IConfigNotifier` → `IRuntimeConfigNotifier`) с темой
      `camera-runtime-changed` и payload `{server_id, camera_ids}` (snake_case,
      `JsonPropertyName`), группировкой по `server_id`. Хранит только runtime-пути.
      Метод публикации возвращает `Task<bool>` и не скрывает ошибку (логирует и возвращает
      `false`), чтобы вызывающий мог решить, повторять ли публикацию. Разделение гарантий:
      декларативная конфигурация — best-effort (версия и backstop-и подписчиков); runtime —
      повтор там, где это уже есть (`RecordingScheduleService`, `AlarmOverrideExpiryService`).
      Для RPC расписаний (`UpsertRecordingSchedule`, `RemoveRecordingSchedule`,
      `SetCameraSchedules`) результат публикации сейчас игнорируется: зафиксировать это явно —
      БД остаётся истиной, быстрый путь — событие, а сходимость обеспечивает периодическая
      переоценка `RecordingScheduleService` (тик ≤ 60 с). Для этого исправить
      `RecordingScheduleService`: сейчас камера, пропавшая из `ScheduledCameraIds` (её сняли с
      расписания или расписание удалили), молча удаляется из `_lastActive` без объявления
      перехода в `false` — добавить переход и публикацию с повтором, как для обычных границ.
      Активация alarm override (`ActivateAlarmOverride` Started) остаётся best-effort, как и
      сегодня; истечение объявляет `AlarmOverrideExpiryService` с повтором.
- [x] Перевести все записи из таблицы выше: конфигурационные — на
      `DeviceConfigNotifier.NotifyCameraConfigAsync`, runtime — на `RuntimeConfigNotifier`.
      Временно, до M2, старые публикации `server-config-changed` оставить, чтобы подписчики
      работали между коммитами.
- [x] `NotifyCamerasChangedAsync` → `NotifyCameraRuntimeChangedAsync`; переименовать RPC в
      `proto/vms_cfg.proto`, обновить `RecordingScheduleService` и
      `AlarmOverrideExpiryService` в VmsSingleton.
- [x] Убрать `CameraConfigService.AfterCommitAsync`-публикацию старой темы; проверить, что
      `DeviceLifecycle.NotifyAsync` покрывает создание/изменение/удаление камеры, включая старый
      `container_id`.
- [x] Строки MediaMTX и `EnrollNode`/`RemoveNode`: публиковать камерное/полное событие
      `device-config-changed` — сделано; `NotifyMediaServer`/`NotifyAllMediaServersAsync` удалены в M3
      вместе со старой темой.
- [x] **Профили записи.** `CameraSetup` содержит не только id профиля, но и его параметры
      (`CameraStream.recording_profile`/`override_profile` подставляются из `recording_profile`
      в `CameraStorage.LoadStreamsAsync`), поэтому правка профиля меняет конфигурацию всех
      камер, которые на него ссылаются:
      - добавить в `CameraStorage` запрос `ListCamerasUsingProfileAsync(profileId)` по
        `camera_stream WHERE recording_profile_id = $1 OR override_profile_id = $1` (DISTINCT
        `camera_id`);
      - `UpsertRecordingProfile`: `INSERT ... ON CONFLICT ... RETURNING` (или проверка числа
        затронутых строк) и сравнение изменяемых полей через `IS DISTINCT FROM`; метод сообщает,
        был ли профиль создан и изменился ли существующий. Публиковать только при реальном
        изменении существующего пользовательского профиля — для камер, которые его используют;
        создание нового профиля (камер ещё нет), запись без изменений и отказ по
        `is_builtin = false` событий не шлют;
      - `RemoveRecordingProfile`: собрать камеры до `DELETE`, выполнить `DELETE` и только если он
        действительно удалил строку (rows affected > 0) опубликовать `device-config-changed` для
        собранных камер (FK обнуляет ссылки).
- [x] Проверить `DeviceConfigNotifier.Containers`: при пустом новом `container_id` он возвращает
      `[]`, поэтому удаление и камерные записи без контейнера обязаны явно передавать старый
      `server_id`; покрыть это тестом (удаление камеры на `server-a` → событие с
      `container_ids=[server-a]`).
- [x] Тесты `dotnet/core/VmsCfg.Tests`:
      - каждый конфигурационный RPC публикует `device-config-changed` с `kind=camera`,
        `integration=onvif`, своим `device_ids` и `container_ids` узла;
      - перенос и удаление камеры содержат старый и новый `container_id`; удаление с пустым
        новым контейнером всё равно называет старый узел; отдельно — случаи, когда запрос
        текущих серверов камеры уже не возвращает старый узел (камера удалена или перенесена):
        `oldServerIdsByCamera` обязан донести старый `server_id` до события, в том числе когда
        новый `server_id` пуст;
      - `RuntimeConfigNotifier` возвращает `false` при ошибке публикации; RPC расписаний
        переживают неудачную публикацию, а `RecordingScheduleService` объявляет переход в
        `false` для камер, снятых с расписания/чьё расписание удалено;
      - правка профиля записи уведомляет камеры с ним как основным и как override, удаление —
        камеры, ссылавшиеся до удаления; новый неиспользуемый профиль событий не шлёт;
      - runtime-пути (`ActivateAlarmOverride` Started/Extended, `NotifyCameraRuntimeChanged`)
        публикуют только `camera-runtime-changed`; Extended — ничего;
      - `SetCameraSchedules` публикует оба события; правка расписания — только runtime;
      - строки MediaMTX публикуют `device_ids=[]`, `camera_ids` и поднимают
        `device-config-version` (расширить `DeviceConfigNotifierTests`);
      - сбой notifier не откатывает запись.

### M2. Переключить подписчиков (каждый сервис — отдельный коммит)

- [x] **VmsFs** (`dotnet/video/VmsFs/CameraConfigSubscriber.cs`): runtime-подписку
      `server-config-changed` заменить на `camera-runtime-changed` (payload тот же); конфигурация
      уже на `device-config-changed`. Обновить комментарии и тесты `VmsFs.Tests`, если обработчик
      вынесен в тестируемую форму.
- [x] **VmsPtzTrackingSingleton** (`CameraConfigSubscriber.cs`): подписка
      `server-config-changed` → `device-config-changed`; фильтр `kind` (пустой или `camera`),
      `device_ids=[]` → инвалидировать все кэши и `reconciler.Trigger()`, иначе — по id.
      `container_ids` не фильтруется: singleton обслуживает все узлы. `map-config-changed`
      остаётся. Покрытие записей гарантировано M1 (PTZ-калибровка, привязки, политика).
      Обновить комментарии в `TtlCache`, `TrackSettingsCache`, `SlaveBindingCache`,
      `TrackingReconciler`, `TrackingSessionManager`.
- [x] **VmsUtils** (`MediaMtxConfigSubscriber.cs`, `MediaMtxServerCache.cs`, `Program.cs`):
      - подписка на `device-config-changed` вместо `server-config-changed`; фильтр `kind`
        (пустой/`camera`), `device_ids=[]` → `Clear()`, иначе `Invalidate(id)`;
      - реплика-безопасная инвалидация по образцу `web_srv` `OnvifRouter`: в
        `MediaMtxServerCache` добавить `DaprClient` и `StateStoreName`, чтение
        `device-config-version` не чаще раза в 5 секунд (первое чтение запоминает версию без
        сброса, смена версии — `Clear()`), плюс TTL записи 60 секунд как backstop при
        недоступном state store; TTL — максимальный возраст записи с момента её получения, а не
        период фоновой проверки; null-ответы кэшируются так же; сбой чтения не обновляет
        отметку времени; гонка «первое чтение версии / смена версии / параллельная загрузка»
        не должна оставлять в кэше ответ, полученный до инвалидации (поколение кэша или
        проверка версии после загрузки; отдельный тест на этот сценарий);
      - конкурентные обращения: после `Clear()` или истечения TTL несколько одновременных
        вызовов `GetAsync` для одной камеры не должны слать стадо `GetOrAssignMediaMtxServer` —
        коалесцировать загрузку по ключу (per-key lock/single-flight по образцу
        `MediaMtxPathSnapshotCache`); пробу версии сделать неблокирующей для горячего пути
        (`WaitAsync(0)` как в `OnvifRouter`, проверка не чаще интервала);
      - pub/sub-подписка остаётся быстрым путём для той реплики, которой досталось событие;
        дублирующий сброс безопасен.
- [x] **video_srv** (`video_srv/config_subscriber.{h,cpp}`, `grpc_layer/cfg_client.{h,cpp}`,
      `video_srv/CMakeLists.txt`, `main.cpp`):
      - подключить `nlohmann_json` (`find_package(nlohmann_json CONFIG REQUIRED)` + линковка
        `nlohmann_json::nlohmann_json`; пакет уже есть в общем дереве vcpkg — roitrc его
        использует; ta-deps не пересобирать);
      - подписки: `device-config-changed`, `camera-runtime-changed`, `storage-config-changed`;
        старую `server-config-changed` и ручной `read_json_string_field` удалить;
      - `device-config-changed`: игнорировать `kind` не пустой и не `camera`; если
        `container_ids` не пуст и не содержит `APP_ID` — игнорировать; `device_ids=[]` —
        полная сверка узла (`reload_cameras()`), иначе — обновить только названные камеры;
      - `camera-runtime-changed`: игнорировать чужой `server_id`; `camera_ids=[]` — полная сверка,
        иначе — только названные;
      - адресное обновление: новый `cfg_client::get_camera(id, camera_entry&, error&)` через
        `GetDevice`; для каждой камеры: найдена, `enabled`, `container_id == server_id` —
        `configure_camera`; не найдена/выключена/уехала на другой узел — `remove_camera`
        (для перенесённой старой ноды это удаление). Ошибка RPC `GetDevice` не должна снимать
        камеру — залогировать и оставить текущую конфигурацию до следующего события/полной сверки;
      - полная сверка остаётся tolerant к ошибкам `ListDevices`/`GetDevice`, но RPC-ошибка
        `GetDevice` сохраняет камеру в работающем наборе (иначе временный сбой VmsCfg снимал бы
        поток до следующего события); ошибка `ListMediaMtxServers` не применяет конфигурацию
        камер с пустой картой MediaMTX;
      - [x] **периодическая сверка — предусмотреть архитектурно уже сейчас**, не откладывая до
        эксплуатации: `ListDevices` отдаёт `DeviceSummary.config_revision`, поэтому сверка
        сравнивает ревизии (плюс новые/пропавшие камеры) и зовёт `GetDevice` только для
        изменившихся; таймер с интервалом-константой (5 минут), включён по итогам M5
        (`k_periodic_resync_enabled = true`); все декларативные камерные записи двигают
        ревизию (решение 2);
      - логи: сколько камер и по какому событию обновлено.
- [x] **VmsAnalyticsSingleton** — переведён на `device-config-changed` коммитом `1278442a`
      (если ревью идёт по GitHub `master`, там его ещё нет до push); в M2 проверить, что
      после M1 приходят все конфигурационные события — инвалидация `CameraServerCache` при
      переносе камеры, смене MediaMTX-строки и правке профиля записи, и что событие с
      `device_ids=[]` (смена MediaMTX-строки, `EnrollNode`/`RemoveNode`) действительно
      очищает весь `CameraServerCache` (при необходимости — тест на обработчик).
- [x] **VmsOnvif / VmsMap / web_srv** — кода не менять; проверить, что новые публикации
      (ONVIF-настройки, PTZ, потоки) дают им свежие данные (version key / инвалидация).

### M3. Удалить `server-config-changed`

- [x] До удаления `ConfigNotifier` вынести общую инфраструктуру (сделано в M1 — `VmsCfgBusSettings`): `PUBSUB_NAME` и
      `DAPR_STATE_STORE_NAME` сейчас берутся из `ConfigNotifier.PubSubName`/
      `ConfigNotifier.StateStoreName`, а ими пользуется `CfgServiceImpl` для
      `camera-state-changed`, `analytics-watch-changed`, `recording-schedule-changed`,
      `subscriptions-version` и `ms-status`. Завести общий компонент/хелпер настроек VmsCfg
      (или брать env там же, как это уже делают `DeviceSettingsNotifier`/`StorageServiceImpl`)
      и не смешивать его с `RuntimeConfigNotifier`; перевести на него `CfgServiceImpl`,
      `RuntimeConfigNotifier`, DI и тесты.
- [x] Удалить из VmsCfg временные публикации старой темы, `ConfigNotifier` и `IConfigNotifier`;
      DI и тесты перевести на `DeviceConfigNotifier`/`RuntimeConfigNotifier`.
- [x] Удалить оставшиеся подписки и константы старой темы в коде (комментарии VmsOnvif/web_srv тоже обновлены).
- [x] `grep -rn "server-config-changed" .` (кроме `docs/plans/archive/`, истории и этого плана) не
      должен находиться — код и документация обновлены в M4.

### M4. Документация и инструменты

- [x] `CLAUDE.md`:
      - раздел «Config-change events are addressed to a node, not to a camera» переписать под
        `device-config-changed` (все виды, полный набор полей, версия) и
        `camera-runtime-changed` (только runtime; адресация `server_id`/`camera_ids`);
      - примеры в «Inter-service communication» (`InvalidateFsCache` → …) и упоминание в
        «Square merges into ta_vms» (`server-config-changed` → `device-config-changed`).
- [x] `docs/maps/states-and-alarms.md` (VmsOnvif реагирует на `device-config-changed`),
      `docs/maps/tracks.md` (`TrackSettingsCache` — `device-config-changed`),
      `docs/maps-and-plans.md` (обоснование отдельной `map-config-changed`),
      `docs/test-camera-from-file.md` и `docs/archive-gap-recovery-testing.md` (примеры curl →
      `device-config-changed` с `{kind, integration, device_ids, container_ids}`).
- [x] `scripts/set-file-camera-clip.sh` — публиковать `device-config-changed`
      (`kind=camera`, `integration=onvif`, `device_ids=[camera]`, `container_ids=[server]`).
- [x] `docs/maps/devices.md` и `docs/architecture/*` — проверить упоминания событий камер.

### M5. Проверки

- [x] Сборка: `dotnet build dotnet/ta_vms.sln` (успешно), `cmake --build video_srv/build --target vms`
      (успешно).
- [x] Тесты: `VmsCfg.Tests` 214/214, `VmsFs.Tests` 18/18, `VmsPtzTrackingSingleton.Tests` 127/127,
      `VmsUtils.Tests` 4/4, `VmsAnalyticsSingleton.Tests` 29/29, `VmsOnvif.Tests` 81/81,
      `VmsMap.Tests` 793/793, `VmsSingleton.Tests` 40/40, `web_srv.Tests` 113/113 (все проходят;
      Postgres-тесты VmsCfg запускались с `VMS_CFG_TEST_DSN`).
- [x] Живой dev-стек (`scripts/dev-up.sh`), сценарии:
      - правка одной камеры (поток, ONVIF poll, PTZ-политика/привязка) — video_srv применил ровно
        1 камеру по адресному событию, перезапустил только её поток; VmsPtzTrackingSingleton
        подхватил политику без рестарта; VmsFs/VmsOnvif подписаны и инвалидируют кэши (VmsOnvif
        логирует `ONVIF caches invalidated for 1 camera(s)`). Калибровка на живом железе не
        проверялась — PTZ-камеры на стенде нет (покрыто `VmsCfg.Tests` и `VmsPtzTrackingSingleton.Tests`);
      - перенос камеры `vms` → `vms-2` → обратно — старая нода сняла камеру (`moved to another
        server`), при возврате подняла; VmsOnvif инвалидировал 1 камеру; VmsMap пересинхронизировал
        8 устройств; вторая нода `vms-2` не поднимается (`scripts/dev_stack.py`: её launch-конфигов
        нет), поэтому подъём на новой ноде проверен адресацией события и unit-тестами;
      - удаление и выключение камеры — video_srv снял камеру, VmsOnvif инвалидировал кэш; включение
        подняло поток обратно;
      - граница окна расписания и активация/истечение alarm override — VmsSingleton объявил
        переходы, video_srv получил `camera-runtime-changed` и перечитал 1 камеру (плюс
        `device-config-changed` при назначении расписания); `schedule_active`/override в БД
        переключаются;
      - правка строки MediaMTX — video_srv выполнил полную сверку, все 8 камер;
      - реплики VmsUtils: второй экземпляр `vmsutils` запущен вручную на 5159; после смены
        `api_port` строки Default (`9997` → `9996` → `9997`) обе реплики в течение 7 с увидели
        смену (одна по pub/sub, другая по `device-config-version`) и вернули `success=false`/`true`
        с MediaMTX API; параллельный залп и гонка первого чтения версии с инвалидацией/загрузкой
        покрыты `VmsUtils.Tests`;
      - правка и удаление `RecordingProfile` — video_srv получил адресные события для камеры,
        использующей профиль (1 камера), без правки самой камеры;
      - **намеренно пропущенное событие** video_srv (правка потока + сдвиг `config_revision` в БД
        без публикации) — периодическая сверка (5 мин, `k_periodic_resync_enabled = true`)
        восстановила камеру: `resync (periodic): ...`, поток перезапущен на новый URL;
      - `fire_panel_bench.py all --skip cold` (dev-стековый адаптер — `cold` требует compose-пару
        по README) — зелёный; на этом стенде BACnet-симулятор пришлось запустить с публикацией
        UDP только на `127.0.0.1`, иначе `127.0.0.2` в сценарии `reconfigure` достигает
        `0.0.0.0:47808`. Камерная страница админки (Playwright: login → `/admin/devices` →
        Cameras → vms) показывает `cam1…cam5`, ошибок страницы нет.
- [x] **Периодическая сверка включена по умолчанию** (`k_periodic_resync_enabled = true`): тест
      пропущенного события показал, что без неё состояние восстанавливалось бы только рестартом.
- [x] Устранена находка живого запуска: `DAPR_STATE_STORE_NAME` отсутствовал в launch-конфигурации
      VmsUtils в `.vscode/launch.json` (в `.env` и `../ta_install/.env` он уже был) — добавлен,
      иначе сервис падал на старте из-за обязательной переменной.

### Пост-ревью исправления

По итогам первого ревью ветки `camera-config-events-m5`:

- [x] **video_srv: ошибка `GetDevice` не снимает камеру.** `cfg_client::list_cameras` различает
      «RPC-ошибка» и «не найдена» и возвращает `camera_list` с `rpc_failed_ids`; полная сверка
      сохраняет такие камеры в `expected_ids` и не переписывает их ревизии. Адресное обновление
      при ошибке RPC тоже забывает ревизию камеры, чтобы периодическая сверка повторила попытку.
- [x] **video_srv: ошибка `ListMediaMtxServers` не применяет пустую карту MediaMTX.** При
      сбое RPC `configure_entry` пропускается (текущие URL/transcode потоков сохраняются, новые
      камеры не настраиваются без маршрутизации); ревизия не обновляется, сверка повторит
      применение.
- [x] **`config_revision` двигается на всех декларативных камерных записях атомарно.**
      Изменение и bump ревизии затронутых камер выполняются в одной транзакции/одном SQL
      операторе в `CameraStorage` (потоки, профили, ONVIF, PTZ, первое назначение MediaMTX,
      строки MediaMTX) и `ScheduleDb` (назначение, изменение и удаление расписания). Ошибка
      bump больше не проглатывается: запись и ревизия фиксируются вместе или откатываются
      вместе. Покрыто Postgres-тестами на каждую ветку.
- [x] **Удаление профиля/расписания/MediaMTX сериализовано с конкурентным назначением.**
      Удаляющая строка блокируется `SELECT ... FOR UPDATE` в той же транзакции до сбора зависимых
      камер; конкурентное назначение либо успевает до сбора, либо падает по FK после удаления, и
      не может остаться без bump ревизии и события.
- [x] **Истечение alarm override переживает рестарт VmsSingleton с монотонным поколением.**
      Новая таблица `alarm_override_expiry_pending` (миграции `0008`, `0009`, `0010`):
      `ClearAlarmOverrideAsync` в одном statement очищает override и пишет/обновляет
      pending-камеру; generation выделяется последовательностью
      `alarm_override_expiry_generation_seq`, поэтому не повторяется даже после удаления
      pending-строки по ack (нет ABA); `ExpireAlarmOverrides` возвращает `pending` с
      поколениями; ack вынесен в отдельный RPC `AcknowledgeAlarmOverrideExpiry` и удаляет только
      совпавшую пару `(camera_id, generation)`. Обычный `NotifyCameraRuntimeChanged` больше не
      ack-ает outbox. Тесты: Postgres-сценарий «очистка → рестарт → отказ публикации → повторное
      истечение → устаревший ack → ack → новое истечение → запоздавший ack → новый ack» и тест
      `AlarmOverrideExpiryServiceTests` на повтор pending после рестарта и отправку токена.
- [x] **Первое назначение MediaMTX сериализовано.** `GetOrAssignMediaMtxServerAsync` читает и
      блокирует строку `camera_setup` через `FOR UPDATE` в транзакции, затем перечитывает
      назначенный сервер отдельным statement (обход EPQ-особенности LEFT JOIN после ожидания
      блокировки). Конкурентные первые вызовы для одной камеры выбирают один сервер, один
      получает `Assigned=true` и публикует событие, остальные видят уже назначенный сервер.
      Покрыто Postgres-тестом на 8 одновременных вызовов.
- [x] **Согласованное развёртывание VmsCfg и VmsSingleton.** Поле 2 ответа
      `ExpireAlarmOverridesResponse` сменило форму на `PendingAlarmOverride` и добавлен RPC
      `AcknowledgeAlarmOverrideExpiry`; смешанные старые/новые версии этих двух сервисов не
      поддерживаются и разворачиваются вместе.
- [x] **`video_srv`: отключённая камера не сохраняется при ошибке `GetDevice`.** `list_cameras`
      пропускает сводки `summary.enabled() == false` до `GetDevice`, поэтому отключённая камера
      удаляется по одной сводке, а RPC-ошибка по ней не попадает в `rpc_failed_ids`.
- [x] **План приведён к факту:** решение 2 про `config_revision`, раздел «Риски» и описание
      периодической сверки соответствуют реализации, включая атомарность bump, блокировки
      удаления и поколения outbox.
- Тестовые замечания ревью (тихий пропуск Postgres-тестов без DSN как общая конвенция
  `VmsCfg.Tests`, отсутствие C++-тестов video_srv, `Task.Delay` в тесте VmsUtils) оставлены
  как известные ограничения тестовой инфраструктуры: новых C++-тестов в репозитории нет, а
  Postgres-тесты VmsCfg в CI не запускаются отдельной джобой.

## Риски

- **Пропущенный путь записи** оставит потребителя со старым кэшем. Снимается инвентаризацией
  таблицы выше, удалением `InvalidateFsCache` (компилятор укажет все места) и сценариями M5.
- **video_srv и частичное обновление**: ошибка `GetDevice` во время события не удаляет камеру
  (адресное обновление и полная сверка сохраняют её; отключённая по сводке камера удаляется),
  ошибка `ListMediaMtxServers` не применяет пустую карту MediaMTX. Пропущенное
  declarative-событие лечится периодической сверкой раз в 5 минут (`k_periodic_resync_enabled =
  true`) через `config_revision`, который двигают все декларативные камерные записи в одной
  транзакции с записью; runtime-события восстанавливаются повтором владельца перехода
  (`RecordingScheduleService`, `AlarmOverrideExpiryService`) и durable pending-маркером с
  монотонным sequence-поколением и отдельным ack истечения alarm override. VmsCfg и
  VmsSingleton с новой формой proto разворачиваются согласованно.
- **VmsUtils**: чтение версии раз в 5 секунд на реплику — один дешёвый get в state store; TTL
  60 с ограничивает устаревание при недоступном state store.
- **Смена классификации PTZ** противоречит записи в архивном D1/D2; это сознательное решение,
  зафиксированное здесь и в CLAUDE.md.
