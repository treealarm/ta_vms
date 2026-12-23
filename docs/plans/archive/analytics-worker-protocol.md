# Протокол воркера аналитики (этап 5)

**Начат 2026-12-23. Закрыт 2026-12-23.** Ветка `analytics-worker-protocol` от свежего `master`
(`ta_vms`) и от `main` (`video_a`), смержена в `master` (`ta_vms`) и `main` (`video_a`)
2026-12-23. Это этап 5 плана
[`docs/future_plans/legacy/15-distributed-analytics.md`](../../future_plans/legacy/15-distributed-analytics.md);
этапы 1–4 закрыты и лежат в
[`archive/analytics-pg-identity.md`](analytics-pg-identity.md),
[`archive/analytics-pg-search.md`](analytics-pg-search.md),
[`archive/analytics-pg-idempotency.md`](analytics-pg-idempotency.md) и
[`archive/analytics-pg-per-node.md`](analytics-pg-per-node.md).

Цель этапа — сократить поток `DetectionEvent` от `analytics-worker` к `VmsAnalytics`, не меняя
наблюдаемого поведения сохранения, идентичности, поиска и живых потоков:

- вектор `embedding` передаётся только на кадре, где он действительно пересчитан
  (`embedding_is_fresh`), а не копируется в каждом кадре живого трека;
- JPEG-кроп передаётся только для кадров, которые могут стать событием (первый кадр трека и
  затем не чаще интервала дебаунса аналитики), а не на каждом кадре лиц и номеров.

## Прогресс

- 2026-12-23: план согласован; `analytics.proto` в обеих копиях обновлён и побайтово совпадает;
  `video_a` реализован (`event_cadence` с тестом в CTest, `event_candidate`/`embedding_slot`,
  кропы только у кандидатов, вектор только при `embedding_is_fresh`, передача
  `event_interval_sec`); `VmsAnalytics` реализован (`AnalyticsDebounceSettings`,
  `TrackEmbeddingCache`, `DetectionEventAdmission`, `EffectiveEmbedding`, явный вектор в
  `DetectionSaveService`).
- На `main` в `video_a` не было коммита `83c6a13` (`watch_generation`, вторая половина этапа 4 —
  он лежал на ветке `device-trash-m1`), поэтому он перенесён в `analytics-worker-protocol`
  черри-пиком до правок этапа 5; без него копии proto не совпадали, а контракт этапа 5 опирается
  на `watch_generation`.
- Проверено локально: `VmsAnalytics.Tests` — 183/183 с `VMS_ANALYTICS_TEST_DSN` на
  `ta_analytics_test` (Postgres-сценарии этапов 1–4 включительно); `event_cadence_test` — 1/1;
  `analytics-worker` собирается. Сборка образа/CI `video_a`, ручная проверка потока и сценарий
  под нагрузкой ещё не выполнялись (остаются проверкой после merge, вне кода этапа).

## Проверено перед началом

- Канонический `video_a/proto/analytics.proto` и его вендоренная копия
  `ta_vms/dotnet/video/VmsAnalytics/proto/analytics.proto` сейчас различаются только строкой
  заголовка: в `video_a` остался старый путь `VmsAnalyticsSingleton`. Правка должна вернуть
  побайтовое равенство (заголовок про `VmsAnalytics` в обоих файлах).
- В `video_a/inference/pipeline.cpp` `maybe_embed_cached` считает вектор на START и раз в
  `ANALYTICS_REID_EMBED_INTERVAL_SEC`, но затем на каждом кадре кладёт в `final_detection`
  последний сохранённый вектор с `embedding_is_fresh = false`. Кропы: `FACE` и
  `LICENSE_PLATE` кодируются на каждом кадре, `PERSON`/`VEHICLE` — на каждом кадре при
  `attach_debug_crops`.
- Кэш `m_track_embed` в `video_a` ключуется `(kind, track_id, slot)`: у `PERSON`/`VEHICLE`
  `slot = 0`, у `FACE`/`LICENSE_PLATE` — квантованный `bbox_slot(bbox)`. Это намеренно:
  несколько лиц одного человека или несколько несвязанных номеров с `track_id = 0` не должны
  перезаписывать векторы друг друга.
- `VmsAnalytics` на каждом событии выше порога пишет вектор в `RecentLiveEmbeddingCache`, кормит
  живой оверлей, activity log и архивные metadata, а затем `DetectionDebouncer` с окном
  `ANALYTICS_DEBOUNCE_SECONDS` (10 с в dev/`../ta_install`) решает, сохранять ли детекцию.
  `DetectionSaveService.SaveAsync` берёт `evt.Embedding`/`evt.EmbeddingIsFresh` для
  `IObjectIdentityResolver.ResolveAsync` и для записи `detection_embeddings` при
  `store_embeddings`. Без вектора на несвежих кадрах это сломало бы межкамерный re-id и поиск,
  поэтому `VmsAnalytics` должен сам хранить последний свежий вектор трека — с тем же
  разделением по `embedding_slot`, иначе два лица или номера одного родительского трека
  получат вектор друг друга.
