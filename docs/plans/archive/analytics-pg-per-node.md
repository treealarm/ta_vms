# Аналитика на узел (этап 4)

**Начат 2026-12-23. Закрыт 2026-12-23.** Ветка `analytics-pg-per-node` от свежего `master`,
смержена в `master` 2026-12-23. Это этап 4 плана
[`docs/future_plans/legacy/15-distributed-analytics.md`](../../future_plans/legacy/15-distributed-analytics.md);
этапы 1–3 закрыты и лежат в
[`archive/analytics-pg-identity.md`](analytics-pg-identity.md),
[`archive/analytics-pg-search.md`](analytics-pg-search.md) и
[`archive/analytics-pg-idempotency.md`](analytics-pg-idempotency.md). Этап 5 (протокол
воркера) остаётся в плане 15 и в эту ветку не входит.

Цель этапа: `VmsAnalytics` становится экземпляром на узел (как `VmsOnvif`): камеру ведут только
воркеры её узла, кропы и геометрия архива пишутся на диск узла процессом на этом узле, узловые
app id и воркеры, маршрутизация вызовов по узлу камеры и веер живых потоков. Общая база на core
пока остаётся одна — идентичность, сессии, поиск и журнал доставок по-прежнему общие на
развёртывание; модель данных при этом узловая (строка знает свой узел), чтобы этап 4 не
противоречил горизонту автономных узлов.

## Проверено перед началом

- В `docker-compose.distributed.yml` `vmsanalyticssingleton` сейчас только на core; на узле его,
  воркера и `roitrc` нет. Воркер в dev/standalone — `analytics-worker`.
- Узел в реестре VmsCfg — строка `media_server_node` (`server_id`, `fs_id`, `onvif_id`,
  `logger_id`, `roi_id`, `name`, `address`, `media_mtx`, `configured`, `enrolled_at`).
  `MEDIA_SERVER_PAIRS` задаёт до четырёх обязательных частей и необязательный пятый `roi_id`;
  `EnrollAsync` создаёт строку узла из `NodePackage.Pair(name)`.
- `NodePackage.AppIdPrefixes` — ровно app id узла в `windows/config/services.json`; по нему core
  подписывает Sentry-токены узлу. Проверку равенства держат `VmsCfg.Tests/NodePackageTests` и
  `../ta_install/windows/TaVmsHost.Tests` (`CorePackage`, `DistributedTests`,
  `StackConfigTests`).
- `VmsOnvif` и `VmsPtzTrackingSingleton` берут один `DAPR_ANALYTICS_APP_ID` из env; `web_srv` и
  `VmsSingleton` — тоже. Узел камеры уже умеют определять `OnvifRouter` (web_srv, через
  `device-config-version` и `CameraManager`) и `CameraPtzRouter` (PTZ, через
  `ListMediaServers`).
- `web_srv` реплицируем и публикации/подписки не держит (правило CLAUDE.md): реестр узлов он
  читает опросом (`ServerPairInitializer`, раз в 30 с); живой поток `DeviceIoLiveController`
  уже делает веер по `AllOnvifIds` с независимыми насосами на узел — образец для веера аналитики.
- `DetectionHistoryPurger`, `CropJanitor`, `AnalyticsOperationCleanup` читают общую таблицу
  `detections` и удаляют файлы по локальному корню хранилища. У `storage` нет поля узла: в
  развёртывании корень хранилища — диск машины; удаление строки, чей файл лежит на другой машине,
  прошло бы как «файла нет» и осиротило файл. Поэтому строке нужен владелец-узел (ниже).
- `VmsCfg.ListAnalyticsWatches` отдаёт все watches без фильтра по узлу, а payload
  `analytics-watch-changed` и `camera-state-changed` — только id камеры. `device-config-changed`
  несёт `container_ids` (узел камеры и старый узел при переносе; пустой список — без адресации).

## Переименование и узловые app id

`VmsAnalyticsSingleton` больше не singleton, поэтому по правилу CLAUDE.md («Naming rule») он
переименовывается в `VmsAnalytics`, а app id меняется:

- `ta_vms`: каталог `dotnet/video/VmsAnalytics`, проект `VmsAnalytics.csproj`, namespace
  `VmsAnalytics`, тесты `dotnet/video/VmsAnalytics.Tests` (`VmsAnalytics.Tests.csproj`,
  namespace `VmsAnalytics.Tests`), образ `treealarm/vmsanalytics` (`Dockerfile` →
  `VmsAnalytics.dll`). Механическая замена ссылок: `dotnet/ta_vms.sln`, `dotnet/dapr.yaml`,
  `docker-compose.yml` (сервис `vmsanalytics`, sidecar `vmsanalytics-dapr`),
  `scripts/dev_stack.py`, `.github/workflows/images.yml` и `tests.yml`, `.vscode/launch.json`
  и `tasks.json`, `README.md`.
- App id: **standalone/dev/core — `vmsanalytics`**, **узел — `vmsanalytics-<name>`** (по общему
  правилу узловых сервисов: core — это узел `vms` с базовыми app id, узел `hall` —
  `vms-hall`/`vmsonvif-hall`, значит `vmsanalytics-hall`). Образ и имя compose-сервиса узла —
  `node-vmsanalytics`, как `node-vmsonvif`.
- `OWN_SERVER_ID` становится **обязательной** переменной `VmsAnalytics` (`Require`, без
  молчаливого значения по умолчанию): `vms` на standalone/core, `vms-<name>` на узле.
  `Program.cs` проверяет её на старте.
- Воркеры каждой машины перечисляет её собственный `DAPR_ANALYTICS_WORKER_APP_IDS`:
  standalone/core — `analytics-worker`, узел — `analytics-worker-<name>`. На узле воркер
  запускается рядом с `VmsAnalytics` (в `docker-compose.distributed.yml` и в пакете узла), и его
  `ANALYTICS_ADVERTISE_HOST` — адрес узла (`${DAPR_HOST_IP}`), чтобы media server узла
  публиковал поток локально. В Windows воркера нет (нет сборки video_a), поэтому
  `windows.env` оставляет `DAPR_ANALYTICS_WORKER_APP_IDS=` пустым; `VmsAnalytics` на Windows
  узле работает в ONVIF-режиме (боксы и события камеры), как сейчас на standalone.
- `DAPR_ANALYTICS_APP_ID` удаляется отовсюду: из `.env` (`ta_vms` и `../ta_install`), из кода
  `web_srv`, `VmsPtzTrackingSingleton`, `VmsSingleton`, `VmsOnvif` и из `launch.json`.
  Единственный адрес аналитики на всё развёртывание больше не выражает маршрут «аналитика
  моего/этого узла» — его заменяет реестр узлов (ниже).
- **Старые очереди RabbitMQ.** После смены app id на существующих установках остаются durable
  очереди `vmsanalyticssingleton-*` (и старый токен `tokens/vmsanalyticssingleton.token`).
  Очереди удаляются при обновлении по runbook в `../ta_install/README.md` (Management UI на
  core, `127.0.0.1:15672`, удалить `vmsanalyticssingleton-*`); автоматически их не чистим —
  это разовая операция миграции установки, как и смена app id. Обратная совместимость со старым
  app id не держится (релиза с распределённой аналитикой не было).

## Реестр узлов: `analytics_id`

Реестр VmsCfg — единственное место, где записано, какая аналитика принадлежит узлу (как
`onvif_id` и `roi_id`).

- `proto/vms_cfg.proto`:
  - `MediaServerNode` получает `string analytics_id = 7;` — «экземпляр `VmsAnalytics`, который
    обслуживает камеры этого узла; пусто — узел без аналитики (как пустой `roi_id` — узел без
    ROI), его камеры не ведутся и в веер не входят».
  - `ListAnalyticsWatchesRequest` получает `optional string server_id = 2;` — фильтр watches по
    узлу камеры (см. «`VmsAnalytics` на узле»).
