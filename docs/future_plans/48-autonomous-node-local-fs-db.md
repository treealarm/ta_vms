# 48 — Децентрализация базы файловой системы: `ta_fs` на узле

**Подготовлен 2026-12-24; упрощён по итогам ревью 2026-12-25.** Ветка
`autonomous-nodes/local-fs-db` от свежего `master`. Это первый шаг этапов 2–3 плана
[`47-autonomous-nodes.md`](47-autonomous-nodes.md): логическое владение и физическое размещение
БД `ta_fs` разводятся, и узел получает собственную базу файловой подсистемы на локальном
PostgreSQL. Реализация затрагивает два репозитория — `ta_vms` и `../ta_install`; в обоих ветка
называется так же. **Статус на 2026-12-25:** шаги 0–4 реализованы в ветке
`autonomous-nodes/local-fs-db` (см. «Статус реализации и аудит» ниже); живая проверка A без Core
и установка Windows-узла на тестовой машине ещё не выполнены. Файл остаётся в `future_plans/` до
слияния ветки.

По итогам ревью 2026-12-25 из первого шага убраны: внешний общий PostgreSQL (отложен),
обобщённый механизм подключений для всех будущих БД, передача узлового env-файла через
`--env-file` во все вызовы Compose и переписывание `Supervisor` целиком. Оставлены все
требования безопасности: запрет fallback на БД ядра, fail-fast, безопасная очистка архива,
валидация владения хранилищем и проверка веерных запросов.

## Цель и границы

**Цель.** Сделать `ta_fs` логически **узловой БД**: владелец — узел (его экземпляр `VmsFs`),
а не ядро. Каждый узел ведёт метаданные своего архива, тревог, обрывов и импорта в собственной
базе; экземпляры `VmsFs` больше не делят одну `ta_fs` между ядром и узлами.

**Размещение в этом шаге — локальный PostgreSQL узла.** Один и тот же код `VmsFs` и одна и та
же конфигурация подключения работают на всех машинах:

| Машина | Где живёт `ta_fs` | Доступность при отказе других машин |
|---|---|---|
| Ядро / standalone / dev | PostgreSQL ядра на дев-стеке (общий блок `POSTGRES_*`), как сейчас | — |
| Узел (`TAVMS_ROLE=node`), Linux | Свой PostgreSQL узла: compose-сервис `node-postgres` в профиле `node`, слушает loopback | Данные узла живы, пока жив сам узел; отказ ядра или соседней машины их не затрагивает |
| Узел, Windows | PostgreSQL из поставки установщика на loopback (ставится и для `Role=node`) | То же |

Выбор локального PostgreSQL закрывает решение 8, п. 18 плана 47: критические данные узла
переживают отказ других компьютеров. Логический владелец всегда — узел; имя БД остаётся
`ta_fs` на каждом узле.

**Внешний общий PostgreSQL (сервер площадки) в этот шаг не входит.** Блок `POSTGRES_FS_*`
оставляет такую возможность на будущее (тот же код с другим хостом), но в шаге 48 она не
реализуется и не тестируется: внешний сервер снова создаёт общую точку отказа и лишние
сценарии настройки прав. Это отложенная задача, а не запрет архитектуры.

**Почему отдельный блок `POSTGRES_FS_*`, а не общие `POSTGRES_*`.** На узле общие
`POSTGRES_HOST/PORT/USER/PASSWORD` продолжают указывать на PostgreSQL ядра: от них зависят
Dapr state store, `VmsAnalytics` узла (общая `ta_analytics`) и другие сервисы. Подменять их на
локальный PostgreSQL было бы нельзя, а fallback с `POSTGRES_FS_*` на общие дал бы ровно
запрещённое молчаливое подключение к `ta_fs` ядра. Отдельные имена дают и нужную адресацию, и
проверяемый fail-fast: нет полного блока на узле — `VmsFs` не стартует.

**Что этот шаг НЕ делает.** См. отдельный раздел ниже: конфигурация из `VmsCfg` остаётся на
ядре, узел после этого шага **не становится автономным**.

## Что установлено в коде и установке

### Текущее состояние `VmsFs`

- Единственный процесс, который подключается к `ta_fs` напрямую, — `VmsFs`. Остальные сервисы
  ходят только через gRPC `FsService`. Прямых подключений к `ta_fs` у `VmsMap`, `VmsAnalytics`,
  `web_srv`, `VmsOnvif`, `VmsSingleton`, `VmsUtils` нет. Тесты `VmsFs.Tests` используют
  отдельную scratch-БД `VMS_FS_TEST_DSN`.
- Таблицы `ta_fs`: `clips`, `retention_events`, `retention_event_deliveries`, `source_outages`,
  `edge_import_jobs`, `clip_metadata_chunks` (`Grpc/migrations/0000_init.sql`,
  `0001_retain_event_deliveries.sql`). Поля `server_id` в таблицах нет.
- Цепочка подключения в `Program.cs`: `VMS_FS_POSTGRES_DSN` → `POSTGRES_DSN` →
  `POSTGRES_HOST/PORT/USER/PASSWORD` + `POSTGRES_FS_DB`. Это подключение используется и для
  `NpgsqlDataSource`, и для EF `ClipsDbContext`. Миграции `VmsDbMigrator` выполняются на старте
  до `app.Run()`, с advisory-lock; при отсутствии БД падают сразу с именем базы.
- Сейчас `ta_fs` **общая**: `vmsfs` ядра и `vmsfs-<node>` каждого узла подключаются к
  PostgreSQL ядра к одной базе `ta_fs`. Поэтому фоновые работы вынужденно фильтруются по
  `OwnServerId` (резолв из `VmsCfg.ListMediaServers` по своему `fs_id`): `ClipCleaner`,
  `StorageSpaceCleaner`, `LivenessSweeper`, `EdgeImportScheduler`, `RoiTranscodeScheduler`;
  блокировки очистки (`ta_fs_camera_cleanup`, `ta_fs_storage_cleanup`) координируют экземпляры
  между собой в рамках одной БД.
- На узле `ResolveOwnNodeAsync` всё равно нужен — не только ради разграничения БД, но и чтобы
  знать свой `server_id` (какие камеры перечислять в `VmsCfg`) и паруются `onvif_id` / `roi_id`
  локальных сервисов.

### Кто читает данные `VmsFs`

Все потребители адресуют `FsService` экземпляру узла камеры через пару `server_id → fs_id`:

- `VmsOnvif` — `RetainEvent` парному `VmsFs` (`ServerPairRegistry`).
- `VmsAnalytics` — `RetainEvent` парному `VmsFs` (`FsRetainEventSender`, `ServerPairRegistry`).
- `VmsSingleton` (`NodeActions`) — `RetainEvent` узловому `VmsFs`.
- `VmsMap` — `ListRetentionEvents` и `ListSourceStates` у `Fs` узла камеры
  (`VmsFsRetentionEventSource`, `VmsFsCameraVideoStateSource`).
- `web_srv` — архив/HLS/разрывы/хранилища/активность: адресные запросы идут в `Fs` узла
  камеры, глобальные (`AllFsIds`) уже разветвляются по всем экземплярам `Fs` и объединяют ответы
  (`FSController`, `ArchiveGapsController`, `EdgeArchiveController`, `ArchController.*`,
  `HlsArchiveService`, `ArchiveTsStreamer`, `StorageController`).

Значит, разделение БД по узлам в основном совпадает с существующей маршрутизацией; отдельно
нужно проверить существующие глобальные веерные запросы `web_srv` (лимиты, пагинация и
сортировка при объединении ответов нескольких узлов) — это входит в шаги ниже.

