# Plans

An open plan is written here, in Russian. A finished plan moves to [archive/](archive/) — history, not
a task.

Open plans: none.

Closed plans: the autonomous-node dependency inventory plan closed on 2026-12-24,
[`autonomous-node-dependency-inventory.md`](archive/autonomous-node-dependency-inventory.md) —
этап 1 плана [`47-autonomous-nodes.md`](../future_plans/47-autonomous-nodes.md): карта
зависимостей контура записи (`VmsOnvif` → `video_srv` → `VmsFs` → диск) от Core — конфигурация,
расписания, alarm override, RabbitMQ, PostgreSQL `ta_fs`/`ta_state`, Sentry/placement, — что из
этого нужно для границы автономности и что должно быть у узла; the analytics worker protocol
plan closed on 2026-12-23,
[`analytics-worker-protocol.md`](archive/analytics-worker-protocol.md) — этап 5 плана
[`15-distributed-analytics.md`](../future_plans/legacy/15-distributed-analytics.md): протокол
воркера (`embedding` только при `embedding_is_fresh`, кропы только у кадров-кандидатов,
`event_interval_sec`/`event_candidate`/`embedding_slot`, кэш последнего свежего вектора в
`VmsAnalytics`); the per-node analytics plan closed on 2026-12-23,
[`analytics-pg-per-node.md`](archive/analytics-pg-per-node.md) — этап 4 плана
[`15-distributed-analytics.md`](../future_plans/legacy/15-distributed-analytics.md): аналитика на узел
(`VmsAnalytics`, `OWN_SERVER_ID`, узловые app id и воркеры, фильтр `container_ids`, маршрутизация
VmsOnvif/PTZ/web_srv, веер живых потоков, владение строками и кропами); the analytics detection grouping and idempotent save plan closed on 2026-12-23,
[`analytics-pg-idempotency.md`](archive/analytics-pg-idempotency.md) — этап 3 плана
[`15-distributed-analytics.md`](../future_plans/legacy/15-distributed-analytics.md): `ObjectSessionService`
в PostgreSQL и идемпотентность всей операции сохранения детекции (ключ доставки, журнал этапов,
кроп через `.tmp`+rename, идемпотентный `RetainEvent`, очистка, проверка на двух независимых
базах); the analytics pgvector archive search plan closed on 2026-12-23,
[`analytics-pg-search.md`](archive/analytics-pg-search.md) — этап 2 плана
[`15-distributed-analytics.md`](../future_plans/legacy/15-distributed-analytics.md): поиск по архиву
аналитики через pgvector (HNSW-индексы по модели/размерности, SQL-поиск с фильтрами по времени
и камерам, диверсификация по камерам, бюджет поиска и замер на 1 000 000 векторов); the analytics
PostgreSQL identity plan closed on 2026-12-23,
[`analytics-pg-identity.md`](archive/analytics-pg-identity.md) — этап 1 плана
[`15-distributed-analytics.md`](../future_plans/legacy/15-distributed-analytics.md): идентичность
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