- `dotnet/core/VmsCfg/Grpc/migrations/0012_node_analytics.sql`:

  ```sql
  ALTER TABLE media_server_node
    ADD COLUMN analytics_id text NOT NULL DEFAULT '';
  -- Узлы, уже зачисленные по сети, получают согласованное имя аналитики своего узла; строка
  -- самого ядра (configured) получает значение из MEDIA_SERVER_PAIRS при ближайшем старте.
  UPDATE media_server_node
  SET analytics_id = 'vmsanalytics-' || name
  WHERE NOT configured AND analytics_id = '';
  ```

- `MEDIA_SERVER_PAIRS` получает **необязательную шестую часть** `analytics_id`:
  `server_id:fs_id:onvif_id:logger_id[:roi_id[:analytics_id]]`. Первые четыре части
  обязательны, пятая и шестая могут быть пустыми (`vms:vmsfs:vmsonvif:vmslogger::vmsanalytics`
  на Windows-ядре без ROI). Разбор в `NodeRegistry.ConfiguredPairs()` (кортеж дополняется
  `AnalyticsId`), запись в `SeedConfiguredAsync` (`analytics_id = excluded.analytics_id`).
  Примеры значений: dev/standalone `vms:vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics`; core
  distributed `vms:vmsfs:vmsonvif:vmslogger::vmsanalytics`; Windows standalone
  `vms:vmsfs:vmsonvif:vmslogger::vmsanalytics`.
- `NodePackage`: `AppIdPrefixes` получает `vmsanalytics` (узел Windows тоже запускает
  `vmsanalytics-<name>` в ONVIF-режиме, поэтому app id в манифесте и в списке токенов совпадает);
  дополнительно пакет подписывает токен `analytics-worker-<name>` — воркер есть только в
  Linux-профиле узла, в `windows/config/services.json` его нет. `Pair(name)` возвращает и
  `AnalyticsId = "vmsanalytics-" + name`; `EnrollAsync` пишет его в строку узла. Тесты
  `VmsCfg.Tests/NodePackageTests` и `../ta_install/windows/TaVmsHost.Tests` (`CorePackage`,
  `DistributedTests`, `StackConfigTests`) обновляются под новый список app id и токенов.
- `CfgServiceImpl.ListMediaServers` и `VmsCfgDbContext.DbMediaServerNode` отдают `analytics_id`.

Как им пользуются вызывающие:

- `VmsOnvif` — аналитика **своего** узла (по `OWN_SERVER_ID`);
- `web_srv`, `VmsPtzTrackingSingleton` — аналитика **узла камеры** (через `ListMediaServers` и
  `OnvifRouter`/`CameraPtzRouter`), плюс список всех экземпляров для веера;
- `VmsSingleton` (`AnalyticsDeviceHistoryOwner`) — все экземпляры (см. «Маршрутизация»).

## `VmsAnalytics` на узле

- `AnalyticsWatchCache` запрашивает `ListAnalyticsWatches` с `server_id = OWN_SERVER_ID`; VmsCfg
  в SQL фильтрует по `camera_setup.server_id` (join `db.AnalyticsWatches` с `tb.CameraSetups`;
  активные камеры и `camera_id`-фильтр сохраняются). В кэше — только watches своего узла; при
  переносе камеры она уходит/приходит по сигналу (`device-config-changed` с нашим
  `container_ids` или `analytics-watch-changed`), как сейчас по любому сигналу.
- `WatchReconciler` дополнительно проверяет, что разрешённый media server камеры равен
  `OWN_SERVER_ID`; если нет (гонка со старым кэшем, только что перенесённая камера) — пропускает
  камеру и не заводит/не переносит watch. Выбор воркера остаётся rendezvous hash по
  `DAPR_ANALYTICS_WORKER_APP_IDS` этой машины — то есть только по воркерам своего узла.
  `DetectionStreamConsumer` получает потоки только от своих воркеров; событие от камеры, которой
  нет в узловом кэше, отсекается уже существующей проверкой.
- `AnalyticsWatchSubscriber`:
  - `device-config-changed`: после проверки `kind` (только `camera` или пустой) — **фильтр
    `container_ids`**: если список не пуст и не содержит `OWN_SERVER_ID` (сравнение без учёта
    регистра, как у остальных узловых кэшей), событие сразу `Success`, без сброса
    `CameraServerCache` и без refresh. Пустой список — неадресованное событие, обрабатывается
    как раньше; событие переноса камеры с A на B несёт оба узла, поэтому его видят оба.
  - `analytics-watch-changed` и `camera-state-changed` несут только id камеры, без узла: они
    остаются сигналом на refresh списка (сервер уже отфильтрован по узлу), лишних запросов в
    VmsCfg на это нет.
  - `storage-config-changed` — общий для развёртывания список хранилищ, сбрасывает кэш как сейчас.
- Каждый узел — свой app id, значит своя очередь pub/sub: каждое событие получает каждый
  экземпляр, узловой отсев идёт до работы. Один и тот же app id на двух машинах не запускается
  (шаг «узел = свой app id»).
- `EmbeddingSearchIndexer` теперь работает на каждом экземпляре, но это безопасно: сборка HNSW
  уже сериализована `pg_try_advisory_lock`, повторная проверка `pg_class` делает второй проход
  no-op; реестр пространств (`embedding_spaces`) — общий, `INSERT … ON CONFLICT DO NOTHING`.
  Поиск и идентичность по-прежнему в общей базе core — запрос может обслужить любой экземпляр.

## Владение строками и файлами кропов: `0004_node_ownership.sql`

На диске узла лежат только его кропы, а таблица `detections` общая. Чтобы очистка одного узла не
трогала строки и файлы другого, пишущий экземпляр фиксирует узел в строке (и в журнале доставки):

```sql
ALTER TABLE detections
  ADD COLUMN server_id text NOT NULL DEFAULT 'vms';
ALTER TABLE detections ALTER COLUMN server_id DROP DEFAULT;

ALTER TABLE detection_deliveries
  ADD COLUMN server_id text NOT NULL DEFAULT 'vms';
ALTER TABLE detection_deliveries ALTER COLUMN server_id DROP DEFAULT;
```

- Значение — `OWN_SERVER_ID` пишущего экземпляра (`vms`, `vms-hall`, …). Старые строки
  получают `'vms'`: до этапа 4 `VmsAnalyticsSingleton` жил только на core (в distributed
  развёртывании) или на единственной машине, то есть писал узел `vms`.
- EF-модель `AnalyticsDbContext`: `DbDetection.ServerId`, `DbDetectionDelivery.ServerId`;
  `DeliveryRecord` получает `ServerId`; `DetectionDraft` получает `ServerId`;
  `DetectionSaveService` (через конструктор — `ownServerId`) пишет `server_id` при
  `InitializeAsync` (insert) и при вставке строки детекции. Схема `0004` добавляется к
  миграциям `0000`–`0004` в `AnalyticsPostgres` (обычный и `OpenTwoDatabasesAsync`);
  существующие Postgres-тесты проверяют заполнение `server_id`.
- Кропы пишутся как раньше: `storage_id` + относительный `crop_path` на основном хранилище
  камеры (корень хранилища — диск узла). После переноса камеры A→B новые строки и кропы пишет B
  (`server_id` B), старые остаются за A (`server_id` A, файлы на диске A).

### Владелец доставки неизменяем после `InitializeAsync`