### Текущее состояние установки узла

- `NodePackage` (`dotnet/core/VmsCfg/Grpc/NodePackage.cs` и
  `../ta_install/windows/TaVmsHost/NodePackage.cs`) кладёт в `core.env` все
  `POSTGRES_*_DB`, включая `POSTGRES_FS_DB=ta_fs`, а в `RequiredCoreKeys` требует
  `POSTGRES_FS_DB`. Узел получает пароль и адрес PostgreSQL ядра и подключается к его `ta_fs`.
- Linux-узел (`../ta_install/docker-compose.distributed.yml`, `scripts/distributed.sh`):
  **все сервисы работают с `network_mode: host`**, поэтому имён Compose-сервисов для
  DNS-разрешения нет — локальный PostgreSQL доступен по `127.0.0.1`. `distributed.env` задаёт
  `POSTGRES_HOST=<core>`; сервис `postgres` и `db-init` есть только в профиле `core`, на узле
  своего PostgreSQL нет. `distributed.env` уже передаётся как `--env-file` во все вызовы
  Compose (`COMPOSE`, `sidecars()`) и как `env_file` в `x-app`. `prepare-databases.sh` есть в
  двух копиях: `ta_vms/scripts/prepare-databases.sh` и `../ta_install/scripts/prepare-databases.sh`
  (сейчас идентичны — менять обе).
- Windows-узел: установщик (`windows/scripts/Install-TaVms.ps1`) для `Role=node` не ставит
  PostgreSQL, RabbitMQ и Keycloak; `TaVmsHost` на узле ждёт PostgreSQL ядра и баз не создаёт
  (`Supervisor`: «A node's databases and broker are the core's»). При этом бинарники PostgreSQL
  в установку уже входят, а `Install-Postgres` уже умеет initdb, службу `TaVms.Postgres` и
  `listen_addresses='localhost'`. `services.json` отдельной записи для `vmsfs` с env не имеет —
  ему хватает общих `POSTGRES_*`; блок узла должен приходить через `site.env`.
- Dev/standalone (`ta_vms/.env`, `docker-compose.yml`, `.vscode/launch.json`): одна `ta_fs` на
  PostgreSQL дев-стека; для standalone/ядра это поведение должно остаться.

## Целевая конфигурация подключения

Вводится **один именованный блок для файловой БД** — `POSTGRES_FS_*`:

- `POSTGRES_FS_DB` — имя БД (как сейчас, `ta_fs`).
- `POSTGRES_FS_HOST`, `POSTGRES_FS_PORT`, `POSTGRES_FS_USER`, `POSTGRES_FS_PASSWORD` — где эта
  БД живёт.

Обобщённого механизма `POSTGRES_<NAME>_*` для всех будущих БД не вводим: сегодня блок нужен
только `ta_fs`. При этом механизм создания БД сохраняет существующее правило «какая
`POSTGRES_*_DB` есть в окружении — та и создаётся» и не хардкодит имя `ta_fs`: разрешение
параметров идёт по префиксу переменной (`POSTGRES_<NAME>_DB` → `POSTGRES_<NAME>_HOST/...`,
если они заданы; недостающие — из общего `POSTGRES_*`).

**Приоритет в `VmsFs`:**

- Ядро/standalone/dev (`TAVMS_ROLE` не `node`): существующее поведение сохраняется —
  `VMS_FS_POSTGRES_DSN` → `POSTGRES_DSN` → блок `POSTGRES_FS_*` (если задан, перекрывает
  соответствующие общие значения) → общий `POSTGRES_*` + `POSTGRES_FS_DB`. Новых обязательных
  переменных у них нет, нестандартные dev-развёртывания с `POSTGRES_DSN` не ломаются.
- Узел (`TAVMS_ROLE=node`): `VMS_FS_POSTGRES_DSN` — только явный override для нестандартного
  режима/dev/тестов (установка его никогда не пишет); при его наличии он перекрывает блок.
  `POSTGRES_DSN` на узле задан — ошибка старта с указанием, что общий DSN ядра на узле не
  используется и нужен блок `POSTGRES_FS_*` (или явный `VMS_FS_POSTGRES_DSN`). Иначе обязательны
  все пять переменных `POSTGRES_FS_HOST/PORT/USER/PASSWORD/DB`; отсутствие любой — падение
  `VmsFs` на старте с именем переменной и **без попытки подключиться к общему
  `POSTGRES_HOST`**. Никакого fallback на общие `POSTGRES_*` на узле нет.
- **Логирование.** На старте пишутся только хост и имя БД; пароль и полный DSN (в том числе в
  строке исключения) не логируются.

Правила слоя узла:

- **Никакого молчаливого отката на `ta_fs` ядра.** Из `core.env` узла `POSTGRES_FS_DB`
  убирается (и из `RequiredCoreKeys`), но `.env` в checkout узла всё ещё содержит
  `POSTGRES_FS_DB=ta_fs`, а `core.env` содержит `POSTGRES_HOST=<core>`; поэтому нужна проверка
  роли и явное требование полного блока `POSTGRES_FS_*`, а не наследование общих значений.
- **Linux.** Узел-собственный файл `data/distributed/node.env` (права `0600`, пишется один раз
  при `join`, не перегенерируется на каждом `up`) хранит пять переменных:
  `POSTGRES_FS_HOST=127.0.0.1`, `POSTGRES_FS_PORT=5432`, `POSTGRES_FS_USER=postgres`,
  `POSTGRES_FS_PASSWORD=<сгенерированный на узле пароль>`, `POSTGRES_FS_DB=ta_fs`.
  `write_machine_env` при `role=node` дописывает содержимое `node.env` в конец
  `data/distributed/distributed.env`. Этого достаточно: `distributed.env` уже передаётся как
  `--env-file` в `COMPOSE`/`sidecars()` и как `env_file` в `x-app`, поэтому блок виден и
  сервисам узла, и интерполяции Compose — **без новых `--env-file` во все вызовы `distributed.sh`**.
  Для уже присоединённого dev-узла без `node.env` — дописать/сгенерировать при `up`
  (миграция данных не нужна, обратной совместимости нет).
- **Windows.** Блок пишется в уже существующий `site.env` (`New-SiteEnv`): для `Role=node`
  генерируются `POSTGRES_FS_HOST=127.0.0.1`, `POSTGRES_FS_USER=postgres`,
  `POSTGRES_FS_DB=ta_fs`, `POSTGRES_FS_PASSWORD`, `POSTGRES_FS_PORT` (`Get-FreePort 5432` —
  обычно 5432, при занятости свободный порт записывается в `site.env`). Пароль генерируется на
  узле, а не берётся из пакета ядра. `TaVmsHost` читает его из `site.env` как раньше.
- **DSN — только явный override.** Установочное окружение узла (`join`/установщик/`node.env`/
  `site.env`) никогда не генерирует и не записывает `VMS_FS_POSTGRES_DSN`.
- **Порт 5432 на Linux — стандартный порт локального PostgreSQL узла.** На узле профиль `core`
  не запускается, своего PostgreSQL ядра на этой машине нет, поэтому конфликта нет;
  нестандартный порт, при необходимости, задаётся в `node.env` (интерполяция уже видит его
  через `distributed.env`). Обращение к узлу — по `127.0.0.1`: контейнеры в host-сети, имён
  Compose-сервисов нет.