- Тот же `pipeline` используют офлайн-пути `video_a` (`FrameAnalysis.AnalyzeFile` и
  `--roi-file`); они не читают `crop_jpeg` и `embedding`, поэтому новые поля
  `pipeline_config` должны сохранять для них прежнее поведение по умолчанию.
- Ключ дебаунса аналитики — `(camera_id, track_id, kind)`, время — `detected_at` кадра.
  У лица/номера `track_id` — родительский трек (или 0 у несвязанного номера); лицо и человек с
  одним `track_id` независимы по `kind`. Расписание кадров-кандидатов в воркере должно
  повторять именно этот ключ, а не `bbox_slot` кэша эмбеддингов.
- В `DetectionEvent` заняты поля по `15` включительно; под новый `event_candidate` берётся `16`,
  под `embedding_slot` — `17`, следующий свободный — `18`. В `WatchRequest` заняты по `11`;
  следующий свободный — `12`. Правило «Protobuf — no `reserved` fields» действует.
- `detection_queue` воркера — drop-oldest на 500 элементов, без повторов и истории. Раньше
  потеря одного сообщения не мешала сохранить событие: кроп и очередной кадр того же трека
  приносили следующий шанс сразу же. После этапа 5 пропущенный кадр-кандидат не повторяется до
  следующего интервала `event_interval_sec` (а свежий вектор — до следующего пересчёта
  `ANALYTICS_REID_EMBED_INTERVAL_SEC`). При кратковременной задержке consumer'а теряется не
  больше кандидатов/векторов, попавших в окно задержки; при постоянно переполненной очереди
  кандидаты теряются так же систематически, как и остальные кадры, — это уже не справляется сам
  consumer, и уменьшение сообщений этапа 5 снижает давление на него. Сценарий проверки под
  нагрузкой — в разделе тестов.
- В `video_a` нет тестового каркаса; для чистой политики кадров-кандидатов достаточно
  небольшого C++ теста без внешних зависимостей (CMake target + `ctest`).

## Протокол `analytics.proto`

Обе копии (`video_a/proto/analytics.proto` и
`dotnet/video/VmsAnalytics/proto/analytics.proto`) правятся одним шагом; проверка — пустой
`diff` между ними. Заголовочный комментарий про путь вендоренной копии приводится к
`VmsAnalytics` в обеих.

### `WatchRequest`

Новое поле:

```proto
// Minimum spacing between event-candidate frames of one (kind, track_id) in this watch. The
// first frame of a track is always a candidate; afterwards a frame is one only when at least
// this many seconds have passed since the previous candidate. 0 disables throttling (every
// frame is a candidate) for callers that do not debounce. VmsAnalytics passes the same window
// it uses to guard persisted detections (ANALYTICS_DEBOUNCE_SECONDS).
uint32 event_interval_sec = 12;
```

- Поле задаёт ритм кадров, которые воркер помечает как возможные события и снабжает кропом;
  дебаунс сохранения остаётся у вызывающего (аналитика) и использует то же окно.
- `VmsAnalytics` всегда передаёт положительное значение из обязательной
  `ANALYTICS_DEBOUNCE_SECONDS`; `0` — явный режим «без прореживания» для офлайн-вызовов и
  тестов, а не молчаливый fallback.

### `DetectionEvent`

Новые поля:

```proto
// True on a frame the worker selected as a candidate for a persisted event: the first frame
// of each (kind, track_id) and then at most one per WatchRequest.event_interval_sec. The
// worker attaches crops only to candidate frames (see crop_jpeg); non-candidate frames still
// carry geometry for the live overlay and archive metadata, and an embedding when it is fresh.
bool event_candidate = 16;

// Worker's embedding-cache slot for this detection: 0 for PERSON/VEHICLE, and the quantized
// bbox slot for FACE/LICENSE_PLATE. Distinct faces on one person or unassociated plates share
// track_id, so this keeps their embeddings apart. The caller includes it in its last-fresh
// embedding cache key; it does not take part in event debouncing or persistence identity.
int64 embedding_slot = 17;
```

Комментарии существующих полей уточняются:

- `crop_jpeg` — «present only on event-candidate frames: always for FACE/LICENSE_PLATE, and for
  PERSON/VEHICLE only when `WatchRequest.attach_debug_crops` is set. Empty otherwise.»
- `embedding` — «present only on the frame where it was freshly recomputed
  (`embedding_is_fresh == true`); empty on carried-along frames. The caller keeps the last fresh
  vector per track, kind and `embedding_slot` for live probes and for events persisted on another
  frame.»