Ключ доставки — `(camera_id, track_id, kind, detected_at)` — общий на развёртывание и
`server_id` в него не входит. Владельца фиксирует **первая** попытка, создавшая строку журнала
(`INSERT … ON CONFLICT DO NOTHING` с `server_id = ownServerId`); дальше `server_id` строки
журнала не обновляется никогда. Повтор (в том числе на другом узле после переноса камеры)
читает `DeliveryRecord.ServerId` и использует **его**:

- запись `object_id`/`event_id` и выбор сессии — общие (БД), выполняются с тем же ключом;
- **локальный диск трогает только владелец** (`owner == ownServerId`). Если повтор пришёл на
  другой узел:
  - `crop_state = done` — этап не повторяется, поля `storage_id`/`crop_path` (или оба NULL)
    берутся из журнала;
  - `crop_state = pending` — кроп не создаётся: этап переводится в `done` с NULL-полями (нет
    записи на чужой диск и ложного `storage_id` чужого узла);
  - `crop_state = started` — замороженные владельцем `storage_id`/`crop_path` сохраняются и
    переводятся в `done` как есть, без записи файла с этого узла: если владелец успел записать
    файл, он доступен через `server_id` владельца; если нет — кропа нет (строка с
    `storage_id`/`crop_path`, файл отсутствует, `GetDetectionCrop` вернёт пустой JPEG, очистка
    владельца сочтёт отсутствующий файл удалённым);
- `RetainEvent` идемпотентен по `delivery_key` на стороне VmsFs (этап 3) и вызывается текущим
  экземпляром через VmsFs текущего узла камеры с тем же `delivery_key` — повтор не создаёт
  второго эпизода, даже если камера уже на другом узле;
- готовая строка детекции получает `server_id = owner` (владелец журнала), а не
  `ownServerId` выполняющего повтора; `uid` один и тот же; `DetectionDraft.ServerId` берётся
  из `DeliveryRecord.ServerId`;
- замок доставки — сессионный advisory lock общей БД: повтор на другом узле так же ждёт
  владельца или продолжает после его падения.

Отдельный unit-тест: A инициализирует доставку и падает на кропе (`pending`/`started`), B с тем
же ключом доводит её — журнал и строка детекции остаются за A, B не пишет файл, `RetainEvent`
вызван с тем же `delivery_key`, итог один `uid`; и обратный случай, когда B пришёл после
`done` A — `AlreadySaved`, владелец и поля кропа не меняются.

Что ограничивается владельцем:

- `DetectionSaveService`/`DetectionCropWriter` — без изменений пути; журнал уже хранит
  `storage_id`/`crop_path` выбранного экземпляра и его `server_id`, повтор на своём узле
  доводит тот же файл, на чужом — не пишет диск (см. «Владелец доставки неизменяем»).
- `AnalyticsOperationCleanup`: брошенные частичные доставки выбираются с
  `server_id = OWN_SERVER_ID` (файлы и `.tmp` — на своём диске); удаление устаревших
  `object_sessions` общее и идемпотентное (сессия — не файл, любая нода может удалить
  просроченную; батчевое удаление через SQL/EF переносит гонку как повторный no-op).
- `CropJanitor`: строки и файлы только `server_id = OWN_SERVER_ID`; возрастной порог и
  вычисление размера под `ANALYTICS_CROP_MAX_BYTES` — по своим строкам (диск узла свой).
- `DetectionHistoryPurger`: выбирает и удаляет строки камеры только со своим `server_id`
  (файлы — на своём диске). `PurgeDeviceHistoryBatch` вызывается на **всех** экземплярах
  аналитики (веер из VmsSingleton, ниже), поэтому история камеры, перенесённой A→B, вычищается
  и на A (старые строки), и на B (новые). `IObjectIdentityStore.ListEventIdsAsync` и все чтения
  истории камеры не фильтруются по узлу — история общая.
- `AnalyticsEventPublisher`: быстрый путь (`Offer(uid)`) и так принадлежит сохранившему
  экземпляру; sweep неподписанных строк (`map_event_at IS NULL`) ограничивается
  `server_id = OWN_SERVER_ID`, чтобы узлы не публиковали чужие детекции дважды (VmsMap
  по-прежнему дедуплицирует по `detection_uid`, но лишний трафик не нужен).
- `GetDetectionCrop`: `GetDetectionCropResponse` получает `string server_id = 3;` — узел,
  написавший строку (пусто для неизвестной детекции). Сам `AnalyticsServiceImpl` читает файл
  только со своего локального корня; `server_id` позволяет вызывающему адресовать правильный
  экземпляр (ниже).

## Маршрутизация вызывающих

Все адреса аналитики берутся из `ListMediaServers` (реестр VmsCfg), по узлу камеры или списком
всех экземпляров; `DAPR_ANALYTICS_APP_ID` больше не читается.

### `VmsOnvif` — своя аналитика узла

- `VmsOnvif.ServerPairRegistry.InitAsync` уже читает строку своего узла по `OWN_SERVER_ID`;
  дополнительно запоминает `AnalyticsId`. `OnvifMetadataIngestor` и `OnvifLiveEventForwarder`
  получают клиент этого узла через провайдер, заполненный после `InitAsync` (как FS-клиент).
  Пустой `analytics_id` — прежнее «нет аналитики, форвардинг выключен» (документированная
  опциональность, как раньше с пустым `DAPR_ANALYTICS_APP_ID`), с одной строкой в логе на
  старте. Ошибки и таймауты форвардинга — best-effort, как сейчас.
- `VmsOnvif` на узле шлёт `PushOnvifDetections`/`PushOnvifEvents` только экземпляру своего
  узла; других узлов это не касается.

### `web_srv` — по узлу камеры и веер

`ServerPairRegistry` получает карту `server_id → analytics_id` (`_serverToAnalytics`,
заполняется тем же `InitAsync`, что читает FS/ONVIF/Logger; обновление — существующий
`ServerPairInitializer` раз в 30 с). Карта — источник и одиночного адреса, и веера.

**Обновление реестра и ошибки.** `InitAsync` строит все новые словари локально и публикует их
одним присваиванием только после успешного `ListMediaServers`; ошибка чтения (VmsCfg/его
sidecar недоступны) оставляет предыдущий рабочий реестр нетронутым — его нельзя подменять
пустым, иначе живые SSE и потоки PTZ массово оборвутся. Изменение `analytics_id` у
существующего узла применяется на следующем успешном обновлении (старый экземпляр убирается
из веера, новый добавляется; открытые SSE не переоткрываются — насосы на изменённый набор
перестраиваются). Удаление узла и его `analytics_id` из реестра — тоже только по успешному
ответу VmsCfg; временная недоступность VmsCfg узел из веера не убирает. То же требование
зафиксировано для `AnalyticsInstanceRegistry` PTZ (ниже).

- `AnalyticsIdForServer(serverId)` — аналитика узла камеры;
- `AllAnalyticsIds` — различные `analytics_id` всех узлов (пустые пропускаются; одна и та же
  строка для нескольких узлов не дублируется);
- `AnalyticsClientFor(analyticsId)` — клиент на общем кэше `CallInvoker` (как `Invoker(fsId)`),
  чтобы не строить канал на каждый запрос.

Новый `AnalyticsRouter` в `web_srv` (по образцу `OnvifRouter`/`ServerPairRegistry`) отвечает за
выбор экземпляра и веер; клиенты создаются через него, контроллеры от одного клиента
отвязываются:

- **Узел камеры** — через `OnvifRouter.ResolveServerIdAsync(cameraId)` (кэш камеры→узел,
  сброс по `device-config-version`, тот же, что у ONVIF/PTZ) → `AnalyticsIdForServer`.