**Создание БД.** Оба существующих механизма — `scripts/prepare-databases.sh` (обе копии) и
`TaVmsHost.Infrastructure` — для каждой найденной `POSTGRES_<NAME>_DB` определяют параметры её
подключения (блок `POSTGRES_<NAME>_*` или общий `POSTGRES_*`), подключаются к maintenance-БД
соответствующего сервера, проверяют наличие базы, при необходимости создают её и убеждаются,
что подключение к самой созданной/существующей БД работает. На узле механизм запускается с
**только узловым окружением** (`POSTGRES_FS_*`), поэтому создаёт ровно `ta_fs` на локальном
PostgreSQL узла и не трогает базы ядра.

- **Linux:** отдельный one-shot сервис `node-db-init` в профиле `node`, `env_file` — только
  `data/distributed/node.env` (длинный синтаксис с `required: false`, чтобы `docker compose` на
  ядре, где файла нет, не падал), плюс `TAVMS_ROLE=node`; сервисы `/components` ему не
  монтируются (компоненты Dapr принадлежат ядру). `node-vmsfs` зависит от его успешного
  завершения (`condition: service_completed_successfully`).
- **Windows:** `EnsureDatabasesAsync` в `TaVmsHost` для роли `node` поверх блока `POSTGRES_FS_*`
  из `site.env` (общие `POSTGRES_*_DB` ядра на узле не создаются и не проверяются).

Учётная запись блока должна иметь право `CREATE DATABASE` (на локальном PostgreSQL это
пользователь из `initdb`, т.е. `postgres`/суперпользователь). Механизм подготовки проверяет
это явно: при попытке создать отсутствующую БД и отсутствии полномочий — понятная ошибка с
именем БД/переменной, а не отложенный сбой `VmsFs` после старта. На уже существующей БД
отсутствие права создания не мешает подключению, но проверка подключения к самой БД
выполняется всегда.

**Учётные данные PostgreSQL.** В этом шаге для БД используется одна учётная запись из её
блока: ею же выполняется административное `CREATE DATABASE` и ею же подключается сервис.
Разделение на роль DDL/CREATE DATABASE и прикладную роль — отдельная задача, не входящая в
этот шаг.

`VmsFs` миграции не меняет: `VmsDbMigrator` на старте применяет схему с нуля (включая пустую БД
узла).

## Что меняется в коде и установке

### `VmsFs` (`dotnet/video/VmsFs`)

1. **Подключение и старт (`Program.cs`).**
   - Разбор блока `POSTGRES_FS_*` выносится в общий helper, покрытый юнит-тестами: при
     `TAVMS_ROLE=node` обязательны все пять переменных блока, fallback на общий `POSTGRES_*`
     запрещён, `POSTGRES_DSN` запрещён, `VMS_FS_POSTGRES_DSN` — явный override; fail-fast с
     именем отсутствующей/недопустимой переменной. На ядре/standalone порядок сохраняется:
     `VMS_FS_POSTGRES_DSN` → `POSTGRES_DSN` → блок/общий `POSTGRES_*`. Лог на старте — хост и
     имя БД, без пароля и DSN.
   - Одно построенное подключение идёт и в `NpgsqlDataSource`, и в `ClipsDbContext` (как сейчас).
   - Миграции на узле при старте — существующий `VmsDbMigrator` без изменений схемы.
   - `ResolveOwnNodeAsync` остаётся (нужен для `server_id`, `onvif_id`, `roi_id`), но
     комментарии о «двух VmsFs в одной ta_fs» удаляются: теперь его результат — маршрутизация на
     локальные сервисы и список своих камер, а не разграничение общей БД.

2. **Снятие скоупинга общей БД.**

   | Компонент | Что становится лишним | Что остаётся |
   |---|---|---|
   | `ClipCleaner` | проверка принадлежности камеры `OwnServerId` (`CameraSetupCache.ServerId`) | `CameraConfigCache` (pre-record из `VmsCfg`), `StorageListCache`, проверка активного retention-окна |
   | `StorageSpaceCleaner` | `SetScope`/`_scopeReady`/`OwnServerId`, `IsCameraOwnedAsync` и его ветка в `ISpaceCleanerBackend` | advisory-локи хранилища и камеры (сериализация с `RetainEvent` и между проходами), проверка retention-окна, список хранилищ из `VmsCfg` |
   | `LivenessSweeper` | фильтр «строки других узлов в общей таблице» при забывании обрывов | `OwnServerId` и гейт готовности — чтобы перечислять в `VmsCfg` только камеры своего узла; локальная очистка старых `source_outages` |
   | `EdgeImportScheduler` | разделение очереди между узлами (строки теперь только свои) | паринг `server_id` + `onvif_id` для перечисления своих камер и вызова локального `VmsOnvif`; `EdgeImportJobStore` работает с локальной БД |
   | `RoiTranscodeScheduler` | фильтр `setup.ServerId == OwnServerId` по кандидатам (клипы на диске этого узла должны обрабатываться, даже если камера уже переехала) | паринг `server_id` + `roi_id` для вызова локального `roitrc`; настройки ROI из `VmsCfg` |
   | `SourceOutageStore`, `EdgeImportJobStore`, `ClipStorage`, `MetadataSampleStore`, `FsActivityLog` | межэкземплярная координация через общую БД (advisory-локи остаются как средство внутрипроцессной/локальной сериализации) | имена advisory-локов можно оставить прежними: они действуют в пределах своей БД |

   Важный побочный эффект снятия проверок владения: после переезда камеры на другой узел старые
   клипы остаются в БД и на диске прежнего узла и продолжают чиститься по retention/свободному
   месту (сейчас `ClipCleaner`/`StorageSpaceCleaner` их бы пропустили).

3. **Обслуживание архива после переезда/удаления камеры.** Снятие проверки владения поднимает
   вопрос: `ClipCleaner` по-прежнему берёт pre-record из `VmsCfg` по `cameraId`, а
   `StorageSpaceCleaner` и `RetainEvent` — оттуда же. Нужно явно определить и проверить
   поведение для четырёх случаев: камера переехала на другой узел; камера удалена из
   конфигурации; камера временно недоступна (нет связи с `VmsCfg`); профиль/расписание камеры
   изменились после записи архива. Принцип: **метаданные архива и политика его хранения должны
   оставаться достаточными для обслуживания архива на узле-владельце независимо от текущего
   размещения камеры.** В этом шаге фиксируем фактическое поведение существующих данных и кэшей
   (включая дефолты `CameraConfigCache` при `null`) и покрываем его тестами; новые поля в схему
   заранее не добавляем.

   Отдельно правило для неизвестной политики: если конфигурация камеры недоступна (камера
   удалена или связь с `VmsCfg` потеряна), очиститель **не должен удалять по произвольному
   дефолту, который может оказаться мягче реальной политики**. Сейчас `ClipCleaner` при `null`
   берёт `pre_record = 30 с`; для неудерживаемых клипов это надо заменить на консервативное
   поведение — пропуск удаления до появления конфигурации либо явно утверждённый безопасный
   порог — и покрыть тестом. `retained = true` клипы и активные окна retention защищены и так;
   `StorageSpaceCleaner` удаляет по `reserved_bytes` независимо от политики камеры, это
   поведение фиксируется отдельно. Если выяснится, что сохранённых локально параметров
   retention не хватает для корректной очистки после удаления камеры из `VmsCfg`, это
   записывается в отдельный `future_plans`-файл, а не решается скрытым изменением схемы здесь.

4. **Проверка владения корнями хранилищ.** Снятие проверок владения в клинерах требует
   инварианта «физический корень хранилища принадлежит одному узлу и лежит на его диске, а не
   используется камерами разных узлов». Сейчас в `ta_cfg` у `storage` есть только
   `root_path text NOT NULL UNIQUE`, привязки к узлу нет; физическую общность пути по БД не
   проверить. Поэтому добавляется валидация в `VmsCfg` при создании/обновлении/назначении
   хранилища: хранилище не может быть назначено камерам разных узлов (и/или иметь
   конфликтующий корень), ошибка возвращается при записи конфигурации, а не всплывает удалением
   файлов на чужом узле. Покрыть тестом в `VmsCfg.Tests` (или соответствующих тестах
   назначения хранилищ).