- `embedding_is_fresh` — «true only together with a non-empty `embedding` on the frame it was
  freshly recomputed; false/absent on all other frames.»
- `embedding_model` — «set whenever `embedding` is set; empty when the vector is empty.»
- `attach_debug_crops` в `WatchRequest` — DEBUG-кропы `PERSON`/`VEHICLE` прикладываются только к
  кадрам-кандидатам.

`vms_analytics.proto`, `vms_cfg.proto`, схемы БД, переменные окружения и `../ta_install` не
меняются. `ANALYTICS_DEBOUNCE_SECONDS` уже есть в `ta_vms` и `../ta_install`; его значение
теперь дополнительно уходит воркеру в `WatchRequest.event_interval_sec`.

## `video_a` (`analytics-worker`)

### Передача интервала

- `watch_params` получает `uint32_t event_interval_sec = 0;`; `analytics_service_impl::StartWatch`
  заполняет его из `request->event_interval_sec()` и логирует значение рядом с
  `watch_generation`/`min_confidence`.
- `watch_manager::start_watch` копирует значение в `pipeline_config.event_interval_sec`.
- В `pipeline_config` поле `uint32_t event_interval_sec = 0;` — значение по умолчанию сохраняет
  прежнее поведение офлайн-путей (`FrameAnalysis`, `--roi-file`): `0` означает «каждый кадр —
  кандидат», кропы кодируются как раньше. Эти два вызывающих не меняются.

### Кадры-кандидаты: `event_cadence`

Выделяется чистая политика без OpenVINO и gRPC (`inference/event_cadence.h/.cpp`, имена файлов
в нижнем регистре):

- состояние — `map<(detection_kind, int64_t track_id), system_clock::time_point>`; ключ именно
  `(kind, track_id)`, как у `DetectionDebouncer` в `VmsAnalytics`. Отдельный `bbox_slot` для
  лиц/номеров здесь не используется: два лица одного человека делят ключ, как и делят дебаунс
  в аналитике; несвязанные номера с `track_id = 0` тоже делят один ключ;
- `bool is_candidate(kind, track_id, captured_at)`:
  - `event_interval_sec == 0` — всегда `true`, состояние не ведётся;
  - ключа нет — `true`, время сохраняется;
  - иначе `true` только если `captured_at - last_candidate >= seconds(event_interval_sec)`;
    при `true` время обновляется, при `false` — нет (часы, ушедшие назад, кандидата не дают —
    так же ведёт себя `DetectionDebouncer` с отрицательной разницей);
- очистка: записи, не обновлявшиеся дольше `10 * event_interval_sec` (как
  `EvictAfterWindows` у `DetectionDebouncer`), удаляются не на каждом вызове (полный обход map в
  горячем цикле кадра не нужен), а раз в `256` вызовов `is_candidate` (счётчик внутри политики)
  либо сразу при превышении порога размера `1024` записей; после прохода счётчик сбрасывается;
- время берётся из `frame.captured_at` — того же значения, которое становится `detected_at` и
  по которому считает дебаунс аналитика.

В `pipeline::process_frame` для каждого извлекаемого обнаружения (`person`, `face`, `vehicle`,
`license_plate`) вызывается `m_cadence.is_candidate(...)` в порядке эмиссии; результат
записывается в `final_detection::event_candidate`. Для нескольких лиц одного родительского
трека кандидатом будет только первое в кадре (остальные имеют то же время и ключ), что
совпадает с поведением дебаунса аналитики.

### Кропы только у кандидатов

В `final_detection` добавляются `bool event_candidate = false;` и
`int64_t embedding_slot = 0;`, комментарии `crop_jpeg` обновляются. `embedding_slot`
заполняется тем же `slot` из `track_key`, который уже вычисляется в `pipeline::process_frame`
для `m_track_embed` (`0` для `PERSON`/`VEHICLE`, `bbox_slot(bbox)` для
`FACE`/`LICENSE_PLATE`), и передаётся в каждом кадре — и при свежем векторе, и без него.
В `pipeline::process_frame`:

- `crop_jpeg` кодируется и заполняется только когда `event_candidate == true` и:
  - `kind` — `face` или `license_plate` (как и раньше, без флага `attach_debug_crops`), или
  - `kind` — `person`/`vehicle` и включён `m_config.attach_debug_crops`;
- на не-кандидатных кадрах `crop_jpeg` остаётся пустым, `encode_crop_jpeg` не вызывается;
- `person_crop` для детектора лиц и `plate_crop` для OCR по-прежнему строятся, когда нужны
  самим моделям; кодирование JPEG — только у кандидатов;
- `event_candidate` не зависит от `attach_debug_crops` и `classes`: кадр может стать событием и
  без debug-кропа.

### Вектор только при `embedding_is_fresh`