- `AnalyticsDetectionsController.ListDetections` — запрос к общей базе, обслуживает любой
  экземпляр: выбрать первый зарегистрированный, при `Unavailable`/`Cancelled`-не-отмене
  вызывающего — следующий; если аналитики нет — прежняя ошибка недоступности (503/ошибка gRPC
  маппинга), не пустой ответ.
- `GetDetectionCrop`:
  1. метаданные детекции (`camera_id`, `server_id`) читает любой экземпляр (это запрос к общей
     базе, `AnalyticsServiceImpl` отдаёт `camera_id` и `server_id` даже без JPEG);
  2. JPEG читается только у экземпляра узла `server_id` (если он отличается от ответившего) —
     файл лежит на диске исходного узла; после переноса камеры старые кропы остаются доступны
     через `server_id` старой строки. Неизвестный/удалённый узел — `NotFound` как при
     отсутствии кропа.
  - ACL-проверка (камера из `camera_id`) использует тот же путь метаданных.
- `SearchSimilarDetections`: сам поиск идёт по общей базе и может идти на любом экземпляре, но
  фолбэк «эмбеддинг по кропу» (`TryEmbedFromDetectionCrop`/`TryEmbedNearestTrackCrop`) читает
  локальный диск, а image-проба требует воркера. Поэтому проба маршрутизируется так:
  - `DetectionIdProbe` — на узел `server_id` пробы (метаданные через `GetDetectionCrop`, как
    выше); если узел не зарегистрирован — любой;
  - `ArchiveTrackProbe` — на узел камеры (`ResolveServerIdAsync`), иначе любой;
  - `ImageProbe` — перебор зарегистрированных экземпляров: узел без воркеров отвечает
    `photo search unavailable` / `kind space unavailable`, вызывающий пробует следующий
    (аналогично `ListDetections` перебирает экземпляры при `Unavailable`);
  - `other_model_candidates`, бюджет поиска и маппинг ошибок (`PROBE_NOT_FOUND`,
    `SEARCH_BUDGET_EXCEEDED`, `PROBE_NO_EMBEDDING`, `KIND_SPACE_UNAVAILABLE`) не меняются.
  - Известное ограничение: у `ArchiveTrackProbe` без сохранённого вектора после переноса камеры
    старый кроп лежит на прежнем узле; маршрут по текущему узлу камеры его не найдёт. При
    включённом `store_embeddings` проба идёт по векторам общей базы и от узла не зависит;
    межэкземплярный RPC за кропом в этап 4 не входит (вынесено в риски). Это явно
    документируется для оператора: `store_embeddings` определяет доступность поиска по
    архивной истории после переноса камеры (см. «Документация `ta_vms`» и «Риски»).
- `AnalyticsWatchController.GetActivity` (отладочное кольцо в памяти каждого экземпляра):
  веер по `AllAnalyticsIds`, каждый экземпляр возвращает до `limit` записей, контроллер сливает
  по `DetectedAt` по убыванию и берёт `limit`; недоступный экземпляр пропускается с логом
  (лучше неполная лента, чем 500).
- `PtzCalibrationService` (`EstimateGlobalMotion`) — перебор экземпляров до первого, где есть
  воркер (ответ без воркера `no analytics workers configured` — сигнал пробовать следующий);
  сам вызов без локальных файлов, поэтому любой узел с воркером подходит.
- **Живой веер** (`AnalyticsLiveController` — `/api/analytics/live` и `/live-events`):
  один SSE на браузера остаётся; `web_srv` открывает по `StreamCameraDetections` (или
  `StreamCameraEvents`) с пустым `camera_id` на каждый зарегистрированный экземпляр и сливает
  в один канал ответа. Отдельный насос на экземпляр: обрыв потока одного узла логируется и
  переподключается через 5 с, остальные продолжают работать; новый экземпляр из реестра
  (опрос `ServerPairInitializer`) подхватывается без переоткрытия SSE, исчезнувший —
  отменяется. Heartbeat раз в 15 с не даёт закрыть простаивающий SSE; ACL по-прежнему
  проверяется на каждое событие (`ScopeAsync`), порядок событий между узлами не гарантируется
  (внутри одного узла — как раньше). При пустом списке аналитики SSE остаётся открытым с
  heartbeat и ждёт появления экземпляров (браузер не переподключается в цикле).

### `VmsPtzTrackingSingleton` — веер живых детекций

- Удаляется `DAPR_ANALYTICS_APP_ID`; новый `AnalyticsInstanceRegistry` (VmsCfg
  `ListMediaServers`, обновление раз в 30 с и по `device-config-changed` через существующий
  `CameraConfigSubscriber`) даёт список `analytics_id`. Словарь заменяется только после
  успешного ответа VmsCfg; ошибка чтения оставляет прежний список (живой поток не рвётся
  массово из-за недоступного VmsCfg); изменение `analytics_id` существующего узла или
  удаление узла применяется на следующем успешном обновлении и перестраивает только его
  насос.
- `DetectionStreamClient.ConsumeAsync` открывает по `StreamCameraDetections` на каждый
  экземпляр и сливает их в один `Channel`; каждый насос переподключается со своей задержкой 5 с
  и не рвёт остальные; новый/исчезнувший экземпляр добавляется/отменяется при обновлении
  реестра. `ConsumeAsync` разбирает канал и вызывает `dispatch` **последовательно из одного
  цикла** — сохраняется прежний контракт однопоточного вызова для `TrackingSessionManager` и
  `DetectionTrackRecorder` (каждый из них и так вызывает `ConsumeAsync` сам и получает свой
  веер). Маршрутизация PTZ-команд по узлу камеры (`CameraPtzRouter` → `onvif_id`) уже есть и
  не меняется.

### `VmsSingleton` — очистка истории устройства

`AnalyticsDeviceHistoryOwner` перестаёт держать один клиент:
- кэш/список `analytics_id` из `ListMediaServers` (обновление при необходимости, не чаще
  раз в 30 с; ошибка чтения — `Remaining = true`, чтобы VmsCfg повторил очистку, а не счёл
  историю удалённой);
- `PurgeBatchAsync` вызывает `PurgeDeviceHistoryBatch` на каждом зарегистрированном
  экземпляре; `remaining = true`, если **любой** вернул `Remaining = true` **или** не ответил
  (таймаут/`Unavailable` логируется). Так история камеры, писавшаяся на прежнем узле после
  переноса, вычищается и там, и файлы удаляются только владельцами;
- при загруженном пустом списке аналитики (аналитика не настроена) — `false` без вызова;
- `PurgeDeviceHistoryBatch` на экземпляре, который камеру не видел и строк с её `server_id` не
  имеет, возвращает `false` (нечего чистить), поэтому лишние узлы ответят быстро.

### VmsMap

Подписка на `analytics-event` не меняется: публикуют все экземпляры, сообщение несёт
`detection_uid`, VmsMap дедуплицирует по нему (этап 1/3). Узловой фильтр VmsMap не нужен — карта
общая.

### Схема и протоколы

- `proto/vms_cfg.proto`: `MediaServerNode.analytics_id = 7`,
  `ListAnalyticsWatchesRequest.server_id = 2` (новые номера, `reserved` не ставится).
- `proto/vms_analytics.proto`: `GetDetectionCropResponse.server_id = 3`.
- `ta_analytics`: миграция `0004_node_ownership.sql` (две колонки и их backfill `'vms'`).
- `ta_cfg`: миграция `0012_node_analytics.sql` (`media_server_node.analytics_id` и backfill
  зачисленных узлов). Базовые схемы не редактируются.

## Развёртывание

### `ta_vms` (dev)

- `.env`: `MEDIA_SERVER_PAIRS=vms:vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics`; убрать
  `DAPR_ANALYTICS_APP_ID`; `DAPR_ANALYTICS_WORKER_APP_IDS=analytics-worker` остаётся (dev-воркер
  один).