5. **Происхождение данных.** Колонку `server_id` в таблицы не добавляем (запрет на
   спекулятивные колонки): происхождение строки — это сама БД узла. Внешние вызовы и события
   по-прежнему несут адресацию камеры/узла. Если на этапе синхронизации с ядром понадобится
   происхождение для строк, его даст узел-отправитель, а не новая колонка сейчас.

### Данные, которые переезжают

Вместе с БД узла переезжают все шесть таблиц `ta_fs`: `clips`, `retention_events`,
`retention_event_deliveries`, `source_outages`, `edge_import_jobs`, `clip_metadata_chunks`, и
миграции (`0000_init.sql`, `0001_retain_event_deliveries.sql`). Таблицы не делятся построчно и не
меняют схему. Прямых читателей вне `VmsFs` нет; `VmsMap`, `VmsAnalytics`, `web_srv`,
`VmsOnvif`, `VmsSingleton` продолжат работать через `FsService` без изменения кода — проверить
нужно адресацию `RetainEvent` (она уже идёт по паре `server_id → fs_id`) и веерные ответы
`web_srv`.

**Веерные запросы `web_srv` — самостоятельная зона риска.** После разделения БД глобальные
листинги (retention events, archive gaps, FS activity и т. п.) собираются от нескольких `Fs` и
становятся основным способом получить общесистемную картину. Аудит и исправления касаются
**реально существующих веерных вызовов** и их объединения результатов, а не перепроектирования
всего `FsService`.

**Идентификаторы записей.** Наружу `FsService` отдаются UUID, а не последовательности:
`clip_uid`, `event_uuid`, `outage_uid`, `job_uid` — `uuid` (`gen_random_uuid()` /
`Guid.NewGuid()`); `event_id` — текстовая метка группы событий, а не адрес строки; единственный
`bigserial` (`clip_metadata_chunks.chunk_id`) наружу не адресуется. Коллизия UUID между узлами
практически невозможна, поэтому составной внешний ID `(fs_id, local_id)` и изменение DTO/API
не вводятся. В шаге 4 — аудит всех RPC `FsService`, принимающих UID без `camera_id`
(`GetRecordingByUid`, `GetClipsForEvent`, `StatArchiveTs`/`ReadArchiveTs`, `GetClipIndexes`,
`ListSourceOutages`/`UpdateSourceOutage` по `outage_uid`, `ListRetentionEvents` по
`event_ids`, `ListExportFiles`/`DeleteExportFile` и т. п.): каждый вызов должен либо
маршрутизироваться по `camera_id → fs_id`, либо уже идти веером и выбирать владельца по
ответу. Если найдётся операция с неоднозначным локальным ключом, не-UUID или без маршрута — это
фиксируется в плане/реализации до разделения БД.

**Детерминированный порядок и пагинация.** Критерии корректности объединения:
1) глобальная сортировка выполняется после объединения результатов; 2) лимит применяется к
общему результату, а не независимо к каждому узлу; 3) порядок — полный и детерминированный:
ключ сортировки конкретного листинга плюс уникальный tie-breaker; для безопасного полного
порядка в объединении — `(ключ, fs_id, id записи)`, где `id` — UUID; 4) курсор пагинации
содержит все компоненты порядка, а не только timestamp; 5) поведение при вставках/удалениях
между страницами описывается как keyset-семантика среди оставшихся записей — это **не**
snapshot нескольких БД; существующий осознанный компромисс `ListRetentionEvents` (курсор по
`latest_alarm_start` последней показанной группы с возможным перекрытием на границе страницы
вместо пропуска событий) сохраняется и документируется. Нужны интеграционные тесты минимум на
двух-трёх независимых БД: одинаковые timestamps; разные timestamps; синтетический случай
одинаковых UUID в разных БД как проверка tie-breaker (не штатная ситуация); переход между
страницами; вставка/удаление между запросами с проверкой заявленной keyset-семантики. Сценарии,
где сейчас лимит/курсор применяется внутри одного экземпляра, нужно явно перевести на общий
результат или зафиксировать изменение контракта.

**Архив после переезда камеры.** Старый период остаётся в БД и на диске прежнего узла. Системный
доступ к нему возможен, если знать прежний узел: естественный механизм — история размещения
камеры (интервалы `camera_id → server_id` в `VmsCfg`, сейчас в `ta_cfg` хранится только текущий
`camera_setup.server_id`). Запрос архива за период тогда спрашивает `VmsCfg`, какие узлы
пересекаются с периодом, и обращается только к их `Fs`, а не веером по всем. Часть `web_srv`
уже делает веер по всем `Fs` (`ArchController` metadata, event-playlist, `ArchiveTsStreamer` по
`clipUid`, разрывы), но адресные запросы по камере (`ListRetentionEvents` с `camera_id`,
preview-HLS, timeline) идут в `Fs` текущего узла и старый период так не увидят. Введение
истории размещения, маршрутизации по ней и поведения при недоступном или выведенном старом
узле — отдельная задача, не входящая в этот шаг; здесь достаточно, что прежний узел остаётся
владельцем своего архива, продолжает его обслуживать и чистить, а новый узел не тащит чужие
клипы к себе.

Переноса старых строк из общей `ta_fs` ядра в БД узлов в этом шаге **нет**: первый релиз ещё не
выпущен, обратная совместимость не поддерживается. Для существующего dev-развёртывания узла:
остановить стек, пересоздать/переинициализировать узел (или удалить его старые строки из `ta_fs`
ядра) и поднять узел с новой БД; `ta_fs` ядра остаётся БД узла ядра (`vmsfs`).

### Установка: `../ta_install` и `NodePackage`

- **Пакет узла.** Убрать `POSTGRES_FS_DB` из `RequiredCoreKeys` и из `core.env` пакета в обеих
  реализациях (`dotnet/core/VmsCfg/Grpc/NodePackage.cs`,
  `../ta_install/windows/TaVmsHost/NodePackage.cs`; в регулярном выражении `CoreKeys` исключить
  только `POSTGRES_FS_DB`, остальные `POSTGRES_*_DB` ядра остаются), обновить `NodePackageTests`
  и `DistributedTests`: узел больше не получает от ядра имя или пароль своей БД архива.
- **Добавление узла.** `TaVmsHost join` (Windows) и `distributed.sh join` (Linux) при первом
  добавлении генерируют узел-собственный блок `POSTGRES_FS_*` (Linux — в `node.env`, Windows —
  ключи в `site.env`): сгенерированный пароль, `POSTGRES_FS_HOST=127.0.0.1`,
  `POSTGRES_FS_PORT=5432` (Windows — `Get-FreePort 5432`), `POSTGRES_FS_USER=postgres`,
  `POSTGRES_FS_DB=ta_fs`. Для уже присоединённого dev-узла — дописать блок при обновлении/`up`
  (без миграции данных).
