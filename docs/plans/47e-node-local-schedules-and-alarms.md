# 47e — Локальные расписания, тревоги и реакции оборудования

[Контракт 47](47-autonomous-nodes.md) · **Зависимости:** 47g. Автор runtime записи — Node
и при наличии связи, и при её потере. Site не запускает второй таймер. Аналитический источник
подключает 47f; права, журнал карты, подтверждение и закрытие оператором остаются на Site.

## 1. Таймеры и единственная точка применения

- [ ] Переиспользовать `VmsCfg.ScheduleCache`,
  [RecordingScheduleEvaluator](../../dotnet/core/VmsCfg/Grpc/RecordingScheduleEvaluator.cs),
  `GetRecordingScheduleState`, `ActivateAlarmOverride`, `ExpireAlarmOverrides` и подтверждение
  поколения уведомлений. Вынести `RecordingScheduleService`, `ScheduleChangeSignal` и
  `AlarmOverrideExpiryService` из площадочного `VmsSingleton` в общий модуль, запускать по одному
  на Node в выделенном узловом режиме того же `VmsSingleton`. Это единственный экземпляр
  в локальном контуре, не реплика магазинного агрегатора. В Site-режиме выключить эти hosted
  services; в Node-режиме не запускать системные sweep, purge и PTZ tracking магазина.
- [ ] До старта потоков пересчитать окна по UTC, IANA timezone и lead-in, восстановить активные
  `alarm_override_until` из локального `ta_cfg`, снять истёкшие с CAS и повторить pending.
  Повторять при смене снимка, скачке времени и по ближайшей границе, с существующим потолком
  ожидания 60 с. NTP не зависит от Site; отсутствие внешней синхронизации помечать, не ждать её.
  Не менять смысл пересечения расписания и override: зафиксировать тестами текущую выдачу
  `GetDevice` и применение `video_srv` перед переносом. При откате часов не переиспользовать
  имя существующего сегмента, срок продлевать только новым фактом, порядок — по журналу 47g.
- [ ] Исправить окно сбоя в [FsServiceImpl.RetainEvent](../../dotnet/video/VmsFs/Grpc/FsServiceImpl.cs):
  сейчас `TryActivateAsync` запускается после записи без ожидания, дубль с `Applied=false` не
  повторит активацию. В транзакции `ClipStorage.RetainEventAsync` записать локальное задание
  `(event_uuid, revision, stream, until)` вместе с эпизодом, сохранённым pre/post и outbox 47g.
  Немедленно вызвать тот же обработчик и повторять незавершённое из БД.
  Перед применением сверить ревизию назначения и ручного override на момент факта; не
  возрождать срок, уже снятый новой ручной командой. Установить в `VmsCfg` максимум
  подтверждённого срока для подходящего потока, затем перечитать актуальный runtime и
  применить через `AlarmRecordingService`/`SetCameraState`. Не включать пропавшую камеру или
  уже истёкший override. Защититься от запоздалой команды после expiry проверкой версии runtime
  на исполнителе. Снятие не отменяет более новое продление. Не изменять WebRTC и декларацию.

  Проверка повтора: оборвать ответ **после** commit `ActivateAlarmOverride` и до `SetCameraState`.
  Сейчас [AlarmRecordingService](../../dotnet/video/VmsFs/AlarmRecordingService.cs) вызывает push
  только при `Activated` и перехватывает ошибки. При повторе отсутствие изменения срока не доказывает,
  что `video_srv` получил режим. Перечитать решение для каждого потока и довести его до исполнителя;
  не закрывать задание по одному лишь возврату из `TryActivateAsync`. Повторить тест с ручным
  снятием между попытками: запоздалый обработчик не включает запись по старому решению.