- `docker-compose.yml`: сервисы `vmsanalytics`/`vmsanalytics-dapr` (build
  `dotnet/video/VmsAnalytics/Dockerfile`, `APP_ID: vmsanalytics`, `OWN_SERVER_ID: vms`); воркер
  `analytics-worker` без изменений.
- `.vscode/launch.json`: `VmsAnalytics (.NET)` (программа/каталог/`APP_ID`/`OWN_SERVER_ID: vms`),
  у `VmsCfg` обновить `MEDIA_SERVER_PAIRS` (второй dev-узел `vms-2` может остаться без
  аналитики — хвостовые части необязательны); убрать `DAPR_ANALYTICS_APP_ID` у `web_srv`,
  `VmsSingleton`, `VmsPtzTrackingSingleton`, у `VmsOnvif` он не задан. `.vscode/tasks.json`:
  `vmsanalytics` вместо `vmsanalyticssingleton`. `dotnet/dapr.yaml` — app id/каталог;
  `scripts/dev_stack.py` — порядок/имя.
- `.github/workflows/images.yml` — имя образа `vmsanalytics`, путь Dockerfile; `tests.yml` —
  путь проекта тестов `dotnet/video/VmsAnalytics.Tests/VmsAnalytics.Tests.csproj`.

### `../ta_install` (та же ветка `analytics-pg-per-node`)

- `.env`: убрать `DAPR_ANALYTICS_APP_ID`; `MEDIA_SERVER_PAIRS=...:roitrc:vmsanalytics`.
- `docker-compose.yml` (standalone): сервис `vmsanalytics` (образ `treealarm/vmsanalytics`,
  `APP_ID: vmsanalytics`, `OWN_SERVER_ID: vms`) и его sidecar;
  `analytics-worker` остаётся `analytics-worker` с `ANALYTICS_ADVERTISE_HOST: analytics-worker`.
- `docker-compose.distributed.yml`:
  - **core**: `vmsanalytics` (APP_ID `vmsanalytics`, `OWN_SERVER_ID: vms`,
    `DAPR_ANALYTICS_WORKER_APP_IDS: analytics-worker`) + sidecar с токеном
    `vmsanalytics.token`; `analytics-worker` (образ `treealarm/analytics-worker`,
    `ANALYTICS_ADVERTISE_HOST: ${DAPR_HOST_IP}`, `DAPR_ANALYTICS_WORKER_APP_IDS` не читает) +
    sidecar `analytics-worker-dapr` (токен `analytics-worker.token`).
  - **node**: `node-vmsanalytics` (APP_ID `vmsanalytics-${TAVMS_NODE_NAME}`,
    `OWN_SERVER_ID: vms-${TAVMS_NODE_NAME}`,
    `DAPR_ANALYTICS_WORKER_APP_IDS: analytics-worker-${TAVMS_NODE_NAME}`) + sidecar;
    `node-analytics-worker` (APP_ID `analytics-worker-${TAVMS_NODE_NAME}`,
    `ANALYTICS_ADVERTISE_HOST: ${DAPR_HOST_IP}`) + sidecar. Токены — из пакета узла
    (`vmsanalytics-<name>.token`, `analytics-worker-<name>.token`).
  - Порты sidecar'ов в общей таблице (ниже обоих динамических диапазонов; на каждой машине
    один экземпляр каждого приложения): app-facing gRPC воркера **19046**, internal gRPC
    **19031**, HTTP **3620**, metrics **9210**; app-порт воркера — 50060, его RTSP listen — 8555
    (по умолчанию video_a). `VmsAnalytics` сохраняет прежние 19040/19021/3610/9200.
- `scripts/distributed.sh`:
  - `write_machine_env`: пары ядра `vms:vmsfs:vmsonvif:vmslogger::vmsanalytics` (roitrc в
    distributed core пока не входит); для узла в `distributed.env` пишется
    `DAPR_ANALYTICS_WORKER_APP_IDS=analytics-worker-<name>`, для ядра — `analytics-worker`;
  - `write_sidecars`/`sidecars` уже читают sidecar'ы из compose по профилю и выпускают токены
    (на ядре — новые `vmsanalytics.token` и `analytics-worker.token`; на узле токены приходят
    в пакете). Старые файлы `tokens/vmsanalyticssingleton.token` на ядре удалить при обновлении
    (runbook);
  - `up` перед compose обновляет `distributed.env` (`write_machine_env` по сохранённым
    роли/адресу/имени узла) и конфиги/токены sidecar'ов (`write_sidecars` для профиля этой
    машины): существующее ядро после обновления получает пары с `analytics_id` и
    `DAPR_ANALYTICS_WORKER_APP_IDS=analytics-worker`, существующий узел — узловой worker app
    id и конфиги новых sidecar'ов без повторного `core`/`join` (новые токены узлу всё равно
    нужны из нового пакета).
- `windows/config/services.json`: запись `vmsanalytics${TAVMS_NODE_SUFFIX}` вместо
  `vmsanalyticssingleton`, exe `dotnet\VmsAnalytics\VmsAnalytics.exe`, без `roles` (standalone,
  core и node), `"env": { "OWN_SERVER_ID": "vms${TAVMS_NODE_SUFFIX}" }`; порты прежние.
  `windows/config/windows.env`: `MEDIA_SERVER_PAIRS=vms:vmsfs:vmsonvif:vmslogger::vmsanalytics`,
  комментарий про ONVIF-режим без воркера. `windows/scripts/Build-Stage.ps1` staging подхватит
  новый каталог/имя exe, проверив манифест; `TaVmsHost` раздаёт `vmsanalytics…` на узле.
- `scripts/push-images.sh`, `scripts/build-images.sh` (через compose), `README.md`
  (узловые сервисы, «не в distributed» — убрать аналитику и её воркер, остаётся roitrc; runbook
  порядка обновления core → узлы и новых пакетов, удаления старых очередей и токена, удаления
  узла и остаточных строк/файлов по `server_id`, пометка про `store_embeddings` и перенос
  камеры; firewall: воркер слушает `0.0.0.0:50060` и RTSP `:8555`, порты нужно закрыть или
  учесть правило firewall; см. риски), `windows/README.md` (аналитика на узле в ONVIF-режиме,
  воркера нет; порядок обновления и новый пакет узла).

### Порядок обновления и миграций

Две независимые миграции и смена app id требуют явного порядка; обратной совместимости со
старым `vmsanalyticssingleton` нет, но частично обновлённое развёртывание не должно портить
данные.

1. **Сначала core.** На core останавливается и удаляется старая установка целиком (containers
   `vmsanalyticssingleton` и его sidecar не должны остаться сиротами после переименования
   сервиса: перед обновлением `distributed.sh down` / `docker compose down`, либо
   `--remove-orphans`; на Windows установщик останавливает старые службы). Затем поднимается
   новый core: VmsCfg применяет `0012` (до первого `ListMediaServers`), `VmsAnalytics`
   применяет `0004` (до первой записи/очистки). Миграции — по одному разу в своей базе; новая
   схема без `DEFAULT` у `server_id` заставляет случайно запущенный старый экземпляр аналитики
   падать на вставке явно, а не писать с молча неверным владельцем. Старый janitor/cleanup не
   должен остаться запущенным нигде: он удаляет строки без учёта `server_id`.