- **Linux (`docker-compose.distributed.yml`, `scripts/distributed.sh`).**
  - Сервис PostgreSQL узла `node-postgres` в профиле `node` (`treealarm/postgres:latest`, данные
    в `./data/postgres` узла, `network_mode: host`, слушает только `127.0.0.1`; порт — из
    `POSTGRES_FS_PORT`, по умолчанию 5432; пользователь/пароль — из `POSTGRES_FS_USER/PASSWORD`
    через `POSTGRES_USER/POSTGRES_PASSWORD` образа). Значения приходят из `distributed.env`
    (куда `write_machine_env` дописывает `node.env` для `role=node`); на ядре `node-postgres`
    не запускается, поэтому для `${POSTGRES_FS_*}` используются безопасные значения по
    умолчанию (`5432`, пустой пароль), чтобы `docker compose` на ядре не ругался.
  - One-shot `node-db-init` в профиле `node` с `env_file` только `node.env`
    (`required: false`, чтобы compose на ядре не падал из-за отсутствующего файла) и
    `TAVMS_ROLE=node`; запускает `prepare-databases.sh`; `node-vmsfs` зависит от его успешного
    завершения. Компоненты Dapr (`/components`) этому запуску не монтируются (они указывают на
    ядро).
  - `distributed.env` больше не содержит `POSTGRES_FS_DB` из `core.env` (после правки
    `NodePackage`); `write_machine_env` дописывает `node.env` в конец `distributed.env` при
    `role=node` — так блок получают и сервисы узла, и интерполяция Compose без изменений в
    `--env-file` вызовов `distributed.sh`.
- **Windows (`Install-TaVms.ps1`, `TaVmsHost`, `services.json`).**
  - Установщик ставит PostgreSQL и для `Role=node` (бинарники уже входят в установку):
    `Install-Postgres` для узла берёт параметры из блока `POSTGRES_FS_*` (`initdb`, служба
    `TaVms.Postgres`, `listen_addresses='localhost'`, пароль — из узлового блока); правило
    брандмауэра для PostgreSQL остаётся только у ядра. Служба `TaVmsHost` на узле получает
    зависимость от `TaVms.Postgres`.
  - `TaVmsHost.Infrastructure`: разрешение параметров подключения по префиксу (для
    `POSTGRES_FS_DB` — блок `POSTGRES_FS_*`, на узле обязателен полностью); `WaitForPostgresAsync`
    получает параметры блока; `EnsureDatabasesAsync` на узле выполняется только для блока
    `POSTGRES_FS_*` (DB ядра не создаются и не проверяются).
  - `Supervisor` разделяет две зависимости: локальный PostgreSQL узла (обязателен до старта
    `vmsfs` и его `EnsureDatabasesAsync`) и PostgreSQL/RabbitMQ ядра (нужны sidecar'ам, state
    store и остальным сервисам). Ожидание core-инфраструктуры для узла не должно блокировать
    старт `vmsfs` — ограниченный таймаут на core-блок и на готовность sidecar'а, после которого
    `vmsfs` запускается и умеет переживать недоступность Core (проверка A); остальной стек
    поднимается как раньше, когда core отвечает. Поведение зафиксировать в `TaVmsHost` и
    тестах; `Supervisor` не переписывается целиком.
  - `windows/config/services.json`: для `vmsfs` env не меняется — блок приходит через
    `site.env`.
  - `windows/README.md` и `README.md` `ta_install`: узел теперь держит PostgreSQL (только для
    `ta_fs`, loopback), обновить фразу «A node runs no PostgreSQL».

### Dev-окружение и тесты

- Dev/standalone (`ta_vms/.env`, `docker-compose.yml`, `.vscode/launch.json`) не меняют
  поведение: `VmsFs` ядра/standalone подключается к `ta_fs` дев-стека по общему блоку
  (`POSTGRES_*` + `POSTGRES_FS_DB`, при желании `POSTGRES_FS_*` как частичное перекрытие).
  Новых обязательных переменных для dev нет; `VMS_FS_POSTGRES_DSN` и `POSTGRES_DSN` остаются
  для тестов/нестандартных dev-развёртываний.
- `VmsFs.Tests`: юнит-тесты разбора приоритета подключения (блок узла, запрет fallback на общий
  `POSTGRES_*`, отказ по `POSTGRES_DSN` на узле, fail-fast при роли узла на каждой
  отсутствующей переменной, `VMS_FS_POSTGRES_DSN` как явный override, сохранение `POSTGRES_DSN`
  на ядре/standalone, отсутствие пароля/DSN в логе), удаление/переработка тестов
  `StorageSpaceCleaner` про владение камерой (`IsCameraOwnedAsync`, `Owned`, `OtherNodeId`), тесты
  поведения клинеров после переезда/удаления камеры из `VmsCfg` и консервативного поведения при
  неизвестной политике, проверка, что PostgreSQL-тесты (`VMS_FS_TEST_DSN`) по-прежнему проходят
  на отдельной scratch-БД; тест на двух разных БД, что очистка и `ClaimAsync` не видят чужих
  строк.
- `VmsCfg.Tests`: `NodePackageTests` без `POSTGRES_FS_DB` в пакете узла; валидация владения
  корнем хранилища (запрет назначения одного хранилища камерам разных узлов).
- `../ta_install/windows/TaVmsHost.Tests`: `DistributedTests` (узел без core-`POSTGRES_FS_DB`),
  `StackConfigTests`, тесты `Infrastructure.DatabaseNames`/`EnsureDatabasesAsync` на узловой
  блок (и что базы ядра на узле не трогаются), тест раздельного ожидания PostgreSQL
  (локальный блок узла vs core-блок) и старта `vmsfs` при недоступном Core в `Supervisor`.
- Интеграционные тесты веерных запросов `web_srv` на двух-трёх независимых БД (критерии — в
  разделе «Данные, которые переезжают»).
- CI `tests.yml`: вместо одной scratch-БД `ta_fs_test` для новых тестов веера поднимаются
  дополнительные scratch-БД (или схема теста с несколькими инстансами `Fs`); существующие
  PostgreSQL-тесты продолжают использовать `VMS_FS_TEST_DSN`.

## Чего этот шаг НЕ делает

- **Не переносит конфигурацию из `VmsCfg`.** Камеры, профили записи, расписания
  (`ScheduleCache`), хранилища и назначения, `MEDIA_SERVER_PAIRS`, pre/post-секунды, ROI-настройки
  и alarm override по-прежнему читаются из `VmsCfg` на ядре (`CameraConfigCache`,
  `CameraSetupCache`, `StorageListCache`, `CameraStorageCache`, `AlarmRecordingService`). Без
  `VmsCfg` кэши пусты, `ResolveOwnNodeAsync` повторяет попытки, фоновые очистки/импорт/ROI/обход
  обрывов не запускаются.
- **Не делает узел автономным сам по себе.** Границы расписаний (`VmsSingleton.
  RecordingScheduleService`), истечение alarm override (`VmsSingleton.
  AlarmOverrideExpiryService` + `VmsCfg`), конфигурация `video_srv`, брокер RabbitMQ, Dapr
  state store, Sentry/Consul, Keycloak и вход пользователей остаются на ядре. `video_srv` без
  `VmsCfg` по-прежнему не выходит из стартового цикла, Dapr/RabbitMQ/локальные расписания и
  alarm override в этом шаге не исправляются. После этого шага можно обещать только:
  «`VmsFs` хранит и мигрирует метаданные архива в своей БД, независимой от БД ядра», а не
  «узел работает без Core».
- **Не реализует внешний общий PostgreSQL** (`POSTGRES_FS_HOST` на сервер площадки, имена
  `ta_fs_<node>`): блок `POSTGRES_FS_*` оставляет такую возможность на будущее, но в этом шаге
  поддерживается только локальный PostgreSQL узла.
- **Не делает синхронизацию с ядром и обмен событиями** (этап 5), **не переносит локальный
  placement/доверие** (этап 6), **не добавляет автоматический тест отключения** (этап 7), **не
  добавляет историю размещения камеры** и маршрутизацию архива по ней.
- **Не меняет схему `ta_fs`** и не добавляет колонку `server_id`.