- `maybe_embed_cached` больше не кладёт последний сохранённый вектор в каждый `out`:
  - при наступлении срока (трек впервые виден или прошло `reid_embed_interval_sec`) вызывается
    `embedder->embed(...)`;
  - только при непустом результате в `out` записываются `embedding`, `embedding_model` и
    `embedding_is_fresh = true`, а время последнего расчёта обновляется;
  - если расчёт не удался, вектор не отправляется, время не обновляется — следующий кадр снова
    попробует (прежняя семантика повтора);
  - на остальных кадрах `out.embedding`, `out.embedding_model` пусты,
    `out.embedding_is_fresh = false`.
- Хранить сам вектор в `m_track_embed` больше незачем: достаточно времени последнего успешного
  расчёта по ключу `(kind, track_id, slot)`, чтобы решать, когда пересчитывать. Очистка
  `m_track_embed` по `live_embed` сохраняется (на живых треках не растёт, при пропаже трека
  следующий кадр снова START). Для лиц/номеров `slot` по-прежнему разделяет разные лица/номера
  одного родительского трека; ключ кадров-кандидатов (`event_cadence`) от него не зависит.
- `inference/detection.h` и комментарии `pipeline.h`/`detection_queue` обновляются: поле
  `embedding` присутствует только при `embedding_is_fresh`, «carried-along» векторов больше нет.
- `analytics_service_impl::StreamDetections` не меняет сериализацию полей, кроме
  `evt.set_event_candidate(item->detection.event_candidate)` и
  `evt.set_embedding_slot(item->detection.embedding_slot)` (нулевой слот протобуф опускает сам):
  пустой `crop_jpeg` и пустой `embedding` уже не пишутся в сообщение, а
  `embedding_is_fresh`/`embedding_model` — только внутри ветки непустого `embedding`.

### Тест `video_a`

Чистая `event_cadence` выносится так, чтобы её можно было проверить без OpenVINO и без
gRPC-сервера: в `CMakeLists.txt` добавляется `enable_testing()` и тестовый исполняемый файл
`tests/event_cadence_test.cpp` (только стандартная библиотека, без новых зависимостей).
Проверяются:

- первый кадр ключа — кандидат; кадры раньше интервала — нет; ровно на границе интервала —
  снова кандидат;
- независимость ключей по `kind` и `track_id`; лица одного родительского трека делят ключ;
  `track_id = 0` у номеров делит ключ;
- `event_interval_sec = 0` — каждый кадр кандидат;
- время, ушедшее назад, кандидата не даёт и не сдвигает сохранённое время;
- устаревшие записи вычищаются по счётчику вызовов (раз в `256`) и сразу при превышении порога
  размера, размер состояния ограничен; `bbox_slot` в ключ `event_cadence` не входит.

`ctest --test-dir build --output-on-failure` выполняется в builder-стадии `Dockerfile` после
сборки (тем самым тест идёт в CI образа `analytics-worker`); обычная сборка `cmake --build build`
по-прежнему собирает `analytics-worker`.

## `ta_vms` (`VmsAnalytics`)

### Одно значение дебаунса на обе стороны

- `Program.cs` читает `ANALYTICS_DEBOUNCE_SECONDS` один раз и кладёт в singleton-настройку
  (`AnalyticsDebounceSettings` с секундами и `TimeSpan`-окном); из неё же создаётся
  `DetectionDebouncer` и её же получает `WatchReconciler`.
- `WatchReconciler` передаёт `settings.Seconds` в
  `IAnalyticsWorkerClient.StartWatchAsync(...)`; `AnalyticsWorkerClient` пишет
  `WatchRequest.EventIntervalSec`. При перезапуске watch из-за смены конфигурации интервал
  передаётся так же.
- Значение не дублируется в двух местах: и дебаунс-охранник аналитики, и ритм кадров-кандидатов
  воркера используют одну настройку. Изменение переменной требует перезапуска `VmsAnalytics`
  (как и раньше для окна дебаунса).

### Хранение последнего свежего вектора: `TrackEmbeddingCache`

Новый singleton `TrackEmbeddingCache` (`TrackEmbeddingCache.cs`) решает проблему пустого
`embedding` на несвежих кадрах:

- ключ — `(cameraId, watchGeneration, trackId, kind, embeddingSlot)`; `watch_generation` из
  `DetectionEvent` (поле уже есть с этапа 4) не даёт перенести вектор старого incarnation watch на
  новый трек с тем же `track_id` после `StartWatch`/перезапуска воркера, а `embedding_slot`
  разделяет разные лица/номера одного родительского трека, как `bbox_slot` в `video_a`;
- **единое правило нормализации:** непустой вектор, не прошедший `EmbeddingCodec.TryNormalize`,
  считается отсутствующим — он не попадает ни в кэш, ни в `EffectiveEmbedding.Vector`;