2. **Затем узлы.** Существующему узлу нужны новые Sentry-токены (`vmsanalytics-<name>`,
   `analytics-worker-<name>`), которых в старом пакете нет: core выдаёт узлу новый пакет
   (Administration → Deployment, с паролем администратора), на узле `distributed.sh down`,
   старый `data/distributed` заменяется новым пакетом (`join` с новым пакетом), затем `up`;
   Windows-узел — тем же порядком через установщик/`TaVmsHost join`. Новый `VmsAnalytics` узла
   фильтрует watches по своему `server_id`, поднимает воркер своего узла; `distributed.sh up`
   обновляет `distributed.env` (в том числе `DAPR_ANALYTICS_WORKER_APP_IDS` и пары) и конфиги
   sidecar'ов по текущему compose, поэтому существующее ядро подхватывает новые сервисы без
   повторного `distributed.sh core`.
3. **Частично обновлённое развёртывание.** Пока узел ещё старый, его `web_srv`/PTZ/VmsOnvif
   обращаются к удалённому app id `vmsanalyticssingleton` и получают `Unavailable` — это
   штатные best-effort/переподключения (SSE закрывается и переподключается, PTZ повторяет
   поток, ONVIF-форвардинг молча пропускает), в `ta_analytics` старые узловые сервисы не
   пишут. Камеры такого узла до его обновления не ведутся (core-аналитика после обновления
   смотрит только камеры своего узла `vms`) — это осознанная пауза аналитики узла на время
   обновления, без потери уже записанных строк и кропов. После обновления узла его аналитика
   находит свои камеры через реестр (строка `analytics_id` уже заполнена миграцией `0012` или
   `EnrollAsync`) и продолжает с ними работать.
4. **Старые очереди/токены** после обновления core: удалить очереди `vmsanalyticssingleton-*`
   в RabbitMQ (Management UI на core) и старый токен
   `data/distributed/tokens/vmsanalyticssingleton.token` (runbook в `../ta_install/README.md`).

### Удаление узла из реестра и остаточные данные (runbook)

Строки и кропы удалённого узла не исчезают сами: `server_id` удалённого узла не входит ни в
чей список владельцев, а очистка истории камеры веером идёт только по зарегистрированным
аналитикам. Это фиксируется эксплуатационной процедурой (раздел `../ta_install/README.md`,
а также `docs/architecture/distributed.md`):

- **Перед удалением узла** (если есть доступ к машине и её диску — это штатный порядок): убрать
  с узла камеры (VmsCfg не даст удалить узел с камерами); если история камер должна быть
  удалена — удалить каждую камеру, пока узел ещё в реестре: веер очистки `VmsAnalytics`
  вычистит строки и файлы на узле (он всё ещё отвечает), затем удалить узел в
  Administration → Deployment. Если историю нужно сохранить и перенести — перенести кропы с
  диска старого узла на новое место по `storage_id`/`crop_path` и обновить строки до удаления
  узла (автоматической миграции файлов в этапе 4 нет; это отдельная задача).
- **Если узел уже удалён из реестра, а его строки остались** (например, машина списана):
  - посмотреть остатки в `ta_analytics`:
    `SELECT server_id, count(*), min(detected_at), max(detected_at) FROM detections GROUP BY server_id;`
    и то же по `detection_deliveries WHERE detection_id IS NULL` (активные доставки);
  - решить: вернуть узел на время (восстановить строку реестра/пакет и вычистить историю
    камер штатно) **или** окончательно удалить данные: удалить строки детекций/embedding'ов/
    журнала с этим `server_id` (`detection_embeddings` каскадом, `detection_deliveries` каскадом
    по `detection_id`; брошенные доставки — по `server_id`), а файлы кропов на диске списанной
    машины уничтожить вместе с диском. Строковый `server_id` — не внешний ключ, поэтому удаление
    узла из `media_server_node` ничего в `ta_analytics` не каскадирует;
  - повторно добавлять удалённый узел с тем же именем без этой проверки нельзя: старые строки
    и файлы смешаются с новыми.
- `AnalyticsOperationCleanup`/`CropJanitor` намеренно не трогают чужие `server_id`, поэтому
  «само не уберётся» — это закреплённое свойство, а не недосмотр.

### Документация `ta_vms`

- `CLAUDE.md` («Scaling model and deployment layout», «Distributed layout»): `VmsAnalytics`
  шардируется по узлу рядом с воркерами; `VmsAnalyticsSingleton` больше нет; `VmsOnvif` и
  `VmsAnalytics` — узловые; общая база по-прежнему core.
- `docs/architecture/distributed.md`: заменить абзац про singleton-аналитику; узловые app id,
  `analytics_id` в реестре, порты воркера; правильная оговорка про общую базу; явное указание
  про `store_embeddings`: без сохранённых векторов `ArchiveTrackProbe` после переноса камеры
  не найдёт старый кроп на прежнем узле, то есть `store_embeddings` влияет на доступность
  поиска по истории после переноса камеры. Тот же смысл — в комментарии к
  `AnalyticsWatch.store_embeddings` в `proto/vms_cfg.proto` и в подсказке настройки в UI, если
  она есть.
- `docs/architecture/database.md` (ссылка на `VmsAnalytics`), `docs/docker-bringup.md`,
  `docs/maps/states-and-alarms.md` — имена сервиса.
- `README.md` — строка таблицы сервисов.
- `docs/future_plans/legacy/15-distributed-analytics.md`: после закрытия этапа 4 — отметить его
  закрытым и сослаться на архивный план; `docs/plans/README.md` и `docs/README.md` — записи
  плана. Пока план открыт, ссылка живёт в `docs/plans/`.

## Тесты

### `VmsCfg` (`VmsCfg.Tests`)

- `NodePackage`: `Pair("nhu")` отдаёт `analytics_id = vmsanalytics-nhu`; `AppIds("nhu")`
  содержит `vmsanalytics-nhu` и `analytics-worker-nhu`; токен `analytics-worker-nhu` в пакете;
  прежние ассерты обновлены.
- `ConfiguredPairs`: шесть частей с пустой ROI и заполненной аналитикой; пять частей без
  аналитики; пустые первые четыре — ошибка; `SeedConfiguredAsync` пишет/очищает `analytics_id`.
- Postgres: `0012` применяется к базе с зачисленным узлом (получает `vmsanalytics-<name>`) и
  сконфигурированным узлом (остаётся до записи из `MEDIA_SERVER_PAIRS`); `ListMediaServers`
  отдаёт `AnalyticsId`; `ListAnalyticsWatches` с `server_id` возвращает только watches камер
  узла, без фильтра — все, перенос камеры меняет выдачу; пустой `analytics_id` в реестре
  допустим.

### `VmsAnalytics` (бывший `VmsAnalyticsSingleton.Tests`, namespace `VmsAnalytics.Tests`)

Unit:
- `AnalyticsWatchSubscriber`: `device-config-changed` с чужим `container_ids` не сбрасывает
  `CameraServerCache` и не запускает refresh; свой узел/пустой список/перенос (оба узла) —
  обрабатываются; не-camera kind и прежние ветки не меняются (фильтр — отдельная внутренняя
  функция с тестами на границах).
- `WatchReconciler`: watch камеры, чей media server не равен `OWN_SERVER_ID`, не стартует и не
  переносится; `AnalyticsWatchCache` передаёт `server_id` в запрос (через fake-клиент/выделенный
  метод).
- `DetectionSaveService`/`DetectionDraft`: `server_id = ownServerId` при инициализации
  журнала; повтор (в том числе с другим `ownServerId`) владельца не меняет, строка детекции
  получает владельца журнала; на чужом узле кроп `pending` завершается как «без кропа»,
  `started` — с замороженными полями без записи файла, `done` не повторяется; `RetainEvent`
  с тем же `delivery_key`; гонка переноса A→B: один `uid`, журнал и детекция за A, B файл не
  пишет.
- Очистка: `CropJanitor` и `AnalyticsOperationCleanup` трогают только строки/доставки своего
  `server_id` и не удаляют чужие файлы; `DetectionHistoryPurger` выбирает строки только своего
  `server_id`; `AnalyticsEventPublisher.SweepAsync` публикует только свои неподписанные строки;
  устаревшие `object_sessions` чистит любой экземпляр (идемпотентно).