Явная зависимость следующего шага: локальный снимок конфигурации узла + локальная оценка
расписаний и alarm override (этап 3–4 плана 47) опираются на то, что БД архива уже принадлежит
узлу; без этого шага перенос конфигурации не дал бы узлу писать архив.

## Шаги реализации

Атомарные шаги с проверкой после каждого; каждый — отдельный коммит в ветке
`autonomous-nodes/local-fs-db` (ветка с тем же именем в `../ta_install` для его части).

0. **Аудит зависимостей `VmsFs` от Core (техническая проверка, код не меняется).**
   - Зафиксировать таблицу: какие зависимости блокируют старт процесса `VmsFs` (мигратор и
     подключение к БД; проверка конфигурации), а какие только отключают функциональность
     (Dapr pub/sub подписки, `VmsCfg`-кэши, `ResolveOwnNodeAsync`, нотификаторы, уведомления).
     Подтвердить фактическим запуском процесса с доступной локальной БД и недоступными
     Core-сервисами (в том числе без sidecar), чтобы не смешивать шаг 48 с автономизацией
     Dapr/конфигурации. Результат — короткая запись в PR/плане, без исправления этих
     зависимостей здесь (кроме того, что нужно для проверки A).
1. **Подключение `VmsFs` и создание БД; пакет узла.**
   - `VmsFs/Program.cs`: helper разбора `POSTGRES_FS_*` с приоритетом из раздела «Целевая
     конфигурация подключения» (ядро/standalone — прежний порядок с `POSTGRES_DSN`; узел — без
     fallback и без `POSTGRES_DSN`, fail-fast с именем переменной; `VMS_FS_POSTGRES_DSN` —
     явный override); лог только хост/имя БД. Юнит-тесты.
   - `prepare-databases.sh` в обеих копиях (`ta_vms/scripts` и `../ta_install/scripts`) и
     `../ta_install/windows/TaVmsHost/Infrastructure.cs`: разрешение параметров блока по префиксу
     `POSTGRES_<NAME>_*` с fallback на общий (на узле — строго полный `POSTGRES_FS_*`),
     подключение к maintenance-БД нужного сервера, проверка/создание и проверка подключения к
     самой БД; явная ошибка без права `CREATE DATABASE` для отсутствующей БД.
   - `NodePackage` (VmsCfg и TaVmsHost): убрать `POSTGRES_FS_DB` из пакета и required-ключей;
     тесты. `join`/установка пишут узловой блок в env-слой узла (`node.env` / `site.env`),
     никогда не DSN.
   - Проверка: `scripts/prepare-databases.sh --check` на dev-окружении; `dotnet test
     dotnet/video/VmsFs.Tests`, `VmsCfg.Tests`, `../ta_install/windows/TaVmsHost.Tests`
     (включая сценарий двух блоков и отказ без права `CREATE DATABASE`).
2. **Снятие скоупинга общей БД в `VmsFs` и инварианты владения.**
   - `ClipCleaner`, `StorageSpaceCleaner` (+ `ISpaceCleanerBackend`), `LivenessSweeper`,
     `EdgeImportScheduler`, `RoiTranscodeScheduler`, комментарии в `Program.cs` и
     `SourceOutageStore`; обновить тесты `StorageSpaceCleanerTests` и др.
   - Проверка и тесты поведения клинеров после переезда/удаления камеры из `VmsCfg`
     (раздел «Обслуживание архива после переезда/удаления камеры»), включая консервативное
     поведение при неизвестной политике камеры вместо дефолта pre-record.
   - Валидация в `VmsCfg`: хранилище не назначается камерам разных узлов; тесты.
   - Проверка: `VmsFs.Tests` (с `VMS_FS_TEST_DSN` и без), `VmsCfg.Tests`, `dotnet build` всего
     решения.
3. **Локальный PostgreSQL на узле (Linux и Windows).**
   - Linux: `docker-compose.distributed.yml` — `node-postgres` (порт 5432/`POSTGRES_FS_PORT`,
     пользователь/пароль из блока), `node-db-init` (только `node.env` с `required: false` и
     `TAVMS_ROLE=node`), зависимость `node-vmsfs`; `scripts/distributed.sh` — `node.env`
     пишется при `join`/`up` и дописывается в `distributed.env` при `role=node`, без правки
     `--env-file` во всех вызовах; обновить `README.md` `ta_install`.
   - Windows: `Install-TaVms.ps1` — `Install-Postgres` для `Role=node` по блоку `POSTGRES_FS_*`,
     ключи блока в `site.env`, зависимость службы `TaVmsHost` от `TaVms.Postgres`,
     `EnsureDatabasesAsync` по узловому блоку; `Supervisor` — раздельное ожидание локального
     PostgreSQL и core-инфраструктуры, старт `vmsfs` не блокируется недоступностью Core
     (проверка A); тесты `TaVmsHost.Tests`; обновить `windows/README.md`.
   - Проверка: `docker compose ... config` показывает правильные порт/переменные; на узле
     `join` + `up`: создаётся `ta_fs` на локальном PostgreSQL, `node-vmsfs` стартует, миграции
     с нуля применяются, строки пишутся локально, `ta_fs` ядра не пополняется строками узла;
     установка `Role=node` на тестовой Windows-машине, перезагрузка, узел поднимается с
     локальной БД.
4. **Веерные запросы и документация, финальная проверка.**
   - Аудит всех RPC `FsService`, принимающих UID без `camera_id`, и существующих веерных вызовов
     `FsService` в `web_srv`; исправление мест с лимитом/курсором внутри одного экземпляра на
     общий результат, полный детерминированный порядок `(ключ, fs_id, id)` и курсор со всеми
     компонентами; описание keyset-семантики (без обещания snapshot нескольких БД);
     интеграционные тесты веера на 2–3 независимых БД (одинаковые timestamps, синтетические
     одинаковые UUID, переход между страницами, вставка/удаление между запросами).
   - `docs/architecture/database.md` (блок `POSTGRES_FS_*` и узловая БД `ta_fs`, кто её
     создаёт), `docs/architecture/distributed.md` (узел держит локальный PostgreSQL для `ta_fs`,
     что осталось на ядре).
   - Проверка: полный прогон тестов; сценарии из критериев готовности.

### Размер ветки и разбиение на этапы

Оценка после упрощения: **средняя ветка**, 2 репозитория (`ta_vms` и `ta_install`), порядка
22–30 файлов, ≈ 1000–1500 изменённых строк с учётом compose/PowerShell/тестов/документации;
заметная часть — удаление скоупинга и комментариев. Основная трудоёмкость — установка
PostgreSQL на двух платформах и веерные запросы `web_srv`. Протоколы, схема БД, публичные API и
C#-контракты не меняются. Около 5 коммитов по шагам выше; шаги 1–2 можно вести раньше шага 3.

## Статус реализации и аудит (2026-12-25)

Реализовано в ветке `autonomous-nodes/local-fs-db` (коммиты `ta_vms` `edfd40ab`, `6dfab302`,
последующий шаг 4; `ta_install` `9d295c9`, `6921bf8`):

- **Шаг 0 (аудит зависимостей VmsFs от Core).** Статически подтверждено: единственный прямой
  потребитель `ta_fs` — `VmsFs`; остальные сервисы ходят через `FsService`. Блокируют старт
  процесса `VmsFs` только разбор/подключение его БД и `VmsDbMigrator` (обеспечение БД —
  `node-db-init`/`TaVmsHost`); недоступность Core отключает функциональность: Dapr pub/sub
  подписки (`CameraConfigSubscriber`, `CameraStorageSubscriber`), кэши `VmsCfg`
  (`CameraConfigCache`, `CameraSetupCache`, `StorageListCache`, `CameraStorageCache`),
  `ResolveOwnNodeAsync`, нотификаторы (`DaprRetentionEventNotifier`, `DaprSourceVideoNotifier`,
  `AlarmRecordingService`) и ожидание Core в `Supervisor` на Windows (ограничено таймаутом).
  Живой запуск процесса без Core (критерий 4, A1/A2) ещё не выполнялся.