- `Observe(DetectionEvent evt, string cameraId, string kind)` (или отдельные `Offer`/`Resolve` в
  одной обёртке `DetectionEventAdmission`):
  1. взять `evt.Embedding`, если он непуст, и прогнать через `EmbeddingCodec.TryNormalize`;
     непринятый вектор дальше равен отсутствующему;
  2. если нормализованный вектор есть и `evt.EmbeddingIsFresh` — сохранить его копию, модель и
     время наблюдения для ключа;
  3. вернуть `EffectiveEmbedding(Vector, Model, IsFresh)`:
     - нормализованный вектор самого события есть — он с `IsFresh = evt.EmbeddingIsFresh` (это
       сохраняет работу тестовых событий, где вектор задан, а флаг не выставлен);
     - вектора события нет (пустой или не прошёл нормализацию) и есть запись того же
       ключа/поколения — сохранённые вектор и модель с `IsFresh = false`;
     - иначе — пустой вектор, пустая модель, `IsFresh = false`.
- Кэш ограничен по размеру и времени жизни (TTL простоя 10 минут, как у
  `RecentLiveEmbeddingCache`; очистка оппортунистическая, без нового таймера и без новых
  переменных окружения). Вектор копируется/нормализуется при записи, чтобы внешний массив не
  менял кэш.
- Это даёт то же поведение, что прежняя переноска вектора воркером: на несвежем кадре события
  используется последний реально посчитанный вектор с `IsFresh = false`; `ResolveAsync` знает,
  что вектор не свежий, и не делает новый поиск по галерее для известного трека, а сохранение
  строки с `store_embeddings` пишет этот вектор, как раньше.

### Приём события: `DetectionEventAdmission`

Логика «какое событие сохраняется и с каким вектором» выносится из `DetectionStreamConsumer` в
небольшой класс `DetectionEventAdmission` (SRP и тестируемость без gRPC/БД), который получает
`DetectionDebouncer`, `TrackEmbeddingCache` и `RecentLiveEmbeddingCache`:

1. **Вектор.** `effective = embeddings.Observe(evt, cameraId, kind)`; ключ включает
   `evt.EmbeddingSlot`, но дебаунс и идентичность сохранения слот не используют. Это происходит
   после проверок watch/поколения/порога, но до решения о сохранении и для каждого события,
   включая несвежие и не-кандидатные кадры. `EffectiveEmbedding` уходит и в живую пробу
   (`recentEmbeddings.Offer(cameraId, evt.TrackId, kind, detectedAt, effective.Vector,
   effective.Model)`) — живой бокс по-прежнему можно использовать как пробу, даже если кадр не
   несёт вектора или не кандидат; время записи обновляется временем кадра, поэтому возраст пробы
   считается от живого трека, а не от последнего пересчёта.
2. **Кандидат и сохранение.** `persisted = evt.EventCandidate &&
   debouncer.ShouldProcess(cameraId, evt.TrackId, evt.Kind, detectedAt)`.
   - Воркер уже прореживает кандидатов с тем же окном, поэтому в нормальной работе каждый
     кандидат проходит; `DetectionDebouncer` остаётся **охранником** от дублей на границах
     перезапуска/пересборки watch на воркере (новый pipeline начинает с первого кадра-кандидата,
     а окно аналитики помнит предыдущее сохранение). На не-кандидатных кадрах
     `ShouldProcess` не вызывается, чтобы они не двигали окно.
   - `persisted` передаётся в activity log, живой broadcaster (`Persisted`) и решает вызов
     `DetectionSaveService.SaveAsync`; геометрия, metadata writer и живой оверлей, как и раньше,
     получают все события выше порога.
3. **Сохранение.** `DetectionSaveService.SaveAsync` получает `EffectiveEmbedding` явным
   параметром (вместо чтения `evt.Embedding`/`evt.EmbeddingIsFresh` внутри):
   - `objectResolver.ResolveAsync(evt.Kind, embedding.Vector, embedding.Model,
     embedding.IsFresh, ...)`;
   - в `DetectionDraft` — `NormalizedEmbedding` из `embedding.Vector` (если `storeEmbeddings`)
     и `EmbeddingModel` из `embedding.Model`;
   - поля `evt` для ключа доставки, кропа, `RetainEvent`, UI/логов не меняются.
   - `DetectionEvent` не мутируется и не клонируется; вызовы сервиса в существующих тестах
     обновляются на явную передачу эффективного вектора (хелпер `TestDetection.Event` отдаёт
     событие с вектором, как и раньше).

`AnalyticsServiceImpl` и живые потоки не меняются; `vms_analytics.proto` по проводам не меняется
(допустимо уточнить комментарий `GetAnalyticsActivity` о кропах на кадрах-кандидатах).

## Совместимость и ограничения