- `GetDetectionCrop` отдаёт `server_id` (для строки с владельцем и пустой для неизвестной
  детекции).

Postgres (`VMS_ANALYTICS_TEST_DSN`, `PostgresFact`):
- `0004_node_ownership.sql`: существующие детекции и доставки получают `server_id = 'vms'`,
  новые вставляются с заданным `server_id` (NOT NULL); `OpenTwoDatabasesAsync` поднимает
  `0000`–`0004`;
- сохранение детекции с `OWN_SERVER_ID` узла пишет его в обе таблицы; повтор идемпотентен;
  очистка брошенных доставок в двух экземплярах с разными `OWN_SERVER_ID` чистит каждый свои
  строки и файлы; `DetectionHistoryPurger` одного экземпляра не удаляет строки другого;
- **`TwoNodesAnalyticsPostgresTests` — интеграционный сценарий двух узлов на одной базе:**
  два экземпляра `VmsAnalytics`/`DetectionSaveService` (разные `OWN_SERVER_ID`, у каждого
  свой временный корень хранилища и fake VmsCfg с двумя камерами на разных узлах) с одной
  PostgreSQL: каждая аналитика принимает/сохраняет только свою камеру (узловой фильтр watches
  и `WatchReconciler`), обе строки детекций появляются в общей базе с правильным `server_id` и
  своими кропами; `CropJanitor` и `DetectionHistoryPurger` одного узла не трогают строки и
  файлы другого; перенос камеры A→B — старый кроп остаётся на диске A и читается через
  `GetDetectionCrop` по `server_id` строки, новая детекция пишется B с `server_id` B; повтор
  доставки после переноса на B (журнал A) даёт один `uid`, владелец A и не пишет файл на B.

### `web_srv` (`web_srv.Tests`)

- `AnalyticsRouter`: маршрут по узлу камеры (через `OnvifRouter`/реестр), выбор любого
  экземпляра с перебором при `Unavailable`, веер `AllAnalyticsIds` (без дублей, пустые
  пропущены), отсутствие аналитики — ошибка/503, а не пустой результат.
- `ServerPairRegistry`/живой веер: ошибка `ListMediaServers` оставляет прежний
  `_serverToAnalytics` (веер и SSE не обрываются, потоки не переоткрываются); изменение
  `analytics_id` узла перестраивает насосы только этого узла; удаление узла из успешного
  ответа убирает его насос, временная недоступность VmsCfg — нет.
- `GetDetectionCrop` и ACL-проверка: метаданные с любого экземпляра, JPEG с узла `server_id`,
  лишний вызов не делается, если ответивший уже владелец; неизвестный/удалённый узел — 404.
- `SearchSimilarDetections`: выбор узла для `DetectionIdProbe`/`ArchiveTrackProbe`/`ImageProbe`
  (последний перебирает экземпляры до воркера); маппинг ошибок бюджета/пробы сохранён.
- `GetAnalyticsActivity`: веер двух fake-экземпляров, слияние по `DetectedAt` и `limit`,
  недоступный экземпляр пропускается.
- Живой веер: два fake-потока детекций/событий сливаются в один SSE; обрыв/ошибка одного узла
  не рвёт второй, поток первого переподключается; появление нового экземпляра в реестре
  подхватывается без переоткрытия SSE; при пустом списке соединение живёт с heartbeat; ACL
  на каждое событие сохраняется.

### `VmsPtzTrackingSingleton` (`VmsPtzTrackingSingleton.Tests`)

- Веер `DetectionStreamClient`: детекции с двух fake-экземпляров доходят до `dispatch` из
  одного последовательного цикла; обрыв одного потока переподключает только его; смена состава
  реестра добавляет/останавливает насосы; отмена токена завершает все насосы.
- `AnalyticsInstanceRegistry`: чтение `ListMediaServers`, отбрасывание пустых `analytics_id`,
  дедупликация, сбой VmsCfg оставляет прежний список; изменение `analytics_id` узла и удаление
  узла в успешном ответе перестраивают/убирают его насос, временный сбой — нет.

### `VmsOnvif` (`VmsOnvif.Tests`)

- `ServerPairRegistry` отдаёт `AnalyticsId` своего узла; `OnvifMetadataIngestor` и
  `OnvifLiveEventForwarder` шлют в клиент узла; пустой `analytics_id` — форвардинг выключен,
  ошибок нет.

### `VmsSingleton` (`VmsSingleton.Tests`)

- `AnalyticsDeviceHistoryOwner` вызывает все зарегистрированные экземпляры; `Remaining = true`
  у любого или недоступность любого — `true`; пустой реестр аналитики — `false`; ошибка чтения
  `ListMediaServers` — `true`.

### `../ta_install` (`TaVmsHost.Tests`, тесты скриптов)

- `services.json`: standalone/core/node содержат `vmsanalytics…` с `OWN_SERVER_ID`, воркера на
  Windows нет; `StackConfigTests` (список app id, `MEDIA_SERVER_PAIRS`), `DistributedTests`
  (узел `vmsanalytics-hall`, токены включая `analytics-worker-hall.token`),
  `CorePackage` обновлены под `NodePackage`.
- Проверка `distributed.sh` (если есть тесты скрипта/`FetchPackageTests`): core/node env и
  конфиги sidecar'ов включают аналитику и воркер; токены в пакете узла.

### Существующие тесты

- Тесты этапов 1–3 (поиск, идентичность, сессии, идемпотентность, две базы) переводятся только
  на переименованный namespace/проект; контракт остаётся, они зелёные. Тесты поиска этапа 2,
  вызывающие `DetectionStreamConsumer`/`SearchSimilarDetections`, не ломаются: сигнатуры
  сервиса аналитики не меняются, кроме нового поля ответа `GetDetectionCropResponse.server_id`.

## Риски и замечания

- Общая база остаётся на core: этап 4 не делает узел автономным (горизонт — будущие этапы
  плана 15). Схема же по-прежнему узловая: `server_id` в строках, никаких общих
  последовательностей и межбазовых транзакций.
- `server_id` старых строк = `'vms'`: до этапа 4 аналитика жила только на core/standalone
  (узел `vms`). На установке, где этому узлу дали другое имя, старые кропы/строки будет
  чистить только узел с `vms`; в текущих развёртываниях это всегда `vms`.
- Общая таблица `detections` и `detection_deliveries` — один узел-владелец в строке, поэтому
  ни один узел не удаляет чужие файлы. Очистка истории камеры идёт веером и не завершается,
  пока хоть один экземпляр не ответил, — удалённая машина задержит освобождение истории до
  своего возвращения или ручного вмешательства (честнее, чем потерянный файл/строка).
- `GetDetectionCrop` и поиск с фолбэком по кропу требуют адресовать узел-владельца строки;
  после переноса камеры старые кропы читаются через `server_id` строки, но `ArchiveTrackProbe`
  без сохранённого вектора на прежнем узле не найдёт кроп. Это ограничение задокументировано
  для оператора (`docs/architecture/distributed.md`, комментарий `store_embeddings`):
  `store_embeddings` влияет на доступность архивного поиска после переноса камеры;
  межэкземплярный RPC за кропом и синхронизация узлов — вне этапа 4.
- Владелец доставки (`detection_deliveries.server_id`) фиксируется первой попыткой и не
  меняется; повтор на другом узле не пишет на чужой диск (кроп `pending` → без кропа,
  `started` → поля владельца без записи файла). Это может дать детекцию без кропа при
  падении владельца между выбором пути и записью — сохранность строки и отсутствие чужих
  файлов важнее кропа в этом редком окне.
