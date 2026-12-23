# Идентичность объектов аналитики в PostgreSQL (этап 1)

**Начат 2026-12-23.** Ветка `analytics-pg-identity` от `master`. Это этап 1 плана
[`docs/future_plans/15-distributed-analytics.md`](../future_plans/15-distributed-analytics.md);
этапы 2–5 (HNSW-поиск, `ObjectSessionService` в базе и идемпотентность операции, аналитика на
узел, протокол воркера) остаются в плане 15 и в эту ветку не входят.

Цель этапа: убрать живую идентичность из памяти процесса — `object_id` назначается и сливается в
PostgreSQL, векторы хранятся как `pgvector`, внешний id детекции не зависит от локального
`bigserial`. Один экземпляр `VmsAnalyticsSingleton` остаётся один, но модель данных уже узловая:
без общей последовательности, без предположения, что все узлы пишут в одну базу.

## Схема БД — `Grpc/migrations/0001_identity.sql`

Базовая схема `0000_init.sql` заморожена (после v0.1.x изменения идут отдельными файлами, как в
`VmsCfg`/`VmsMap`), поэтому всё новое — в `0001_identity.sql`. Обратная совместимость не нужна:
старые колонки/последовательность удаляются, схема остаётся в одном виде.

### Расширение

```sql
CREATE EXTENSION IF NOT EXISTS vector;
```

### `detections` — внешний идентификатор

```sql
ALTER TABLE detections
  ADD COLUMN uid uuid NOT NULL DEFAULT gen_random_uuid();
CREATE UNIQUE INDEX idx_detections_uid ON detections (uid);
```

- `id bigint` остаётся локальным первичным ключом: на него ссылаются
  `detection_embeddings.detection_id`, чистка и пагинация. Наружу он больше не выходит.
- `uid` — внешний идентификатор детекции. Его генерирует пишущий экземпляр (UUID), поэтому две
  базы узлов не выдают одинаковые значения; время и принадлежность узлу в него не зашиты.
  Существующие строки при миграции получают случайные UUID (история сохраняется, ссылки в UI
  после переключения — по `uid`).
- `detections_object_num_seq` больше не нужна: `object_id` теперь генерирует экземпляр, а не
  общая последовательность. В миграции `DROP SEQUENCE detections_object_num_seq;`.

**Контракт (`proto/vms_analytics.proto`).** Поля с `int64 id` удаляются, вместо них вводятся
строковые UUID с **новыми номерами полей** (старые номера не переиспользуются; `reserved` не
ставится — правило CLAUDE.md, «Protobuf — no `reserved` fields»):
- `Detection`: новое поле `string uid = 12;` (вместо удалённого `int64 id = 2`);
- `GetDetectionCropRequest`: `string detection_uid = 2;` (вместо удалённого `int64 id = 1`);
- `DetectionIdProbe`: `string detection_uid = 2;` (вместо удалённого `int64 detection_id = 1`).

`AnalyticsServiceImpl` ищет строку по `uid`, `ToProto` отдаёт `uid`; `web_srv`
(`AnalyticsDetectionsController`, DTO `AnalyticsDetectionDto`, `DetectionIdProbeDto`, клиент
`ForensicSearchTab`, `EventDetailsPanel`/`dtos.tsx`) переключается на строковый `uid`. Маршрут
`GET /api/analytics/detections/{uid}/crop` валидирует UUID и отвечает `404` так же, как раньше
на неизвестный id.

**Событие `analytics-event` в VmsMap — тоже по `uid`.** `AnalyticsEventPublisher.Message` несёт
`detection_uid` (строковый UUID) вместо локального `long detection_id`; VmsMap
(`AnalyticsEventSubscriber`, `EventIds.ForAnalytics`, `VmsMap.Tests/AnalyticsEventTests`) строит
id журнала из `uid` и пишет в свойство `detection_uid` (в UI — тот же проп для перехода к
поиску по детекции). Локальный `detection_id` остаётся только внутри `ta_analytics` (PK/FK) и в
событие не попадает — при нескольких узлах `bigint` разных баз совпадают.