- **Аудит RPC `FsService` по UID/группе/пути без `camera_id`:**

  | RPC | Кто вызывает | Маршрутизация / владелец |
  |---|---|---|
  | `GetRecordingByUid` | `web_srv` (`ArchController.Hls`) | веер по всем `Fs`, владелец по ответу; результаты упорядочены по `fs_id` |
  | `GetClipsForEvent` | `web_srv` (`FSController`, `ArchController.Hls`, `HlsArchiveService`) | веер по всем `Fs`, первый непустой ответ в порядке `fs_id` |
  | `GetClipIndexes` | `HlsArchiveService` | клиент того `Fs`, у которого уже получены клипы события/камеры |
  | `StatArchiveTs` / `ReadArchiveTs` | `ArchiveTsStreamer`, `FSController` (frame-jpeg) | stat — веер и владелец по `Exists` в порядке `fs_id`, чтение — тем же клиентом; frame-jpeg — `camera_id → fs_id` |
  | `ListSourceOutages` / `UpdateSourceOutage` | `ArchiveGapsController` | по `camera_id → fs_id` или веер с общим лимитом; `outage_uid` — веер `FindAsync`, затем update владельцу |
  | `ListRetentionEvents` (`event_ids`) | `web_srv` | по `camera_id → fs_id` или веер; курсор `(latest_alarm_start, event_id)` |
  | `ListExportFiles` | `EdgeArchiveController` | веер по всем `Fs` (фильтр `camera_id`), общий детерминированный порядок |
  | `StatExportFile` / `ReadExportFile` | `EdgeArchiveController` | stat — веер, владелец по `Exists` в порядке `fs_id`, чтение — тем же клиентом |
  | `DeleteExportFile` | нет вызовов в `web_srv` | RPC существует, маршрутизировать пока нечего |
  | `GetFsActivity` | `FSController` | веер с общим лимитом и детерминированным порядком |
  | `ListSourceStates` | `VmsMap` | по текущему `server_id` камеры → `fs_id` (без веера; старый архив после переезда — отложенная история размещения) |

  Неоднозначных локальных не-UUID ключей в API нет: `clip_uid`, `event_uuid`, `outage_uid`,
  `job_uid` — UUID; `event_id` — глобальная метка группы; `rel_path` экспорта начинается с
  `camera_id`; `clip_metadata_chunks.chunk_id` наружу не адресуется. DTO/API идентификаторов не
  менялись.
- **Шаги 1–4:** блок `POSTGRES_FS_*`, разрешение блоков в `prepare-databases.sh`/`TaVmsHost` и
  пакет узла без `POSTGRES_FS_DB`; снятие скоупинга общей БД и консервативный `ClipCleaner` при
  неизвестной политике (пробел вынесен в [future_plans/49](49-clip-cleanup-without-camera-policy.md));
  валидация владения хранилищем в `VmsCfg`; локальный PostgreSQL узла в Linux compose и
  Windows-установщике, раздельное ожидание в `Supervisor`; детерминированное веерное слияние в
  `FsFanOutMerge` с составным курсором `retention-events`.
- **Проверено:** `dotnet build dotnet/ta_vms.sln`; `VmsFs.Tests` (72, с временным PostgreSQL),
  `VmsCfg.Tests` (230, с PostgreSQL), `web_srv.Tests` (135, включая 7 тестов веера
  `FsFanOutMergeTests`), `TaVmsHost.Tests` (90); `tsc -b` клиента; `docker compose config` для
  профилей `node` и `core`; `prepare-databases.sh` — создание БД по блоку, `--check`, ошибка
  отсутствия `CREATE DATABASE`.
- **Осталось выполнить вручную (критерии 4, 5, 6):** живая проверка A1/A2 процесса `VmsFs` без
  Core (Linux и Windows), `distributed.sh join`/`up` на реальном узле, установка `Role=node` на
  тестовой Windows-машине с перезагрузкой.

## Риски и обратная совместимость

- **Обратной совместимости нет** (до первого релиза): миграции строк из общей `ta_fs` ядра в
  узловые БД нет; существующие dev/многоузловые установки пересоздают БД узлов или
  переприсоединяют узлы. Перезапуск стека с прежними env, где узел ещё смотрит на `ta_fs` ядра,
  должен быть невозможен: проверка роли узла и отсутствие любой из переменных
  `POSTGRES_FS_HOST/PORT/USER/PASSWORD/DB` (а также запрет `POSTGRES_DSN`) дают явную ошибку, а
  не тихое подключение к чужой базе.
- **Переезд камеры между узлами.** Старый архив остаётся в БД и на диске прежнего узла; новый
  узел не увидит старый период в своей БД (раньше общая БД перечисляла строки, но файлы всё
  равно лежали на диске старого узла). Это осознанное следствие владения узлом; системный
  доступ к старому архиву возможен через историю размещения камеры (`camera_id → server_id` по
  интервалам в `VmsCfg`) и обращение к прежнему узлу, но такой истории в `ta_cfg` сейчас нет
  (только текущий `camera_setup.server_id`), а адресные запросы по камере идут в `Fs` текущего
  узла. Маршрутизация по истории размещения и поведение при недоступном/выведенном старом
  узле — отдельная задача, не этот шаг. Очистка старого архива на прежнем узле работает только
  после снятия проверок владения (шаг 2), а достаточность локальных данных/кэшей для его
  retention после удаления камеры из `VmsCfg` проверяется отдельно; при нехватке — отдельный
  `future_plans`-файл.
- **Общие корни хранилищ.** Снятие проверки владения в `StorageSpaceCleaner`/`ClipCleaner`
  предполагает, что корень хранилища принадлежит одному узлу и доступен только ему; два узла с
  одним корнем начнут удалять клипы друг друга. Валидация в `VmsCfg` (шаг 2) закрывает случай
  «одно хранилище назначено камерам разных узлов»; физическую общность пути на разных машинах
  БД проверить не может, поэтому это остаётся требованием к настройке дисков и документации.
- **Веерные запросы `web_srv`.** При разделении БД глобальные листинги (retention events,
  archive gaps, FS activity и т. п.) объединяют ответы нескольких `Fs`; без явной глобальной
  сортировки/лимита/пагинации они начнут терять или дублировать строки. Закрывается шагом 4 и
  интеграционными тестами на 2–3 независимых БД; адресные запросы по камере уже идут в её узел.
- **Windows `TaVmsHost`.** Ожидание core-PostgreSQL/RabbitMQ в `Supervisor` сейчас глобальное:
  на узле оно заблокирует и `vmsfs` при недоступном Core (а ожидание готовности sidecar'а может
  заблокировать его и после разделения). Нужно разделить ожидание локального и core-блока с
  ограниченным таймаутом для core/sidecar (шаг 3); иначе проверка A на Windows выполняется
  только запуском процесса мимо Supervisor, и это нельзя выдавать за автономность стека.
- **Порт 5432 на Linux-узле.** `node-postgres` в host-сети занимает 5432 на машине узла;
  предполагается, что на узле не запускается PostgreSQL ядра и порт свободен (для профиля
  `node` это так). Если 5432 занят другим ПО, порт переопределяется в `node.env`; Windows-
  установщик берёт свободный порт начиная с 5432.