- [ ] Не рассылать continuous всей камере по успеху одного потока. Режим вычисляет локальный
  `VmsCfg`: `recordable=false` исключает запись, активное окно перекрывает профили, вне окна
  сохранить семантику `CameraStorage.ActivateAlarmOverrideAsync` (не вытеснять ручной override,
  учитывать базовый режим и продление). При новой ручной операции применять правило 47d.
  `RecordingProfileController` меняет намерение на Site; `LiveController.SetCameraState` и
  `StreamStateService` не отправляют рассчитанный в web режим записи. Разделить управление live
  и записью. В `proto/vms_control.proto` и `video_srv/camera_manager.cpp` оградить **и**
  `SetCameraState`, **и** reconcile одной версией локального решения на поток (назначение,
  поколение, счётчик runtime). Старый результат не перетирает новый после перезапуска.
- [ ] Локальный `camera-runtime-changed` и сверка runtime по версии при пропуске — отдельный
  путь от `device-config-changed` и `device-config-version`. Проверить сброс кэшей `VmsFs`,
  `video_srv` и `CameraArmedCache`. Состояние наверх только как наблюдение, не команда применить
  его обратно. Показывать время, причину активации и отставание от назначения в карточке Node.

## 2. Охрана и долговечный вход

- [ ] `VmsMap` через `EffectiveArmingResolver`, `NodeArmingService` и правила `ArmingBypassSweep`
  рассчитывает для среза 47d начальный effective armed и последовательность изменений при всех
  известных `bypass_until`, в том числе у предков, с учётом `restore_mode`. Не пересылать дерево.
  Node применяет наступившие границы до приёма событий и затем по таймеру; хранит последнюю
  исполненную границу, при откате часов не восстанавливает истёкшее исключение. Новая ревизия
  заменяет план переходов. Пересчитать кэши, watches и активные контакты, передать факт исполнения
  на Site без обратной записи режима. Проверить `ArmingBypassSweepTests`, `ArmingBypassRacePostgresTests`
  и холодный старт после истечения родительского bypass в отсутствие Site.
- [ ] Журнал входа и действий — у локального обработчика правил `VmsSingleton` Node, отдельная
  `POSTGRES_REACTIONS_DB` в том же PostgreSQL, не у транспорта. Он атомарно принимает факт,
  состояние условия, переход, задание и outbox 47g. Нет доступа к БД карты. При сбое возвратить
  ошибку источнику и повторить с тем же ключом; до фиксации возможна потеря физического импульса.
- [ ] Для ONVIF сохранить фильтр, effective armed, `AlarmEpisodeTracker` и прямой локальный
  `RetainEvent`. До отправки сохранять принятую операцию с постоянным `delivery_key`, временем
  и параметрами в журнале входа. У `AlarmEpisodeTracker` сохранять UUID,
  `LastSentAt` и решение вместе с заданием, упорядочить start/clear по условию до параллельных
  `Task.Run` в `OnvifEventSubscriptionService`. Каждое продление имеет отдельный ключ.
  Потеря ответа повторяет тот же запрос, не новую тревогу. Не выводить второе удержание из
  зеркала того же факта на Site.

## 3. Датчики, BACnet и правила

- [ ] `DeviceStatePublisher` сейчас логирует ошибку публикации, а `EventRouterSubscriber` ждёт
  `map-event-created` и перечитывает карту. Простая смена брокера этого не исправляет. На Node
  реализовать `IEventPublisher` с подтверждаемой локальной записью в журнал входа **до** pub/sub.
  `DeviceStatePublisher` нумерует **по части**, не по всему устройству: сохранять ключ
  `(источник, устройство, part_kind, token, epoch, seq)`, последний контакт и границу смены
  эпохи. UUID эпохи не сортировать. Снимки без seq принимать с отдельной ревизией и прежним
  `DeviceSnapshotGate`. Не оставлять проглатывание исключения в `PublishAsync` на надёжном
  пути, не подтверждать незафиксированный факт. Снимки не дублируют уже учтённый переход.
  `VmsOnvif.DeviceEventPublisher` обходит SDK: в `DeviceIoStateService` фиксировать переход до
  отметки об отправке и `DropWrite`, передавать `initialized`, `previous`, `polarity_known`,
  `contact`, `active`. Не переносить это в Actors. У BACnet `PanelPoller` даёт только снимки:
  до свёртки сравнить **каждый** принятый снимок с устойчивым предыдущим, применить различия
  `FireAlarmService` (alarm/prealarm/fault, неизвестная и исчезнувшая зона, норма).
