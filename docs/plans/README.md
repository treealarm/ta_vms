# Plans

An open plan is written here, in Russian. A finished plan moves to [archive/](archive/) — history, not
a task.

## Open plans

A problem found while doing something else is written here only when the operator agrees to record
it: one file per topic, with what was established and what remains. A small finding in the area
being worked on is fixed along the way instead; a larger one is raised in the reply first, and no
file is created until the operator says so. These files are not commitments and not a priority
backlog: they keep knowledge between sessions.

When work on a topic starts, its plan moves into the work (a plan file, a PR), and the file here is
deleted or cut down to what is left. Closed plans are kept in [archive/](archive/) as the history
of resolved topics; they are not in the table below.

**The number in a file name is the order of estimated simplicity, not importance:** `01` is what is
cheapest to start with, `17` is what needs several machines, hardware or outside decisions. The
order is approximate: topics overlap, and dependencies are named in the files themselves. When the
order is reconsidered the files are renumbered and references to them corrected — look them up by
name, not by number. **Numbers of open plans and of [archive/](archive/) do not overlap:** a closed
plan keeps its number in history, and a new one takes a free number even if it is above the last
one.

| Файл | Тема | Объём |
|---|---|---|
| [17-scale-bench-100k.md](17-scale-bench-100k.md) | Полный стенд на 100 000 камер — распределённое развёртывание; что проверено локально и что осталось | очень крупный, несколько машин |
| [25-ptz-mounts-and-self-guidance.md](25-ptz-mounts-and-self-guidance.md) | Наведение PTZ на наклонном, боковом или перевёрнутом креплении (модель с полным поворотом вместо двух прямых) и самоведение без калибровки, которое сейчас может уходить в разнос (добавлено позже, номер не по порядку) | средне-крупный, нужен стенд |
| [34-remote-alarm-archive-byos.md](34-remote-alarm-archive-byos.md) | Внешняя копия тревог на собственных VPS пользователя, только MVP: пул S3-совместимых узлов в режиме failover (строгий приоритет, одна копия на клип), раздел `Remote VPS` — подключение готового хранилища или установка на чистый VPS и смена настроек (срок хранения, максимальная заполненность, резерв), двухфазная публикация с SHA-256 и правами только на запись и чтение, несколько установок на одном узле с каталогом и наглядным обзором «объект → регистратор → камера → дни», опциональное освобождение локального места после подтверждённой копии, раздел «Удалённый архив» в VMS для просмотра и восстановления без локальной базы (добавлено позже, номер не по порядку) | крупный |
| [44-automation-platform.md](44-automation-platform.md) | Automation: Python-скрипты с учётной записью и правами VMS, декларативные подписки сценариев в VmsCfg, ScriptEventDispatcher в потоке EventRouter (best-effort по stdin), ScriptRunner в VmsSingleton со служебным каналом токена (Named Pipe / Unix Socket), существующий API web_srv, Python SDK, Script Manager (добавлено позже, номер не по порядку) | крупный |
| [45-retail-chain-requirements.md](45-retail-chain-requirements.md) | Требования сети магазинов: аналитика по лицам, возрасту, одежде и полу, поиск и отчёты, тепловые карты, двустороннее аудио, tampering detector, резервные копии конфигурации, интеграция с кассами; 1800 магазинов и 3 центральных сервера (текст запроса как есть) | очень крупный |
| [46-intercam-reid-integration-test.md](46-intercam-reid-integration-test.md) | Сквозной тест межкамерного re-id на двух виртуальных камерах с подготовленными записями двух людей: A с A, B с B, без ложных объединений, события и поиск по архиву, устойчивость к перезапуску и повторной доставке; приёмка плана 15 (добавлено позже, номер не по порядку) | средний |
| [47-autonomous-nodes.md](47-autonomous-nodes.md) | Node, Site и Core: границы автономности, владение и граф веток. Следующий шаг — 47f | индекс |
| [47a-role-profiles-and-installation-isolation.md](47a-role-profiles-and-installation-isolation.md) | Профили, манифест экземпляров, изоляция имён и ресурсов на одном хосте | крупный |
| [47b-site-standalone-store.md](47b-site-standalone-store.md) | Site без Core, пустой реестр без фиктивного видеосервера, вход и восстановление магазина | крупный |
| [47c-node-local-infrastructure.md](47c-node-local-infrastructure.md) | Локальный Dapr, модули связи в VmsSingleton и потоковые RPC внутри магазина | крупный |
| [47f-node-local-analytics-alarm-path.md](47f-node-local-analytics-alarm-path.md) | Локальное удержание по детекции и архивный режим аналитики на Site | крупный |
| [47h-store-merge-join-and-detach.md](47h-store-merge-join-and-detach.md) | Доверенное членство, объединение двух standalone, detach, отзыв и возврат | крупный |
| [47i-automated-disconnect-test.md](47i-automated-disconnect-test.md) | Матрица 25 отказов серии, сквозной стенд магазина и переключение поставки | крупный |
| [47j-thin-core-and-core-data.md](47j-thin-core-and-core-data.md) | Тонкий Core: реестр, политики, проекции и отказоустойчивость | крупный |
| [47k-site-core-sync.md](47k-site-core-sync.md) | Site ↔ Core: совместимость версий, отчёты и массовое восстановление соединений | крупный |
| [47l-proposals-and-conflicts.md](47l-proposals-and-conflicts.md) | Предложения, расхождения и ручное решение у владельца | средний |
| [47m-core-site-join-and-detach.md](47m-core-site-join-and-detach.md) | Членство Site в Core, делегирование прав и отключение | средне-крупный |
| [47o-direct-video-access.md](47o-direct-video-access.md) | Прямой просмотр из центра: live от назначенного MediaMTX, HLS через Site, отзыв сеансов | крупный |
| [47n-core-global-map-and-monitor.md](47n-core-global-map-and-monitor.md) | Глобальная карта, сетевое дерево и монитор нескольких магазинов | крупный |
| [47p-flexible-compute-placement.md](47p-flexible-compute-placement.md) | Вычислительный Node, протокол worker и аренда GPU для необязательных задач (независимо от Core после 47i) | крупный |
| [50-plan48-node-manual-checks.md](50-plan48-node-manual-checks.md) | Ручные проверки узла с локальной БД `ta_fs` на реальном Linux-узле (`distributed.sh join`/`up`) и на Windows (установка `Role=node`, перезагрузка, проверка A1/A2); всё, что не потребовало кода и осталось от закрытого плана 48 | средний, нужны стенды Linux и Windows |
| [51-s3-recording-storage.md](51-s3-recording-storage.md) | Запись архива прямо на S3-совместимое хранилище (Amazon S3, SeaweedFS, RustFS и подобные, часть из них не поддерживает все возможности AWS S3): S3 как тип хранилища наряду с локальным диском, минимальный набор операций, локальный буфер, проигрывание через range-чтение, удаление и ёмкость без свободного места тома, GUI-проверка подключения (добавлено позже, номер не по порядку) | крупный |