### `detection_embeddings` — `bytea` → `vector`

```sql
CREATE TABLE detection_embeddings (
  detection_id bigint   PRIMARY KEY REFERENCES detections(id) ON DELETE CASCADE,
  kind         text     NOT NULL,
  dim          integer  NOT NULL,
  embedding    vector   NOT NULL,
  model        text     NOT NULL DEFAULT ''
);
```

- `embedding` — `pgvector` без фиксированной размерности (`dim` хранит размерность и проверяется
  `CHECK (vector_dims(embedding) = dim)`). Индексы HNSW на фиксированную размерность появятся в
  этапе 2 (частичные/по модели и размерности); этап 1 создаёт обычный индекс пространства:
  `CREATE INDEX idx_detection_embeddings_space ON detection_embeddings (kind, model, dim);`
  (старые `idx_detection_embeddings_kind` и `idx_detection_embeddings_kind_model` заменяются им).
- `model` больше не `NULL`: пустая строка означает «неименованная модель» (OSNet до именования и
  воркер без `embedding_model` — то же пространство, что и раньше у `NULL`). Поэтому сравнение
  кандидатов — обычное равенство `kind = ... AND model = ... AND dim = ...`, без `IS NOT NULL`.
  Миграция: `UPDATE detection_embeddings SET model = '' WHERE model IS NULL;`.
- `kind` остаётся в строке: кандидаты ищутся только среди того же вида объекта.

**Миграция данных `bytea → vector`** в том же файле: добавляется временная колонка
`embedding_vec vector`, строки конвертируются SQL-функцией (декодирует little-endian float32 из
`bytea` в `real[]` по битам IEEE-754 и строит `vector`), затем проверяются количество строк
(до/после равно, ни одна запись не потеряна), `dim`, `vector_dims`, единичная норма (старые
векторы нормализованы), после чего старая колонка удаляется и `embedding_vec` переименовывается
в `embedding`. Контроль косинуса до/после — отдельным Postgres-тестом: база поднимается на
`0000_init.sql`, тест вставляет контрольные строки в старом формате `bytea`, запоминает косинусы
через `EmbeddingCodec`, применяет `0001` и сверяет косинусы прочитанных `vector` с прежними
(допуск порядка `1e-6`); отдельно проверяются число строк и перенос строк с `model IS NULL` в
`model = ''`.

### `object_merges` — исходные операции слияния

Таблица хранит **сами операции слияния как неориентированные рёбра**, а не свёрнутые
алиасы — иначе отмена одного ошибочного слияния не отделит две компоненты, связанные только
через него (например, `A—B`, затем `B—C`: удаление `A—B` должно оставить `B—C` и отдельный
`A`, что невозможно, если в таблице лежит уже свёрнутое `C→A`).

```sql
CREATE TABLE object_merges (
  left_id  text COLLATE "C" NOT NULL,
  right_id text COLLATE "C" NOT NULL,
  PRIMARY KEY (left_id, right_id),
  CONSTRAINT object_merges_distinct_ordered CHECK (left_id < right_id)
);
CREATE INDEX idx_object_merges_right ON object_merges (right_id);
```

Только столбцы id — без `reason`/`created_at`/`source`, пока на них не опирается код.

Семантика:

- Канонический id объекта — **лексикографически минимальный** id его связной компоненты
  (`COLLATE "C"` в SQL и `StringComparer.Ordinal` в C#; id — ASCII `obj-…`). Все чтения
  разрешают компоненту до минимума рекурсивным запросом по обеим сторонам рёбер:
  ```sql
  WITH RECURSIVE component(id) AS (
    SELECT $object_id
    UNION
    SELECT m.right_id FROM object_merges m JOIN component c ON m.left_id = c.id
    UNION
    SELECT m.left_id  FROM object_merges m JOIN component c ON m.right_id = c.id
  )
  SELECT min(id) FROM component;
  ```
  `UNION` (а не `UNION ALL`) отсекает повторный обход, поэтому обход конечен; самосоединение и
  «направленный цикл» запрещены `CHECK (left_id < right_id)`.
- Операция `Merge(a, b)` — нормализованная пара `(left, right) = (min(a,b), max(a,b))`,
  вставка с `ON CONFLICT (left_id, right_id) DO NOTHING`. Повторная доставка той же пары —
  no-op, результат идемпотентен. Порядок применения пар не важен: одинаковый набор рёбер даёт
  один и тот же минимум компоненты на любой базе.
- История `detections` не переписывается: `object_id` в строке — ярлык; новые записи получают
  канонический id, старые разрешаются при чтении.
- **Отмена ошибочного слияния** — удаление конкретного ребра
  (`DELETE FROM object_merges WHERE left_id = ... AND right_id = ...`). Компонента при
  необходимости распадается на две; остальные исходные операции сохраняются. Для тестов/будущего
  администрирования у хранилища есть метод `UnmergeAsync(left, right)`.

**Транзакционный алгоритм `Merge(left, right)`:**

```
BEGIN;
SELECT pg_advisory_xact_lock(7743512882);   -- одна база; сериализует слияния
IF left = right THEN COMMIT; RETURN canonical(left); END IF;
l := LEAST(left, right); r := GREATEST(left, right);
INSERT INTO object_merges(left_id, right_id) VALUES (l, r)
  ON CONFLICT (left_id, right_id) DO NOTHING;
COMMIT;
RETURN canonical(left);                      -- рекурсивно: минимум компоненты
```

Замок нужен только для сериализации слияний в одной общей базе (и согласованного ответа
`canonical`); между узлами блокировок нет — будущая синхронизация доставляет исходные пары,
каждая сторона применяет их тем же `Merge` и сходится к минимуму компоненты.

## `IObjectIdentityResolver` на PostgreSQL

`EphemeralReidGallery` заменяется реализацией на базе данных; `Peek` остаётся без обращения к
БД, но локальная таблица сохраняется.

```csharp
public interface IObjectIdentityResolver
{
  Task<string> ResolveAsync(
    DetectionKind kind, IReadOnlyList<float> embedding, string? embeddingModel,
    bool embeddingIsFresh, string cameraId, long trackId, DateTime detectedAtUtc,
    string? recognizedText, CancellationToken ct = default);

  string? Peek(string cameraId, long trackId);

  Task<string> MergeAsync(string leftObjectId, string rightObjectId, CancellationToken ct = default);
}
```

`detectedAt` передаётся в `ResolveAsync`: временное окно отсчитывается от времени детекции, а не
от часов процесса (так требует горизонт автономных узлов).

### Локальная таблица `(camera, track) → object_id`

- `ConcurrentDictionary`/lock с записью `{ ObjectId, Provisional, LastSeen }`; TTL —
  `ANALYTICS_REID_GALLERY_WINDOW_SECONDS`, предел размера — как раньше (2000 записей), старые
  вытесняются. `Peek` смотрит только в неё и не ходит в базу; после рестарта таблица пуста —
  идентичность восстанавливается из БД при первом `Resolve`/матчинге.
- `ResolveAsync` вызывается только на прошедших дебаунс детекциях (как и сейчас — после
  `if (!persisted) return`), `Peek` — на каждый живой кадр для подписи бокса.

### Алгоритм `ResolveAsync`

Кандидат ищется только среди строк `detection_embeddings` с теми же `kind`, `model`, `dim`:

```sql
SELECT d.object_id,
       1 - (e.embedding <=> $vec) AS score
FROM detection_embeddings e
JOIN detections d ON d.id = e.detection_id
WHERE e.kind = $kind AND e.model = $model AND e.dim = $dim
  AND d.detected_at BETWEEN $from AND $to
  AND d.object_id IS NOT NULL
ORDER BY e.embedding <=> $vec
LIMIT 1;
```

где `$vec` — нормализованный вектор, окно `detected_at ± ANALYTICS_REID_GALLERY_WINDOW_SECONDS`
(симметричное: порядок обработки не обязан совпадать с порядком времени, соседние кадры разных
воркеров могут иметь близкие метки), порог — `ANALYTICS_REID_MATCH_MIN_SCORE`. Если
`score >= порога`, берётся `object_id` кандидата и разрешается через `object_merges` до
канонического.

Текущая камера в кандидатах **не исключается**: `EphemeralReidGallery.BestMatch` не фильтровал
по камере, и план 15 говорит «видел ли этот объект кто-нибудь на любой камере» — повторный вход
того же человека в ту же камеру должен получить тот же `object_id`. Исключается только
собственный объект трека при повторе/репарации (ниже). Ложное слияние двух разных людей
исключается порогом сходства и одинаковым `kind/model/dim`, а не камерой.

Политика видов сохраняется: межкамерный матчинг по embedding — только `PERSON`; `vehicle`,
`license_plate` и остальные получают идентичность в пределах трека (новый `object_id` на трек,
локальная таблица). Для `PERSON` без вектора (или с невалидным/нулевым) — тоже трековая
идентичность.

Шаги:

1. Обновить/почистить локальную таблицу; взять запись трека.
2. **Трек уже известен и не провизорный:** на каждом `ResolveAsync` (это только дебаунс-детекции,
   не каждый кадр) разрешить канонический id записи через `object_merges`; если он изменился
   (другой экземпляр/процесс слил объекты) — обновить локальную запись и вернуть канонический.
   Это одна дешёвая разрешающая выборка; поиск ближайшего вектора делается только на
   `embeddingIsFresh == true`:
   - `embeddingIsFresh == false` → вернуть обновлённый канонический id;
   - `embeddingIsFresh == true` → один запрос ближайшего кандидата, **исключая кандидатов,
     входящих в собственную компоненту** (рекурсивный запрос по `object_merges`). Если найден
     кандидат выше порога с другим каноническим id — слить `(свой id, канонический кандидата)`
     через `MergeAsync` (канонический = минимум) и вернуть его. Это же лечит дубликаты,
     возникшие при одновременном назначении на двух воркерах/процессах или после деградации.
3. **Трек провизорный** (см. ниже): на свежем векторе повторить поиск, исключая собственную
   компоненту (провизорный id); при совпадении — слить провизорный с найденным каноническим,
   вернуть канонический и снять признак; при отсутствии совпадения оставить провизорный id;
   ошибка БД — оставить провизорный. На несвежем векторе — вернуть провизорный (с попыткой
   разрешить его компоненту, если он уже был слит).
4. **Трек новый:**
   - не `PERSON` или нет вектора → `NewObjectId()` локально, запись не провизорная;
   - `PERSON` с вектором → один запрос ближайшего кандидата в том же виде/модели/размерности и
     временном окне. Есть совпадение выше порога → канонический id кандидата; иначе
     `NewObjectId()`. Запись не провизорная.

`NewObjectId()` — `obj-{Guid.NewGuid():N}` (32 hex, ASCII): генерирует процесс, поэтому падение
базы не мешает выдать id; последовательность `detections_object_num_seq` не используется.
Корректность при гонке двух процессов: оба могут назначить новые id — таблица слияний сводит их
при следующем свежем векторе/явном слиянии; один id получается, когда второй процесс видит уже
сохранённую строку первого.

Поиск, разрешение компоненты и слияние выполняются в одной транзакции (снимок согласован;
`MergeAsync` берёт свой advisory lock на время слияния). `Resolve` не бросает наружу ошибки
re-id: при ошибке БД/таймауте детекция получает провизорный id и сохраняется, а не теряется.
При ошибке разрешения канонического id для уже известного трека возвращается последний
известный локальный id (возможно, алиас) — новые записи всё равно канонизируются при чтении, а
следующий `Resolve` повторит разрешение.

### Кэш и каноничность

- `Peek` остаётся без БД и возвращает то, что лежит в локальной таблице; после слияния,
  сделанного другим экземпляром, он может до следующего `Resolve` показать старый ярлык. Это
  допустимо: `Peek` — только подпись живого бокса, история и поиск разрешают компоненту от БД.
- Граница записи строгая: `ResolveAsync` возвращает канонический id (разрешает компоненту на
  каждом вызове), поэтому новые строки детекций и новые группы `event_id` (тот же возвращённый
  `object_id`) получают канонический id. Отдельного уведомления об изменении алиасов в этапе 1
  нет; при появлении нескольких экземпляров в этапе 4 достаточно pub/sub-сигнала или того же
  разрешения на `Resolve`.

### Деградация: провизорный id

Если поиск кандидата/слияние не удалось (ошибка БД, таймаут, отмена по внутреннему таймауту при
живом внешнем `CancellationToken`), `ResolveAsync` логирует предупреждение и возвращает
провизорный `obj-…`, помечая запись трека как провизорную. Детекция сохраняется с этим ярлыком
(и своим вектором); при следующем свежем векторе того же трека провизорный id сливается с
найденным каноническим. Если трек закончился раньше — провизорный id остаётся валидным id
объекта, а дубликат сводится при следующем появлении того же вектора/репарации.

### Npgsql и pgvector в C#

- В `VmsAnalyticsSingleton` добавляются пакеты `Pgvector` и `Pgvector.EntityFrameworkCore`;
  `NpgsqlDataSourceBuilder.UseVector()` и `UseNpgsql(..., o => o.UseVector())` включают тип
  `vector`. В EF-модели `DbDetectionEmbedding.Embedding` — `Pgvector.Vector`, `EmbeddingCodec`
  нормализует `float[]` и строит/разбирает `Vector`; SQL-параметр `<=>` передаётся как
  `Vector` (либо `::vector`, если версия пакета несовместима с Npgsql 10 — проверить сборкой и
  тестом на реальном PostgreSQL). InMemory-провайдер хранит `Vector` как обычное значение.
- `AnalyticsServiceImpl` этапа 1 читает `Vector` из проекции и считает косинусы по-прежнему в C#
  (SQL-поиск и HNSW — этап 2); существующие тесты поиска переводятся на `Vector`.

## pgvector в развёртывании

- **dev (`docker-compose.yml`)**: сервис `postgres` сейчас `postgis/postgis:latest`, а расширению
  `vector` нужен пакет pgvector. В dev-стеке `postgres` переводится на небольшой локальный образ
  на базе `postgis/postgis:latest` с установленным `postgresql-${PG_MAJOR}-pgvector` (PostGIS и
  pgvector в одном сервере, пакет под ту же major-версию PostgreSQL, что в образе); `db-init`
  можно оставить на `postgis/postgis:latest` — он только создаёт базы. `CREATE EXTENSION vector`
  делает миграция `VmsAnalyticsSingleton`. В `docker-compose.yml` тег `latest` у сторонних
  образов сохраняется по правилу CLAUDE.md («Docker image versions»).
- **`../ta_install`** (не в этой ветке, описать и сделать отдельно): в `docker-compose.yml` и
  `docker-compose.distributed.yml` сервис `postgres` тоже переходит на образ с PostGIS+pgvector
  (предпочтительно `treealarm/postgres`, собираемый и публикуемый скриптами `ta_install` как
  остальные образы продукта; версии PostgreSQL, PostGIS и pgvector фиксируются в его сборке).
  `db-init` создаёт базы как раньше.
- **Windows (`../ta_install/windows/versions.json`)**: добавить закреплённый компонент `pgvector`
  для PostgreSQL 18 x64 (URL + sha256 + лицензия, как у `postgis`, версия согласована с
  PostgreSQL 18): `vector.dll` кладётся в `pgsql\lib`, `vector.control` и `vector--*.sql` — в
  `pgsql\share\extension`; `windows/scripts/Build-Stage.ps1` копирует их рядом с PostGIS и
  добавляет лицензию в `THIRD-PARTY-NOTICES.txt`. Без этого `CREATE EXTENSION vector` на
  Windows-установке не выполнится.

## Тесты

- **Postgres-тесты** (`VMS_ANALYTICS_TEST_DSN`, атрибут `PostgresFact` по образцу `VmsFs`) — на
  настоящем PostgreSQL с pgvector:
  - два экземпляра резолвера (два контекста/процесса) на одну базу: последовательно — тот же
    `object_id`; гонка с синхронизированным стартом (оба изначально не нашли кандидата, оба
    создали локальные id) — следующие свежие векторы сливают id, все детекции разрешаются в
    один канонический id; два разных человека рядом не сливаются;
  - одна камера: повторный вход того же вектора в пределах окна находит тот же `object_id`
    (текущая камера не исключается); два разных человека — разные id;
  - повторная доставка слияния (та же и обратная пара) идемпотентна, число рёбер не растёт;
  - циклы/самослияние невозможны (`CHECK (left_id < right_id)`), порядок применения пар даёт тот
    же канонический id; отмена: рёбра `A—B`, `B—C`, удаление `A—B` оставляет `B—C` и отдельный
    `A`;
  - рестарт (новый экземпляр резолвера с пустой локальной таблицей) сохраняет идентичность по
    сохранённым векторам и компонентам слияний, включая цепочки/несколько рёбер и разрешение
    старых ярлыков; кэш после чужого слияния на следующем `Resolve` возвращает канонический id;
  - кандидаты с другим `kind`, `model` или `dim`, а также вне временного окна не матчатся;
  - поиск по вектору с фильтрами по времени и камерам (`SearchSimilarDetections`) продолжает
    работать на `vector`-колонке;
  - миграция `bytea → vector`: косинус контрольных строк до и после совпадает, число строк
    сохранено, строки с `model IS NULL` перенесены в `model = ''`;
  - VmsMap: событие `analytics-event` с `detection_uid` даёт тот же id журнала при повторной
    доставке и не зависит от локального `bigint`.
- **Обычные unit-тесты**: локальный кэш `Peek` (TTL, без БД), деградация резолвера при ошибке
  хранилища (через интерфейс хранилища: провизорный id, затем слияние при восстановлении).
- Существующие тесты поиска/чистки переводятся на `vector`/`uid`; InMemory-тесты сохраняются там,
  где SQL pgvector не нужен.
- **ONVIFSim / межкамерная приёмка:** текущий стенд отдаёт ONVIF-боксы из метаданных и не даёт
  body embeddings — сценарий «два человека через две камеры с записями» записан отдельно в
  [`docs/future_plans/46-intercam-reid-integration-test.md`](../future_plans/46-intercam-reid-integration-test.md)
  и запланирован после этапов 1–3; в автоматические тесты этапа 1 не входит.

## Чек-лист этапа 1

- [ ] Дизайн показан оператору и согласован
- [ ] `0001_identity.sql`: `vector`, `detections.uid`, `detection_embeddings`, `object_merges`
      (рёбра операций), миграция `bytea → vector` с проверкой строк, удаление
      `detections_object_num_seq`
- [ ] `Pgvector`/`UseVector()` и `EmbeddingCodec` на `Vector`
- [ ] `vms_analytics.proto`, `AnalyticsServiceImpl`, `web_srv`, клиент — на `uid`
- [ ] `analytics-event` и VmsMap (`AnalyticsEventSubscriber`, `EventIds`, тесты, UI-проп) — на
      `detection_uid`
- [ ] `PostgresObjectIdentityResolver` вместо `EphemeralReidGallery`: асинхронный `Resolve`,
      `Peek` без БД, провизорный id, разрешение канонического id на каждом `Resolve`, слияние при
      свежем векторе
- [ ] pgvector в dev `docker-compose.yml`; описание `../ta_install` и Windows
- [ ] Тесты этапа 1 зелёные (Postgres + unit), существующие тесты обновлены
- [ ] Этапы 2–5 плана 15 не затронуты