- [ ] На Site компилировать в срез 47d только разрешённые локальные реакции: переходы своих
  входов и панели → `retain_recording` на камерах этого же Node. Вычисленные условия охраны и
  полярности выдаёт `VmsMap`, подписки и цели — `VmsCfg`. Общую чистую логику вынести из
  `SensorAlarmService`, `FirePanelTranslator`, `SubscriptionMatcher` и `ActionExecutor`, не
  копировать дерево или правила в адаптер. При неизвестном контакте не снимать тревогу; при
  постановке с уже активным контактом переоценить; пожарный latch снимает панель. Хранить факт
  начала/окончания даже без назначенной камеры. На Site передать историю и текущее состояние,
  не перезаписывать поздним переходом живой контакт и подтверждение оператора.
- [ ] В GUI подписки показать область исполнения. Поддержать локальную подписку только если
  все её действия и условия вычислимы здесь; смешанную разделяет администратор. Кросс-узловые,
  требующие карты, реле и скрипты остаются Site-only, с явной пометкой доступности. При смене
  назначения перепроверять. На Node сохранять cooldown, causation и ключ `(trigger_id,
  subscription_id, revision, action_position, target)` до вызова. Передавать область и версию
  правила вместе с фактом; Site не повторяет локальное действие, не запускает физические реакции
  на исторический replay. Для этого использовать метку исходной сессии из 47g, а не
  сравнение времени получения с локальными часами. Для времени удержания брать исходное событие, не время reconnect:
  сохранить его в `MapGateway` → `EventFacts`, заменить расчёт от `UtcNow` в `ActionExecutor`,
  передавать `delivery_key` из `NodeActions`. На Site сохранить оперативные подписки на новые
  факты при связи. Replay — без физических действий; при неопределённой свежести только история.

## Приёмка

- [ ] Расширить `RecordingScheduleServiceTests`, `AlarmOverrideExpiryServiceTests`,
  `RetainEventIdempotencyPostgresTests`, `SensorAlarmTests`: ночь, DST, перевод часов, смена
  снимка, пропущенный сигнал, параллельные продление и истечение, перезапуск между каждым шагом.
  На одной камере совместить выключенный, ручной, prealarm и непрерывный потоки. Сравнить
  режим каждого и реальные клипы. Проверить `PanelPollerTests`, `FireAlarmTests`, импульс ONVIF,
  `norm → alarm → norm` между подключениями, недоступную панель и повтор снимка после рестарта.
- [ ] Без Site проверить ONVIF и вход/панель → локальная тревога → читаемый клип на назначенной
  камере, возврат к штатной записи и соблюдение интервала между срабатываниями. После reconnect один эпизод и один
  эффект действия; живые, истёкшие и подтверждённые тревоги различимы. Неподдерживаемая
  локальная подписка не сохраняется молча как работающая офлайн.

## Прогресс и результаты

**2027-01-02, ветка `autonomous-nodes/47e-node-local-schedules-and-alarms`, §1 пункты 1–2.**
- Таймер расписаний, истечение alarm override и сигнал смены расписаний вынесены в модуль
  `VmsSingleton.Scheduling` (`ScheduleRuntimeModule`): в Node-режиме `VmsSingleton` они
  запускаются один раз на узел против локального `VmsCfg`, в legacy-контуре остаются один раз на
  магазин, а в профиле manifest Site не регистрируются вовсе (`EnabledForRole`). Узловой
  `NodeProfileWriteGuard` допускает `ExpireAlarmOverrides`, `AcknowledgeAlarmOverrideExpiry`,
  `NotifyCameraRuntimeChanged`; системные purge/sweep и PTZ tracking магазина в Node-режиме не
  запускаются. Проверено: `VmsSingleton.Tests` (`ScheduleRuntimeModuleTests` и существующие
  `RecordingScheduleServiceTests`/`AlarmOverrideExpiryServiceTests`) — 9/9; `VmsCfg.Tests`
  `NodeProfileWriteGuardTests` — 5/5 (+1 Postgres skip без DSN).
