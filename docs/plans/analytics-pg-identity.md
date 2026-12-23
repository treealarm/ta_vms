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

**Контракт (`proto/vms_analytics.proto`).** Поля с `int64 id` удаляются (без `reserved`), вместо
них вводятся строковые UUID:
- `Detection`: новое поле `string uid = 12;` (вместо `int64 id = 2`);
- `GetDetectionCropRequest`: `string detection_uid = 2;` (вместо `int64 id = 1`);
- `DetectionIdProbe`: `string detection_uid = 2;` (вместо `int64 detection_id = 1`).

`AnalyticsServiceImpl` ищет строку по `uid`, `ToProto` отдаёт `uid`; `web_srv`
(`AnalyticsDetectionsController`, DTO `AnalyticsDetectionDto`, `DetectionIdProbeDto`, клиент
`ForensicSearchTab`/`dtos.tsx`) переключается на строковый `uid`/`detectionId`. Маршрут
`GET /api/analytics/detections/{uid}/crop` валидирует UUID и отвечает `404` так же, как раньше
на неизвестный id. Внутреннее событие `analytics-event` в VmsMap продолжает нести локальный
`detection_id` (`AnalyticsEventPublisher.Message.DetectionId`) — это внутренняя дедупликация, не
внешний контракт.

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
`bytea` в `real[]` по битам IEEE-754 и строит `vector`), затем проверяются `dim`,
`vector_dims` и единичная норма (старые векторы нормализованы), после чего старая колонка
удаляется и `embedding_vec` переименовывается в `embedding`. Контроль косинуса до/после —
отдельным Postgres-тестом: база поднимается на `0000_init.sql`, тест вставляет контрольные
строки в сторе `bytea`, запоминает косинусы через `EmbeddingCodec`, применяет `0001` и сверяет
косинусы прочитанных `vector` с прежними (допуск порядка `1e-6`, включая строки с `model IS NULL`).

### `object_merges` — слияния идентичностей

```sql
CREATE TABLE object_merges (
  alias     text COLLATE "C" NOT NULL PRIMARY KEY,
  canonical text COLLATE "C" NOT NULL,
  CONSTRAINT object_merges_alias_above_canonical CHECK (alias > canonical)
);
```

Только два столбца — без `reason`/`created_at`/`source`, пока на них не опирается код.

Семантика:

- Строка `alias → canonical` — одно слияние корней. Канонический id компоненты —
  **лексикографически минимальный** id (сравнение `COLLATE "C"` в SQL и
  `StringComparer.Ordinal` в C#; id — ASCII `obj-…`). Инвариант: корень компоненты — её минимум.
- `alias > canonical` означает, что по любой цепочке алиасов id строго убывает, поэтому **цикл
  невозможен по построению**, и `alias = canonical` запрещён тем же CHECK.
- Повторная доставка того же слияния — no-op (оба id уже в одной компоненте) либо
  `ON CONFLICT (alias) DO NOTHING`; результат идемпотентен.
- Порядок применения слияний не важен: для одного и того же набора пар любая база приходит к
  одному каноническому id — минимуму компоненты.
- История `detections` не переписывается: `object_id` в строке — ярлык. Все чтения, которым
  нужен канонический id, разрешают цепочку (рекурсивный запрос, глубина ограничена).
- Ошибочное слияние отменяется удалением строки-алиаса: исходные id остаются на строках
  детекций.

**Транзакционный алгоритм `Merge(left, right)`:**

```
BEGIN;
SELECT pg_advisory_xact_lock(7743512882);        -- одна база; сериализует слияния
ra := canonical(left);  rb := canonical(right);   -- рекурсивно по alias → canonical
IF ra = rb THEN COMMIT; RETURN ra; END IF;
canonical := LEAST(ra, rb);  alias := GREATEST(ra, rb);
INSERT INTO object_merges(alias, canonical) VALUES (alias, canonical)
  ON CONFLICT (alias) DO NOTHING;                 -- при конфликте перечитать корни
COMMIT;
RETURN canonical;
```

`ra`/`rb` — корни (у них нет строки с `alias = корень`), поэтому `alias` новый; замок нужен
только для сериализации слияний в одной общей базе. Между узлами блокировок нет: будущая
синхронизация доставляет операции слияния, каждая сторона применяет их тем же алгоритмом и
сходится к минимуму компоненты.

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

где `$vec` — нормализованный вектор (текст `[f1,f2,…]` с приведением `::vector`), окно
`detected_at ± ANALYTICS_REID_GALLERY_WINDOW_SECONDS` (симметричное: порядок обработки не обязан
совпадать с порядком времени, соседние кадры разных воркеров могут иметь близкие метки), порог —
`ANALYTICS_REID_MATCH_MIN_SCORE`. Если `score >= порога`, берётся `object_id` кандидата и
разрешается через `object_merges` до канонического.

Политика видов сохраняется: межкамерный матчинг по embedding — только `PERSON`; `vehicle`,
`license_plate` и остальные получают идентичность в пределах трека (новый `object_id` на трек,
локальная таблица). Для `PERSON` без вектора (или с невалидным/нулевым) — тоже трековая
идентичность.

Шаги:

1. Обновить/почистить локальную таблицу; взять запись трека.
2. **Трек уже известен и не провизорный:**
   - `embeddingIsFresh == false` → вернуть его `object_id` без запроса в БД (идентичность трека
     установлена).
   - `embeddingIsFresh == true` → один запрос ближайшего кандидата, **исключая кандидатов,
     разрешающихся в собственный id** (рекурсивный CTE по алиасам). Если найден кандидат выше
     порога с другим каноническим id — слить `(свой id, канонический кандидата)` через
     `MergeAsync` (корень = минимум) и вернуть новый канонический id. Это же лечит дубликаты,
     возникшие при одновременном назначении на двух воркерах/процессах или после деградации.
3. **Трек провизорный** (см. ниже): на свежем векторе повторить поиск, исключая собственный
   провизорный id; при совпадении — слить провизорный с найденным каноническим, вернуть
   канонический и снять признак; при отсутствии совпадения оставить провизорный id; ошибка БД —
   оставить провизорный. На несвежем векторе — вернуть провизорный без запроса.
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

Поиск и слияние выполняются в одной транзакции (снимок согласован; `MergeAsync` берёт свой
advisory lock на время слияния). `Resolve` не бросает наружу ошибки re-id: при ошибке БД/таймауте
детекция получает провизорный id и сохраняется, а не теряется.

### Деградация: провизорный id

Если поиск кандидата/слияние не удалось (ошибка БД, таймаут, отмена по внутреннему таймауту при
живом внешнем `CancellationToken`), `ResolveAsync` логирует предупреждение и возвращает
провизорный `obj-…`, помечая запись трека как провизорную. Детекция сохраняется с этим ярлыком
(и своим вектором); при следующем свежем векторе того же трека провизорный id сливается с
найденным каноническим. Если трек закончился раньше — провизорный id остаётся валидным id
объекта, а дубликат сводится при следующем появлении того же вектора/репарации.

## pgvector в развёртывании

- **dev (`docker-compose.yml`)**: сервис `postgres` сейчас `postgis/postgis:latest`, а расширению
  `vector` нужен пакет pgvector. В dev-стеке `postgres` переводится на небольшой локальный образ
  на базе `postgis/postgis:latest` с установленным `postgresql-${PG_MAJOR}-pgvector` (PostGIS и
  pgvector в одном сервере); `db-init` можно оставить на `postgis/postgis:latest` — он только
  создаёт базы. `CREATE EXTENSION vector` делает миграция `VmsAnalyticsSingleton`.
- **`../ta_install`** (не в этой ветке, описать и сделать отдельно): в `docker-compose.yml` и
  `docker-compose.distributed.yml` сервис `postgres` тоже переходит на образ с PostGIS+pgvector
  (предпочтительно `treealarm/postgres`, собираемый и публикуемый скриптами `ta_install` как
  остальные образы продукта; либо тот же Dockerfile в составе установки). `db-init` создаёт базы
  как раньше.
- **Windows (`../ta_install/windows/versions.json`)**: добавить закреплённый компонент `pgvector`
  для PostgreSQL 18 x64 (URL + sha256 + лицензия, как у `postgis`): `vector.dll` кладётся в
  `pgsql\lib`, `vector.control` и `vector--*.sql` — в `pgsql\share\extension`;
  `windows/scripts/Build-Stage.ps1` копирует их рядом с PostGIS и добавляет лицензию в
  `THIRD-PARTY-NOTICES.txt`. Без этого `CREATE EXTENSION vector` на Windows-установке не
  выполнится.

## Тесты

- **Postgres-тесты** (`VMS_ANALYTICS_TEST_DSN`, атрибут `PostgresFact` по образцу `VmsFs`) — на
  настоящем PostgreSQL с pgvector:
  - два экземпляра резолвера (два контекста/процесса) на одну базу назначают один объект — один
    `object_id`, либо при одновременной гонке два id, которые слияние сводит к одному
    каноническому;
  - повторная доставка слияния (и в обратном порядке) идемпотентна, число строк не растёт;
  - циклы невозможны: `CHECK (alias > canonical)` отвергает самоссылку/обратную пару, цепочка
    всегда убывает, порядок применения слияний даёт тот же канонический id; удаление алиаса
    разделяет компоненты;
  - рестарт (новый экземпляр резолвера с пустой локальной таблицей) сохраняет идентичность по
    сохранённым векторам и слияниям;
  - кандидаты с другим `kind`, `model` или `dim`, а также вне временного окна не матчатся;
  - поиск по вектору с фильтрами по времени и камерам (`SearchSimilarDetections`) продолжает
    работать на `vector`-колонке;
  - миграция `bytea → vector`: косинус контрольных строк до и после совпадает.
- **Обычные unit-тесты**: локальный кэш `Peek` (TTL, без БД), деградация резолвера при ошибке
  хранилища (через интерфейс хранилища: провизорный id, затем слияние при восстановлении).
- Существующие тесты поиска/чистки переводятся на `vector`/`uid`; InMemory-тесты сохраняются там,
  где SQL pgvector не нужен.

## Чек-лист этапа 1

- [ ] Дизайн показан оператору и согласован
- [ ] `0001_identity.sql`: `vector`, `detections.uid`, `detection_embeddings`, `object_merges`,
      миграция `bytea → vector`, удаление `detections_object_num_seq`
- [ ] `vms_analytics.proto`, `AnalyticsServiceImpl`, `web_srv`, клиент — на `uid`
- [ ] `PostgresObjectIdentityResolver` вместо `EphemeralReidGallery`: асинхронный `Resolve`,
      `Peek` без БД, провизорный id, слияние при свежем векторе
- [ ] pgvector в dev `docker-compose.yml`; описание `../ta_install` и Windows
- [ ] Тесты этапа 1 зелёные (Postgres + unit), существующие тесты обновлены
- [ ] Этапы 2–5 плана 15 не затронуты