## Closed plans

Closed plans: the node local schedules and alarms plan closed on 2027-01-02, [`47e-node-local-schedules-and-alarms.md`](archive/47e-node-local-schedules-and-alarms.md) — локальные расписания и alarm override без Site, единственная точка применения записи, локальный обработчик правил датчиков и пожарной панели с доставкой реакций, область исполнения подписок в GUI; живые проверки четырёх потоков одной камеры, ONVIF/входа/панели без Site до клипов, reconnect, подтверждения тревоги через веб-API и неподдерживаемой подписки в живом GUI; the outbound journal and site exchange plan closed on 2027-01-02, [`47g-node-outbound-journal-and-site-exchange.md`](archive/47g-node-outbound-journal-and-site-exchange.md) — журналы владельцев, барьеры и восстановление пробелов, заменяемое состояние, бюджеты и квоты, обратный путь к оборудованию, команды и наблюдения интеграций, live через назначенный MediaMTX и WHEP на владеющем Node; живая проверка Compose/MediaMTX/Keycloak и исправления проводки `VmsCfg`, `VmsFs`, `VmsSingleton`, `video_srv` и `VmsOnvifActors`, остаточные ограничения перечислены в конце плана; the 47d review and remediation plan closed on 2027-01-01, [`47d-review-and-remediation.md`](archive/47d-review-and-remediation.md) — ревью и исправления 47d перед 47g (карточки 01–12): штатная доставка среза, защита архива, перенос и удаление; живая приёмка Site + A/B на изолированном Compose, разрыв link и холодный старт, смена профиля/тома, отключение камеры, потеря сигнала и ack, перенос/отмена/purge, горячая копия с непустым хвостом и offline restore с read_only-допуском; исправлены три дефекта провижининга `ta_install` (том `media_storage` у vmscfg, `DAPR_MAP_APP_ID` до 47e, `disableWAL` SQLite resolver), финальное удаление устройства после purge остаётся за 47f; the Node config working copy plan closed on 2026-12-31, [`47d-node-config-working-copy.md`](archive/47d-node-config-working-copy.md) — версионированный срез Site → Node, применение и постоянная запись на Node, перенос камеры и локальный бэкап/восстановление, живые проверки на Compose-стенде, исправления `IntegrationRegistry`/`CameraMoveService`/`video_srv`, миграции сведены в `0000_init.sql`; the 47abc review and remediation plan closed on 2026-12-30, [`47abc-review-and-remediation.md`](archive/47abc-review-and-remediation.md) — ревью и приёмка 47a/b/c перед 47d: Linux/Compose-сценарии §7 и Linux-добор закрыты (рабочий комплект Site, GUI-цикл копии/восстановления, файлы и ссылки карты, холодный старт, связь через отрендеренный Compose, аудит двух установок, копия legacy-дерева), исправлены дефекты `ta_vms`/`ta_install`; Windows-сценарии отложены оператором (не проверены и не засчитаны), автономный Kubernetes-режим не реализован, строгое сравнение метрик legacy не получено; the clip cleanup without camera policy plan closed on 2026-12-27, [`49-clip-cleanup-without-camera-policy.md`](archive/49-clip-cleanup-without-camera-policy.md) — очистка неудерживаемых клипов удалённой камеры по локальному снимку политики потоков в `camera_policy_snapshots` и неизменяемые окна retention-событий; the autonomous-node local filesystem DB plan closed on 2026-12-25, [`48-autonomous-node-local-fs-db.md`](archive/48-autonomous-node-local-fs-db.md) — `ta_fs` становится узловой БД (`POSTGRES_FS_*`, локальный PostgreSQL узла, веерные запросы `web_srv`, снятие скоупинга общей БД); ручные проверки Linux- и Windows-узла (критерии 4–6) — в [`50-plan48-node-manual-checks.md`](50-plan48-node-manual-checks.md); the autonomous-node dependency inventory plan closed on 2026-12-24,
[`autonomous-node-dependency-inventory.md`](archive/autonomous-node-dependency-inventory.md) —
этап 1 плана [`47-autonomous-nodes.md`](47-autonomous-nodes.md): карта
зависимостей контура записи (`VmsOnvif` → `video_srv` → `VmsFs` → диск) от Core — конфигурация,
расписания, alarm override, RabbitMQ, PostgreSQL `ta_fs`/`ta_state`, Sentry/placement, — что из
этого нужно для границы автономности и что должно быть у узла; the analytics worker protocol
plan closed on 2026-12-23,
[`analytics-worker-protocol.md`](archive/analytics-worker-protocol.md) — этап 5 плана
[`15-distributed-analytics.md`](archive/15-distributed-analytics.md): протокол
воркера (`embedding` только при `embedding_is_fresh`, кропы только у кадров-кандидатов,
`event_interval_sec`/`event_candidate`/`embedding_slot`, кэш последнего свежего вектора в
`VmsAnalytics`); the per-node analytics plan closed on 2026-12-23,
[`analytics-pg-per-node.md`](archive/analytics-pg-per-node.md) — этап 4 плана
[`15-distributed-analytics.md`](archive/15-distributed-analytics.md): аналитика на узел
(`VmsAnalytics`, `OWN_SERVER_ID`, узловые app id и воркеры, фильтр `container_ids`, маршрутизация
VmsOnvif/PTZ/web_srv, веер живых потоков, владение строками и кропами); the analytics detection grouping and idempotent save plan closed on 2026-12-23,
[`analytics-pg-idempotency.md`](archive/analytics-pg-idempotency.md) — этап 3 плана
[`15-distributed-analytics.md`](archive/15-distributed-analytics.md): `ObjectSessionService`
в PostgreSQL и идемпотентность всей операции сохранения детекции (ключ доставки, журнал этапов,
кроп через `.tmp`+rename, идемпотентный `RetainEvent`, очистка, проверка на двух независимых
базах); the analytics pgvector archive search plan closed on 2026-12-23,
[`analytics-pg-search.md`](archive/analytics-pg-search.md) — этап 2 плана
[`15-distributed-analytics.md`](archive/15-distributed-analytics.md): поиск по архиву
аналитики через pgvector (HNSW-индексы по модели/размерности, SQL-поиск с фильтрами по времени
и камерам, диверсификация по камерам, бюджет поиска и замер на 1 000 000 векторов); the analytics
PostgreSQL identity plan closed on 2026-12-23,
[`analytics-pg-identity.md`](archive/analytics-pg-identity.md) — этап 1 плана
[`15-distributed-analytics.md`](archive/15-distributed-analytics.md): идентичность
объектов аналитики в PostgreSQL (pgvector, `object_merges`, внешний `uid` детекции,
`PostgresObjectIdentityResolver`); the device trash and history retention plan closed on 2026-12-22,
[`37-device-history-retention.md`](archive/37-device-history-retention.md) — корзина устройств и
окончательное удаление истории (статусы `active`/`trashed`/`deleting`, восстановление, барьер
записи истории и `device_history_tombstone`, батчевая очистка VmsMap и аналитики, исправленный
`CropJanitor`); the reserved-bytes clip eviction plan closed on 2026-12-22,
[`40-reserved-bytes-clip-eviction.md`](archive/40-reserved-bytes-clip-eviction.md) — удаление самых старых клипов стораджа при нехватке свободного места по `reserved_bytes` (клипы, их индекс и sidecar-файлы; отдельный клинер в `VmsFs`); the Windows hardware encoders plan closed on 2026-12-21,
[`10-windows-hardware-encoders.md`](archive/10-windows-hardware-encoders.md) — аппаратное
кодирование на Windows без NVIDIA: бэкенд Media Foundation (`h264_mf` с `hw_encoding=1`), порядок
и `is_hardware` в `video_srv`, тесты HEVC → H.264, стенды на 192.168.1.100 и 192.168.1.82,
исправления для legacy Intel MFT (время жизни кадра и D3D11-fence); the Windows service boot race plan closed on 2026-12-21,
[`39-windows-service-boot-race.md`](archive/39-windows-service-boot-race.md) — Windows: службы ядра
стартуют раньше сети (RabbitMQ не биндится на ещё не выданный DHCP-адрес и остаётся остановленным;
PostgreSQL ядра при том же отсутствии адреса остаётся на loopback): восстановление RabbitMQ
действиями SCM и прослушивание всех интерфейсов PostgreSQL на ядре; the virtual radar Profile M plan closed on 2026-12-19,
[`38-onvifsim-virtual-radar-profile-m.md`](archive/38-onvifsim-virtual-radar-profile-m.md) —
соответствие Profile M виртуального ONVIF-радара в OnvifSim: scope и discovery, SystemReboot,
Add/RemoveConfiguration, модули аналитики, события профиля/конфигурации, RTSP over HTTP/HTTPS; the
virtual radar aircraft plan closed on 2026-12-19,
[`37-onvifsim-virtual-radar-aircraft.md`](archive/37-onvifsim-virtual-radar-aircraft.md) — БПЛА
самолётного типа и квадрокоптер в виртуальном радаре OnvifSim: 3D-маршрут с абсолютной высотой,
движение, ground truth и метаданные, рендер, детектор камер, камеры на борту и редактор; the
virtual radar plan closed on 2026-12-19,
[`30-onvifsim-virtual-radar.md`](archive/30-onvifsim-virtual-radar.md) — виртуальный ONVIF-радар
в соседнем репозитории OnvifSim: отдельное устройство с метаданными в форме Profile M, синтетическое
2D-видео с metadata-треком (D), модель, ground truth, ONVIF-устройство, поток, редактор,
документация и живой стенд (M0–M6; M7 — БПЛА — закрыт отдельным планом); the UI
terminology and i18n dictionary plan closed on 2026-12-18,
[`36-ui-terminology.md`](archive/36-ui-terminology.md) — English UI glossary and term fixes,
dead-key cleanup, and the locale parity test; the camera config and runtime events plan closed on
2026-12-18, [`35-camera-config-event-consumers.md`](archive/35-camera-config-event-consumers.md) — unified
`device-config-changed` and `camera-runtime-changed` events, addressed reloads in `video_srv`, and
the replica-safe `VmsUtils` cache; the realm users plan closed on 2026-12-17; the ONVIF device
contract plan closed on 2026-12-15; the integration instances plan closed on 2026-12-13; the
device integration platform (D0–D6) closed on 2026-12-12. All the plans and their milestone plans
are in [archive/](archive/).