- Схема БД, миграции, `ta_install`, `.env`, compose, `windows.env`, `launch.json` не меняются:
  новых переменных окружения и сервисов нет.
- Обратная совместимость протокола не держится (релиза с этапами 1–5 ещё не было): новый
  `VmsAnalytics` сохраняет только события с `event_candidate = true`, поэтому старый воркер,
  не выставляющий это поле, не даст сохранить CV-детекции; старый `VmsAnalytics` с новым
  воркером сохранит строки без вектора на несвежих кадрах. Образы `VmsAnalytics` и
  `analytics-worker` обновляются вместе; отдельной миграции установок нет.
- `Detections`/`detection_embeddings` и идемпотентность этапа 3 не меняются: ключ доставки,
  журнал, кроп-файл и `RetainEvent` работают как прежде; кроп может отсутствовать, если его не
  было на кадре-кандидате (например, `PERSON`/`VEHICLE` без `attach_debug_crops`), — сохранение
  уже это поддерживает.
- Потеря кадра-кандидата в drop-oldest очереди воркера теперь означает не «следующий кадр
  попробует снова», как раньше, а пропуск события до следующего кандидата — не позже чем через
  `event_interval_sec`. Потеря свежего кадра оставляет слот трека без вектора до следующего
  пересчёта (`ANALYTICS_REID_EMBED_INTERVAL_SEC`); строка при этом сохраняется без
  embedding/трек-идентичностью, а не теряется. Кратковременная задержка consumer'а теряет
  только кандидатов/векторы из её окна; если очередь переполнена постоянно, кандидаты теряются
  так же систематически, как и весь остальной поток, — это перегрузка consumer'а, а не свойство
  прореживания, и меньший размер сообщений этапа 5 как раз снижает такую нагрузку. Очередь
  остаётся best-effort; сценарий проверки под нагрузкой описан в тестах.
- Живые потоки и `GetAnalyticsActivity` получают меньший поток: activity log показывает кроп
  только у кадров-кандидатов (и только там, где его прикладывает воркер), а не у каждого
  несвежего кадра; геометрия и метаданные для архива/оверлея идут со всех кадров, как раньше.
- `ANALYTICS_DEBOUNCE_SECONDS` теперь влияет не только на сохранение в аналитике, но и на ритм
  кадров-кандидатов воркера; это одно значение, передаваемое в `WatchRequest`. Значение `0` в
  `WatchRequest` — только явный режим офлайн-вызывающих, `VmsAnalytics` его не передаёт
  (переменная обязательна и валидируется на старте).

## Тесты

### `VmsAnalytics.Tests` (unit)

- `TrackEmbeddingCacheTests`:
  - свежий вектор сохраняется и возвращается для ключа
    `(camera, generation, track, kind, embeddingSlot)` как `IsFresh = false` на последующем
    событии без вектора;
  - разные камеры, треки, `kind`, `embeddingSlot` и `watch_generation` не смешиваются; два лица
    одного родительского трека с разными слотами хранят свои векторы и не получают вектор друг
    друга; новый `watch_generation` не видит вектор старого incarnation;
  - не-свежий/пустой/нулевой вектор не обновляет кэш; непустой валидный вектор самого события
    используется как есть (нормализованный) и сохраняет `IsFresh` события;
  - непустой вектор, не прошедший `EmbeddingCodec.TryNormalize`, считается отсутствующим: не
    сохраняется в кэш, а эффективным становится сохранённый вектор слота с `IsFresh = false` или
    пустой;
  - TTL простоя и предел размера вычищают старые записи, живые остаются.
- `DetectionEventAdmissionTests`:
  - `event_candidate = false` не сохраняется и не двигает окно `DetectionDebouncer`, но событие
    попадает в живую пробу (эффективный вектор) и возвращает `Persisted = false`;
  - `event_candidate = true` сохраняется; второй кандидат раньше окна отбрасывается охранником
    (как после перезапуска воркера), на границе окна и позже — сохраняется;
  - `Persisted` и эффективный вектор возвращаются в одном результате; несвежий кандидат
    получает сохранённый вектор своего `embedding_slot` с `IsFresh = false`, свежий — свой
    вектор с `IsFresh = true`, без сохранённого вектора — пустой; слот не влияет на ключ
    дебаунса.
- `DetectionSaveServiceTests` и существующие тесты сохранения/идемпотентности переводятся на
  явный `EffectiveEmbedding`; контракт остаётся тем же (повтор, кроп, `RetainEvent`, владелец
  доставки).
- `AnalyticsWorkerClient`/`WatchReconciler`: сборка `WatchRequest` выносится в тестируемый
  метод/фабрику; проверяется, что `EventIntervalSec` берётся из
  `AnalyticsDebounceSettings` и передаётся при `StartWatch`/перезапуске watch.