- Удалённый из реестра узел оставляет строки и файлы под своим `server_id` — чистится это по
  runbook («Удаление узла из реестра и остаточные данные»), а не автоматически.
- Порядок обновления core → узлы обязателен: старый `vmsanalyticssingleton` не должен
  работать с новой схемой (его janitor не знает `server_id`, а insert без `DEFAULT` упадёт);
  существующим узлам нужен новый пакет с токенами новых app id.
- Воркер video_a слушает `0.0.0.0:50060` и RTSP `:8555` (поведение его `main.cpp`/
  `watch_manager.cpp`); на машине с host-network это слышно по LAN. В этап 4 входит
  firewall-примечание в `../ta_install` (открывать эти порты другим машинам не нужно; закрыть
  их снаружи); перенос воркера на loopback — отдельное изменение video_a и в эту ветку не
  входит.
- Новые sidecar-порты воркера (19046/19031/3620/9210) добавляются в общую таблицу во всех трёх
  местах (compose distributed, `windows/config/services.json` не нужен — воркера на Windows
  нет, `dapr.yaml` — воркер в dev остаётся отдельным контейнером с 3500/19001).
- Старые очереди RabbitMQ `vmsanalyticssingleton-*` на существующих установках удаляются
  вручную по runbook; автоматического удаления нет (как и других очередей при смене app id).
- Windows-узел получает `VmsAnalytics` в ONVIF-режиме (без воркера): живые боксы и события
  ONVIF работают, CV-детекций нет; это расширяет Windows-узел живым оверлеем, не меняя
  остальной Windows-стек.

## Файлы и репозитории

- `ta_vms`, ветка `analytics-pg-per-node`:
  - переименование `dotnet/video/VmsAnalyticsSingleton` → `dotnet/video/VmsAnalytics`,
    тестов → `VmsAnalytics.Tests`, образа/имён/конфигов (см. «Переименование»);
  - `dotnet/video/VmsAnalytics`: `Program.cs` (`OWN_SERVER_ID`), `AnalyticsWatchCache.cs`,
    `WatchReconciler.cs`, `AnalyticsWatchSubscriber.cs` (`container_ids`), `DetectionSaveService.cs`,
    `DetectionDeliveryStore.cs`, `AnalyticsDbContext.cs`, `CropJanitor.cs`,
    `AnalyticsOperationCleanup.cs`, `DetectionHistoryPurger.cs`, `AnalyticsEventPublisher.cs`,
    `Grpc/AnalyticsServiceImpl.cs` (`GetDetectionCropResponse.server_id`),
    `Grpc/migrations/0004_node_ownership.sql`;
  - `proto/vms_cfg.proto`, `proto/vms_analytics.proto`; VmsCfg: `Grpc/NodePackage.cs`,
    `Grpc/NodeRegistry.cs`, `Grpc/CameraStorage.cs` (`ListAnalyticsWatchesAsync`),
    `Grpc/CfgServiceImpl.cs`, `Grpc/VmsCfgDbContext.cs`,
    `Grpc/migrations/0012_node_analytics.sql`;
  - `dotnet/integrations/VmsOnvif`: `ServerPairRegistry.cs`, `Program.cs`,
    `Onvif/OnvifMetadataIngestor.cs`, `Onvif/OnvifLiveEventForwarder.cs`;
  - `dotnet/video/VmsPtzTrackingSingleton`: `AnalyticsInstanceRegistry.cs` (новый),
    `DetectionStreamClient.cs`, `Program.cs`, `CameraConfigSubscriber.cs`;
  - `dotnet/web/web_srv.Server`: `Grpc/ServerPairRegistry.cs`, `AnalyticsRouter.cs` (новый),
    `Grpc/OnvifRouter.cs` (при необходимости общий доступ к узлу), `Controllers/AnalyticsLiveController.cs`,
    `Controllers/AnalyticsWatchController.cs`, `Controllers/AnalyticsDetectionsController.cs`,
    `PtzCalibrationService.cs`, `Program.cs`;
  - `dotnet/core/VmsSingleton`: `AnalyticsDeviceHistoryOwner.cs`, `Program.cs`;
  - тесты: `VmsCfg.Tests`, `VmsAnalytics.Tests`, `web_srv.Tests`, `VmsPtzTrackingSingleton.Tests`,
    `VmsOnvif.Tests`, `VmsSingleton.Tests`;
  - env/compose/dev-конфиги/CI и документация (`CLAUDE.md`, `docs/architecture/distributed.md`,
    `docs/plans/README.md`, `docs/README.md`, `README.md` и др.).
- `../ta_install`, ветка `analytics-pg-per-node`: `.env`, `docker-compose.yml`,
  `docker-compose.distributed.yml`, `scripts/distributed.sh`, `windows/config/services.json`,
  `windows/config/windows.env`, `windows/TaVmsHost.Tests`, `README.md`, `windows/README.md`,
  `scripts/push-images.sh`/`build-images.sh` (имена образа/каталога).
- `video_a` не меняется: узел запускает тот же образ `analytics-worker` с другим app id и
  `ANALYTICS_ADVERTISE_HOST`; протокол воркера (этап 5) не трогается.
- Если понадобится тронуть другой репозиторий, ветка там тоже `analytics-pg-per-node`.

## Чек-лист этапа 4

- [x] План показан оператору и согласован (с учётом ревью: неизменяемый владелец доставки,
      runbook удаления узла, порядок обновления и миграций, сохранение реестра при сбое VmsCfg,
      интеграционный сценарий двух узлов на одной базе)
- [x] `VmsAnalyticsSingleton` → `VmsAnalytics`, образ `treealarm/vmsanalytics`, узловые app id
      (`vmsanalytics` / `vmsanalytics-<node>`), `OWN_SERVER_ID` обязателен, воркеры узла
      (`analytics-worker-<node>`), удалён `DAPR_ANALYTICS_APP_ID`
- [x] Реестр узлов: `MediaServerNode.analytics_id`, миграция `0012`, шестая часть
      `MEDIA_SERVER_PAIRS`, `EnrollAsync`/`NodePackage`, тесты VmsCfg и TaVmsHost
- [x] `VmsAnalytics` на узле: `ListAnalyticsWatches` с `server_id`, фильтр `container_ids` в
      `AnalyticsWatchSubscriber`, проверка узла в `WatchReconciler`
- [x] `0004_node_ownership.sql`: `server_id` в `detections`/`detection_deliveries`, запись при
      сохранении, очистка/`CropJanitor`/`DetectionHistoryPurger`/`AnalyticsEventPublisher` по
      владельцу, `GetDetectionCropResponse.server_id`
- [x] Маршрутизация: `VmsOnvif` — своя аналитика узла; `web_srv` (`AnalyticsRouter`) — по узлу
      камеры/происхождению детекции и веер живых потоков с независимым переподключением;
      `VmsPtzTrackingSingleton` — веер `DetectionStreamClient`; `VmsSingleton` — веер очистки
      истории
- [x] Развёртывание: `ta_vms` (compose/env/launch/tasks/dapr/CI) и `../ta_install` (compose
      standalone и distributed, core и node с воркерами, порты, `distributed.sh`,
      `services.json`, `windows.env`, runbook старых очередей, firewall-примечание)
- [x] Тесты этапа 4 (unit, Postgres, web_srv, PTZ, Onvif, VmsSingleton, VmsCfg, TaVmsHost)
      зелёные; существующие тесты 1–3 переведены на переименование и зелёные
- [x] Документация (`CLAUDE.md`, `distributed.md`, `database.md` и др.) обновлена
- [x] План перенесён в `archive/`, отмечен в плане 15 и README
- [x] Этап 5 (протокол воркера) не затронут