- До старта циклов добавлено восстановление активных `alarm_override_until` из локального
  `ta_cfg` через новый RPC `GetActiveAlarmOverrides` и немедленная первая сверка истечений;
  ожидаемые pending-подтверждения повторяются как раньше. При скачке часов (сравнение UTC с
  монотонным временем) оба цикла пересчитывают состояние; потолок ожидания 60 с сохранён.
  `ClockSyncMonitor` помечает отсутствие внешней NTP-синхронизации в лог и debug entity state,
  не дожидаясь её и не обращаясь к Site.
- Семантика пересечения расписания, override и `recordable` закреплена тестами до переноса
  расчёта: `CameraConfigEventsPostgresTests.GetDevicePinsScheduleAndAlarmOverridePrecedence`
  (GetDevice + `GetActiveAlarmOverrides`, PostgreSQL) и новый C++-тест
  `video_srv/tests/recording_policy_test.cpp` + `scripts/tests/cpp-recording-policy-test.sh`
  (применение `recording_policy_for_stream`). Откат часов и повтор доставки в `RetainEvent`
  проверены `RetainEventIdempotencyPostgresTests.ANewFactAfterAClockRollbackNeverShortensTheEpisodeDeadline`
  (новый факт не сокращает срок; продлевает только более поздний); коллизии имён сегментов уже
  разводятся суффиксом в `segment_writer::open_new_segment`, порядок журнала — по 47g.

**2027-01-02, §1 пункт 3.**
- В `ClipStorage.RetainEventAsync` в той же транзакции, что эпизод и outbox 47g, пишется
  локальное задание `alarm_recording_jobs` (`event_uuid`, `revision`, `camera_id`, `stream_name`,
  `until`, фактические `assignment_revision` и `override_revisions` из подтверждённого снимка);
  миграции `0001_alarm_recording_jobs.sql` и `0002_camera_policy_revisions.sql`. Продление
  эпизода перезаписывает более старую незавершённую ревизию и не сокращает срок при откате
  часов (эффективный конец — максимум старого и нового; возвращаемый `override_until` и
  сохранённый исход доставки также используют его).
- `ActivateAlarmOverride` принимает ожидаемые ревизию назначения и карту ревизий ручных
  override и в одном SQL отклоняет истёкший срок, чужую ревизию назначения и устаревшую ревизию
  ручной команды (снятие не возрождается). `AlarmRecordingService` обрабатывает задание: ставит
  максимум срока в локальном `VmsCfg`, заново читает `GetDevice` и отправляет на медиасервер
  решение каждого целевого потока (`RecordingRules.Effective`, при явном `stream_name` — только
  его); задание закрывается только после успешного `SetCameraState` всех целей, иначе остаётся
  pending. `AlarmRecordingRetryService` повторяет незавершённые задания из БД, `RetainEvent`
  запускает обработчик и для дубля с `Applied=false`.
- Проверено на PostgreSQL (`ta_fs_test_47e`): `VmsFs.Tests` — 29/29 в наборе
  `AlarmRecordingJobPostgresTests` (обрыв ответа после `ActivateAlarmOverride` до
  `SetCameraState`, повтор по дублю `delivery_key` доводит неизменный срок до исполнителя, ручное
  снятие между попытками не включает continuous, потоковый факт не рассылает continuous на
  соседние потоки, истёкший факт и пропавшая камера не включают запись, новая ревизия заменяет
  ожидающую), `RetainEventIdempotencyPostgresTests` 4/4, `CameraConfigCacheTests`,
  `CameraPolicyPostgresTests`; `VmsCfg.Tests` — `CameraConfigEventsPostgresTests` 18/18, включая
  `AlarmActivationRejectsStaleFactRevisionsAndExpiredDeadlines`.