- `DetectionDebouncer`: тесты границ окна и независимости `(camera, track, kind)` (если их ещё
  нет — добавить рядом с admission-тестами).

### `video_a` (C++)

- `event_cadence_test` (CTest, см. выше) на чистую политику кадров-кандидатов; запускается в
  сборке образа/CI.
- Проверка сборки `analytics-worker` и регрессия офлайн-путей (`--roi-file --detect-only` /
  `FrameAnalysis` при `event_interval_sec = 0`) — прежнее поведение, векторы/кропы не читаются.
- Ручная проверка потока (dev-стек или файл-источник с `ANALYTICS_STUB_SYNTHETIC_DETECTIONS`):
  в `DetectionEvent` вектор присутствует только на кадрах с `embedding_is_fresh = true`, кроп
  отсутствует на не-кандидатных кадрах, `event_candidate` выставлен с шагом интервала,
  `embedding_slot` у лиц/номеров различается для разных боксов и равен 0 у людей/машин.
- Ручная проверка под нагрузкой (заполненная `detection_queue`): consumer
  `StreamDetections` искусственно притормозить/остановить, чтобы очередь достигла 500 и в лог
  пошло предупреждение о drop-oldest, затем возобновить чтение. Проверить по сохранённым
  детекциям и логу, что: при короткой задержке теряются только кандидаты/свежие векторы из её
  окна, после неё ритм `event_interval_sec` восстанавливается и события снова сохраняются; если
  consumer не успевает и дальше, потери кандидатов идут вместе с общими потерями потока —
  зафиксировать это как перегрузку consumer'а (снижать частоту кадров/увеличивать скорость
  чтения), а не как пропадание отдельного трека.

### Существующие тесты

- `VmsAnalytics.Tests` (включая Postgres-сценарии этапов 1–4) обновляются только на новую
  сигнатуру `DetectionSaveService`/хелперы и проходят; схемы, миграции и запросы не меняются.
- Тесты `web_srv`, `VmsCfg`, `VmsOnvif`, `VmsPtzTrackingSingleton`, `VmsSingleton`, `TaVmsHost`
  не затрагиваются: их контракты (`vms_analytics.proto`, `vms_cfg.proto`) не меняются.

## Документация

- `video_a/README.md`: описание `ANALYTICS_REID_EMBED_INTERVAL_SEC` (вектор отправляется только
  в момент пересчёта, `embedding_is_fresh`), новые `WatchRequest.event_interval_sec`,
  `DetectionEvent.event_candidate` и `DetectionEvent.embedding_slot` (разделение лиц/номеров
  одного `track_id`), правило кропов только на кадрах-кандидатах; офлайн-пути с
  `event_interval_sec = 0`.
- `ta_vms`: комментарии в `proto/vms_analytics.proto` (кропы activity log), `AnalyticsActivityLog`,
  `RecentLiveEmbeddingCache`, `DetectionDebouncer`, `DetectionStreamConsumer` и `DetectionSaveService`;
  `docs/architecture/distributed.md` — короткая заметка о потоке воркера (вектор только свежий,
  кропы только у кадров-кандидатов, кэш последнего свежего вектора в `VmsAnalytics`), без
  изменения остальных правил.
- При закрытии этапа: пометить этап 5 закрытым в
  `docs/future_plans/legacy/15-distributed-analytics.md` (все этапы 1–5 выполнены), перенести файл в
  `docs/future_plans/legacy/` и убрать строку из `docs/future_plans/README.md`, поправив ссылки
  на него в `docs/README.md`, `docs/plans/README.md`, архивных планах и `46-intercam-reid...`;
  сам план перенести в `docs/plans/archive/analytics-worker-protocol.md` и отметить закрытым в
  `docs/plans/README.md` и `docs/README.md`. `CLAUDE.md`, `docs/architecture/ta-deps.md`,
  `docs/architecture/roi-encoder-boundary.md` не меняются (границы и пакеты не затронуты).

## Файлы и репозитории

- `ta_vms`, ветка `analytics-worker-protocol`:
  - `dotnet/video/VmsAnalytics/proto/analytics.proto` (синхронно с `video_a`);
  - `dotnet/video/VmsAnalytics`: `AnalyticsWorkerClient.cs`, `IAnalyticsWorkerClient.cs`,
    `WatchReconciler.cs`, `Program.cs` (`AnalyticsDebounceSettings`),
    `DetectionStreamConsumer.cs`, `DetectionDebouncer.cs`, `DetectionSaveService.cs`,
    новые `TrackEmbeddingCache.cs` и `DetectionEventAdmission.cs`/`EffectiveEmbedding`,
    комментарии `RecentLiveEmbeddingCache.cs`/`AnalyticsActivityLog.cs`;
  - `dotnet/video/VmsAnalytics.Tests`: новые `TrackEmbeddingCacheTests.cs`,
    `DetectionEventAdmissionTests.cs`, обновления `DetectionSaveTestSupport.cs`,
    `DetectionSaveServiceTests.cs`, `EmbeddingWritePostgresTests.cs`,
    `DetectionIdempotencyPostgresTests.cs`, `TwoDatabasesPostgresTests.cs`,
    `TwoNodesAnalyticsPostgresTests.cs` (сигнатура сохранения);
  - документация и закрытие плана (`docs/...`).