- **Установка и эксплуатация.** На Linux и Windows добавляется ещё один PostgreSQL на узел
  (место на диске, обновление, резервное копирование данных узла); на Windows — новая
  зависимость службы и шаг установки. Риск ошибки в `TaVmsHost`/`installer` смягчается тестами
  `TaVmsHost.Tests` и ручной проверкой на тестовой машине; данные узла — это метаданные архива,
  их потеря не теряет сами файлы, но лишает индекс.
- **Dapr-инфраструктура остаётся на ядре.** Даже с локальной БД узел без Core не получит
  сертификат Sentry/Consul, state store и брокер; `AddDaprClient`/`AddDaprPubSubClient`,
  `CameraConfigSubscriber`, `CameraStorageSubscriber`, нотификаторы и `ResolveOwnNodeAsync`
  зависят от core-Dapr и `VmsCfg`. Поэтому проверка A покрывает процесс `VmsFs` и его локальную
  БД, а не полноценную работу без Core; проверка B — отдельные следующие этапы.

## Критерии готовности и что проверять

1. **Аудит подключений и зависимостей.** Подтверждено, что к `ta_fs` напрямую подключается
   только `VmsFs`; все остальные — через `FsService`. Таблица зависимостей `VmsFs` от Core
   (что блокирует старт процесса, что отключает функциональность) записана как результат шага 0.
   Аудит всех RPC `FsService`, принимающих UID без `camera_id` (по `clip_uid`, `event_uuid`,
   `outage_uid` и т. п.), подтвердил: каждый вызов либо маршрутизируется по `camera_id → fs_id`,
   либо уже веерный и выбирает владельца по ответу; неоднозначных локальных не-UUID ключей в
   API нет. Составной внешний ID не вводится, DTO/API не меняются.
2. **Обычные тесты и веер.** `dotnet test dotnet/video/VmsFs.Tests/VmsFs.Tests.csproj` (с
   `VMS_FS_TEST_DSN` и без — PostgreSQL-тесты пропускаются, не падают),
   `VmsCfg.Tests`, `../ta_install/windows/TaVmsHost.Tests`; новые юнит-тесты разбора
   подключения, запрета fallback на узле, отказа по `POSTGRES_DSN` на узле, `VMS_FS_POSTGRES_DSN`
   как override, сохранения `POSTGRES_DSN` на ядре/standalone и очистки без владения проходят.
   Интеграционные тесты веера на 2–3 независимых БД проходят: глобальная сортировка после
   объединения, общий лимит, полный детерминированный порядок `(ключ, fs_id, id)` и курсор со
   всеми компонентами, keyset-семантика при вставке/удалении между страницами; одинаковые
   timestamps, синтетические одинаковые UUID, переход между страницами.
3. **Миграции с нуля.** На пустой БД узла `VmsFs` стартует и применяет `0000_init.sql` и
   `0001_retain_event_deliveries.sql`; повторный старт идемпотентен. Создание БД узла с
   учёткой без права `CREATE DATABASE` даёт понятную ошибку в механизме подготовки, а не
   отложенный сбой `VmsFs`.
4. **Проверка A — локальная БД без Core, разделённая на уровни.**
   - **A1 — процесс и БД без конфигурации:** при недоступных сервисах ядра (PostgreSQL ядра,
     `VmsCfg`, RabbitMQ/Sentry; при запуске процесса с локальным/без sidecar — в зависимости от
     стенда) `VmsFs` стартует, мигрирует свою локальную БД, поднимает gRPC и выполняет операции,
     не требующие конфигурации Core: `GetRecordings`, `IngestClip` (при `CameraConfig == null`
     клип сохраняется как retained). В логах — повторные попытки
     `ResolveOwnNodeAsync`/Dapr-клиентов, но не ошибка подключения к БД ядра.
   - **A2 — `RetainEvent` и конфигурационно-зависимые побочки:** запись `RetainEvent` в
     локальную БД проходит (pre/post при недоступном `VmsCfg` берутся из текущих дефолтов —
     это фиксируется тестом), но alarm override (`VmsCfg.ActivateAlarmOverride`), push
     `SetCameraState` в `video_srv` и публикация уведомлений без `VmsCfg`/Dapr ожидаемо
     логируют ошибку и не считаются работающими офлайн.
   **Проверка B — полноценная работа без Core** (конфигурация камеры локально, локальные
   расписания/alarm override, события без RabbitMQ/Sentry) в этот шаг не входит и не считается
   пройденной.
5. **Узел с локальной БД (Linux).** `docker compose ... config` с `distributed.env` (куда
   дописан `node.env`) даёт правильные порт/переменные для `node-postgres`, `node-db-init` и
   `node-vmsfs`; `distributed.sh join` → `up`: поднимаются `node-postgres` и `node-db-init`,
   `node-vmsfs` работает с `ta_fs` на узле; запись клипа через `IngestClip` и `RetainEvent`
   видны в локальной БД и отсутствуют в `ta_fs` ядра; два узла не видят и не удаляют строки
   друг друга; `StorageSpaceCleaner`/`ClipCleaner` чистят локальные клипы, включая клипы
   камеры, уже переехавшей на другой узел.
6. **Windows-узел.** Установка `Role=node` ставит локальный PostgreSQL, `TaVmsHost` ждёт его и
   создаёт `ta_fs` по узловому блоку, `vmsfs-<node>` стартует и пишет в локальную БД;
   перезагрузка машины сохраняет БД и работу узла в этой части; при остановленном Core
   локальный PostgreSQL не ожидает core-инфраструктуру и `vmsfs` стартует (проверка A).
7. **Проверка отсутствия молчаливого отката и секретов.** Узел без любой из переменных
   `POSTGRES_FS_HOST/PORT/USER/PASSWORD/DB` (и без явного `VMS_FS_POSTGRES_DSN`) не стартует и
   называет переменную; `core.env` узла не содержит `POSTGRES_FS_DB` ядра; общий `POSTGRES_HOST`
   и `POSTGRES_DSN` ядра не используются как fallback для `ta_fs` на узле; установка узла
   никогда не записывает `VMS_FS_POSTGRES_DSN`; лог на старте содержит хост/имя БД, но не
   пароль и не DSN.
8. **Владение хранилищами.** Попытка назначить одно хранилище камерам разных узлов
   отклоняется `VmsCfg` с явной ошибкой; тест проходит.
9. **Поведение архива после переезда/удаления камеры.** Поведение `ClipCleaner`/
   `StorageSpaceCleaner`/`RetainEvent` для переехавшей, удалённой и временно недоступной
   камеры (и изменившегося профиля) определено и покрыто тестами; при неизвестной политике
   камеры очиститель не удаляет по произвольному дефолту, а действует консервативно
   (пропуск удаления либо явно утверждённый безопасный порог) с тестом; `retained = true` и
   активные окна retention защищены; если существующих локальных данных не хватает — это
   вынесено в `future_plans`, а не оставлено неявным.
10. **Standalone/dev не сломан.** Одномашинная установка и dev-стек по-прежнему работают на
    `ta_fs` PostgreSQL ядра/дев-стека без новых обязательных переменных; нестандартный dev с
    `POSTGRES_DSN` продолжает работать.
11. **Чего НЕ проверяем как пройденное:** полную работу узла без Core (запись по расписанию и
    тревоге, подъём `video_srv` из локальной копии конфигурации, отсутствие зависимости от
    RabbitMQ/Keycloak), внешний общий PostgreSQL — это следующие шаги плана 47 / отдельная
    задача; в отчёте о готовности этого шага это должно быть сказано прямо.