- `video_a`, ветка `analytics-worker-protocol` (от `main`):
  - `proto/analytics.proto`;
  - `watch_manager.h/.cpp`, `inference/pipeline.h/.cpp`, `inference/detection.h`,
    `grpc_layer/analytics_service_impl.cpp`;
  - новые `inference/event_cadence.h/.cpp` и `tests/event_cadence_test.cpp`;
  - `CMakeLists.txt`, `Dockerfile` (ctest в builder), `README.md`.
- `../ta_install`, схемы БД и другие сервисы не меняются; если в ходе работы понадобится тронуть
  другой репозиторий, ветка там тоже `analytics-worker-protocol`.

## Риски и замечания

- Уменьшение сообщения достигается ценой потери части детекций/векторов при переполнении
  drop-oldest очереди воркера: пропущенный кандидат не повторяется, пропущенный свежий вектор
  ждёт следующего пересчёта. Это согласуется с тем, что `detection_queue` уже best-effort;
  очередь и её размер не меняются.
- Новые поля протокола (`WatchRequest.event_interval_sec`, `DetectionEvent.event_candidate`,
  `DetectionEvent.embedding_slot`) требуют обновления обеих сторон вместе; промежуточное
  состояние «новый аналитик + старый воркер» теряет CV-детекции (нет `event_candidate`), а без
  `embedding_slot` лица/номера с общим `track_id` делят один слот кэша; «старый аналитик + новый
  воркер» пишет строки без вектора на несвежих кадрах. Релиза с распределённой аналитикой не
  было, обратная совместимость не держится; в `../ta_install` и README указывается обновлять
  образы `VmsAnalytics`/`analytics-worker` вместе.
- Кэш последнего свежего вектора живёт в памяти экземпляра `VmsAnalytics`: после его рестарта
  до первого свежего кадра нового трека события сохраняются без вектора (как и раньше при
  рестарте терялась локальная таблица идентичности); на длинном треке свежий вектор приходит не
  реже `ANALYTICS_REID_EMBED_INTERVAL_SEC`, поэтому окно короткое.
- `event_interval_sec = 0` у офлайн-вызывающих означает неограниченный поток кропов, как и до
  этапа 5; это явный контракт поля, а не fallback. `VmsAnalytics` всегда задаёт положительное
  окно из обязательной переменной.
- Правка затрагивает контракт `video_a` — граница `roi-encoder-boundary.md` соблюдена: меняется
  только `proto/analytics.proto` (каноническая копия в `video_a`) и реализация воркера; `ta-deps`
  и `ta_roienc` не трогаются.

## Чек-лист этапа 5

- [x] План показан оператору и согласован
- [x] `analytics.proto` (обе копии побайтово равны): `WatchRequest.event_interval_sec = 12`,
      `DetectionEvent.event_candidate = 16`, `DetectionEvent.embedding_slot = 17`, уточнённые
      комментарии `crop_jpeg`/`embedding`/`embedding_is_fresh`/`embedding_model`/
      `attach_debug_crops`
- [x] `video_a`: `event_cadence`, `event_candidate` и `embedding_slot` в `final_detection`,
      кропы только у кандидатов (лица/номера — всегда у кандидатов, person/vehicle — с
      `attach_debug_crops`), вектор только при `embedding_is_fresh`, передача интервала из
      `WatchRequest` в `watch_manager`/`pipeline`, `event_cadence_test` в CTest/CI
- [x] `VmsAnalytics`: `AnalyticsDebounceSettings` — одно окно для `DetectionDebouncer` и
      `WatchRequest.EventIntervalSec`; `TrackEmbeddingCache` с поколением, `embedding_slot` и
      единой нормализацией; `DetectionEventAdmission` (вектор, живая проба, кандидат + охранник
      дебаунса); `DetectionSaveService` на `EffectiveEmbedding`; обновлённые вызовы и тесты
- [x] Тесты `VmsAnalytics.Tests` (unit + Postgres этапов 1–4) и `event_cadence_test` зелёные;
      локальная сборка `analytics-worker` проходит; `ctest` добавлен в builder-стадию `Dockerfile`
- [x] Документация (`video_a/README.md`, комментарии, `distributed.md`) обновлена
- [x] Этап 5 отмечен закрытым в плане 15, план перенесён в `docs/plans/archive/`, план 15 — в
      `future_plans/legacy/`, ссылки и README обновлены
