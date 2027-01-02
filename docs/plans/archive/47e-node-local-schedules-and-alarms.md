# 47e — Локальные расписания, тревоги и реакции оборудования

**Закрыт 2027-01-02.** Ветка `autonomous-nodes/47e-node-local-schedules-and-alarms` влита
в `master` (`ta_vms` merge `49cf5223`, `../ta_install` merge `a2ffb78`); все пункты §1–§3 и
«Приёмка» отмечены после автоматических проверок на PostgreSQL и живых прогонов на
Compose-стенде: четыре потока одной камеры с реальными клипами, ONVIF/вход/пожарная панель без
Site до читаемого клипа, reconnect и доставка истории, подтверждение тревоги через веб-API и
область исполнения подписки в живом GUI. План перенесён в архив отдельным коммитом после
слияния; остаточные ограничения перечислены в конце журнала. Ветка и `master` запушены в origin.


[Контракт 47](../47-autonomous-nodes.md) · **Зависимости:** 47g. Автор runtime записи — Node
и при наличии связи, и при её потере. Site не запускает второй таймер. Аналитический источник
подключает 47f; права, журнал карты, подтверждение и закрытие оператором остаются на Site.

## 1. Таймеры и единственная точка применения

- [x] Переиспользовать `VmsCfg.ScheduleCache`,
  [RecordingScheduleEvaluator](../../../dotnet/core/VmsCfg/Grpc/RecordingScheduleEvaluator.cs),
  `GetRecordingScheduleState`, `ActivateAlarmOverride`, `ExpireAlarmOverrides` и подтверждение
  поколения уведомлений. Вынести `RecordingScheduleService`, `ScheduleChangeSignal` и
  `AlarmOverrideExpiryService` из площадочного `VmsSingleton` в общий модуль, запускать по одному
  на Node в выделенном узловом режиме того же `VmsSingleton`. Это единственный экземпляр
  в локальном контуре, не реплика магазинного агрегатора. В Site-режиме выключить эти hosted
  services; в Node-режиме не запускать системные sweep, purge и PTZ tracking магазина.
- [x] До старта потоков пересчитать окна по UTC, IANA timezone и lead-in, восстановить активные
  `alarm_override_until` из локального `ta_cfg`, снять истёкшие с CAS и повторить pending.
  Повторять при смене снимка, скачке времени и по ближайшей границе, с существующим потолком
  ожидания 60 с. NTP не зависит от Site; отсутствие внешней синхронизации помечать, не ждать её.
  Не менять смысл пересечения расписания и override: зафиксировать тестами текущую выдачу
  `GetDevice` и применение `video_srv` перед переносом. При откате часов не переиспользовать
  имя существующего сегмента, срок продлевать только новым фактом, порядок — по журналу 47g.
- [x] Исправить окно сбоя в [FsServiceImpl.RetainEvent](../../../dotnet/video/VmsFs/Grpc/FsServiceImpl.cs):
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
  Сейчас [AlarmRecordingService](../../../dotnet/video/VmsFs/AlarmRecordingService.cs) вызывает push
  только при `Activated` и перехватывает ошибки. При повторе отсутствие изменения срока не доказывает,
  что `video_srv` получил режим. Перечитать решение для каждого потока и довести его до исполнителя;
  не закрывать задание по одному лишь возврату из `TryActivateAsync`. Повторить тест с ручным
  снятием между попытками: запоздалый обработчик не включает запись по старому решению.
- [x] Не рассылать continuous всей камере по успеху одного потока. Режим вычисляет локальный
  `VmsCfg`: `recordable=false` исключает запись, активное окно перекрывает профили, вне окна
  сохранить семантику `CameraStorage.ActivateAlarmOverrideAsync` (не вытеснять ручной override,
  учитывать базовый режим и продление). При новой ручной операции применять правило 47d.
  `RecordingProfileController` меняет намерение на Site; `LiveController.SetCameraState` и
  `StreamStateService` не отправляют рассчитанный в web режим записи. Разделить управление live
  и записью. В `proto/vms_control.proto` и `video_srv/camera_manager.cpp` оградить **и**
  `SetCameraState`, **и** reconcile одной версией локального решения на поток (назначение,
  поколение, счётчик runtime). Старый результат не перетирает новый после перезапуска.
- [x] Локальный `camera-runtime-changed` и сверка runtime по версии при пропуске — отдельный
  путь от `device-config-changed` и `device-config-version`. Проверить сброс кэшей `VmsFs`,
  `video_srv` и `CameraArmedCache`. Состояние наверх только как наблюдение, не команда применить
  его обратно. Показывать время, причину активации и отставание от назначения в карточке Node.

## 2. Охрана и долговечный вход

- [x] `VmsMap` через `EffectiveArmingResolver`, `NodeArmingService` и правила `ArmingBypassSweep`
  рассчитывает для среза 47d начальный effective armed и последовательность изменений при всех
  известных `bypass_until`, в том числе у предков, с учётом `restore_mode`. Не пересылать дерево.
  Node применяет наступившие границы до приёма событий и затем по таймеру; хранит последнюю
  исполненную границу, при откате часов не восстанавливает истёкшее исключение. Новая ревизия
  заменяет план переходов. Пересчитать кэши, watches и активные контакты, передать факт исполнения
  на Site без обратной записи режима. Проверить `ArmingBypassSweepTests`, `ArmingBypassRacePostgresTests`
  и холодный старт после истечения родительского bypass в отсутствие Site.
- [x] Журнал входа и действий — у локального обработчика правил `VmsSingleton` Node, отдельная
  `POSTGRES_REACTIONS_DB` в том же PostgreSQL, не у транспорта. Он атомарно принимает факт,
  состояние условия, переход, задание и outbox 47g. Нет доступа к БД карты. При сбое возвратить
  ошибку источнику и повторить с тем же ключом; до фиксации возможна потеря физического импульса.
- [x] Для ONVIF сохранить фильтр, effective armed, `AlarmEpisodeTracker` и прямой локальный
  `RetainEvent`. До отправки сохранять принятую операцию с постоянным `delivery_key`, временем
  и параметрами в журнале входа. У `AlarmEpisodeTracker` сохранять UUID,
  `LastSentAt` и решение вместе с заданием, упорядочить start/clear по условию до параллельных
  `Task.Run` в `OnvifEventSubscriptionService`. Каждое продление имеет отдельный ключ.
  Потеря ответа повторяет тот же запрос, не новую тревогу. Не выводить второе удержание из
  зеркала того же факта на Site.

## 3. Датчики, BACnet и правила

- [x] `DeviceStatePublisher` сейчас логирует ошибку публикации, а `EventRouterSubscriber` ждёт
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
- [x] На Site компилировать в срез 47d только разрешённые локальные реакции: переходы своих
  входов и панели → `retain_recording` на камерах этого же Node. Вычисленные условия охраны и
  полярности выдаёт `VmsMap`, подписки и цели — `VmsCfg`. Общую чистую логику вынести из
  `SensorAlarmService`, `FirePanelTranslator`, `SubscriptionMatcher` и `ActionExecutor`, не
  копировать дерево или правила в адаптер. При неизвестном контакте не снимать тревогу; при
  постановке с уже активным контактом переоценить; пожарный latch снимает панель. Хранить факт
  начала/окончания даже без назначенной камеры. На Site передать историю и текущее состояние,
  не перезаписывать поздним переходом живой контакт и подтверждение оператора.
- [x] В GUI подписки показать область исполнения. Поддержать локальную подписку только если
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

- [x] Расширить `RecordingScheduleServiceTests`, `AlarmOverrideExpiryServiceTests`,
  `RetainEventIdempotencyPostgresTests`, `SensorAlarmTests`: ночь, DST, перевод часов, смена
  снимка, пропущенный сигнал, параллельные продление и истечение, перезапуск между каждым шагом.
  На одной камере совместить выключенный, ручной, prealarm и непрерывный потоки. Сравнить
  режим каждого и реальные клипы. Проверить `PanelPollerTests`, `FireAlarmTests`, импульс ONVIF,
  `norm → alarm → norm` между подключениями, недоступную панель и повтор снимка после рестарта.
- [x] Без Site проверить ONVIF и вход/панель → локальная тревога → читаемый клип на назначенной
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

**2027-01-02, §1 пункты 4–5.**
- Решение о записи считает локальный `VmsCfg`: `CameraStream` получил `effective_recording_mode`,
  `effective_segment_seconds` и `recording_decision_version` (`assignment_revision`, `generation`,
  `runtime_counter`); `GetDevice`/`ListDevices` отдают его, `video_srv` только переводит в политику
  исполнителя (`proto_mapper::recording_policy_for_stream`), VmsFs — снимок политики и ожидание
  записи. `runtime_counter` хранится в `camera_stream` (миграция `0001_recording_runtime_counter.sql`
  с триггером на изменение профиля/override/lease/recordable/disabled) и растёт также при
  `NotifyCameraRuntimeChanged`. `recordable=false` → off, открытое окно → continuous, ручной
  override не вытесняется alarm-lease, базовый профиль и продление сохранены; ручная команда на
  слайсе по-прежнему снимает lease при новой `override_revision` (правило 47d).
- Разделены live и запись: `CameraState.recording_mode` стал `optional`, live-вызовы
  `LiveController.SetCameraState` несут только `web_rtc`, `StreamStateService` удалён (запись
  идёт от локального `VmsCfg`). `video_srv` хранит последнее решение и версию на поток; и
  `SetCameraState`, и reconcile из конфигурации (`configure_camera`) отклоняют результат старше
  или равной версии с другой политикой, поэтому запоздалая команда/результат не перетирает новое
  и после перезапуска. C++-тест `recording_policy_test` дополнен порядком версий и принятием
  решений; `node_write_gate_test` и policy-тесты VmsFs обновлены.
- Магазинное `camera-runtime-changed` получило отдельный ключ восстановления
  `camera-runtime-version` (не `device-config-version`), его пишет `RuntimeConfigNotifier` и
  локальная инвалидация 47d. `VmsFs` и `VmsOnvif` опрашивают ключ и сбрасывают кэши (включая
  `CameraArmedCache`); `VmsOnvif` подписан на `camera-runtime-changed`. `video_srv` сверяет
  runtime по `DeviceSummary.runtime_version` в resync (отдельно от `config_revision`) и по ключу
  в периодическом цикле, перечитывая только изменившиеся камеры.
- Состояние наверх идёт наблюдением: Node публикует `runtime.decision` (режим, причина
  активации, время изменения, ревизия назначения, поколение, счётчик) через заменяемое состояние
  47g; Site показывает в карточке Node время применения конфигурации (`config_applied_at`,
  миграция `0002_node_config_report_applied_at.sql`, передаётся отчётом link) и последнюю
  локальную активацию исполнения (время, причина, режим) рядом с отставанием от назначения.
  Обратно это состояние не применяется как команда.
- Проверено: `VmsCfg.Tests` — `CameraConfigEventsPostgresTests` 19/19 (включая effective/версии
  и запись `camera-runtime-version`), `NodeProfileWriteGuardTests` 5/5, `NodeConfigApplyPostgresTests`
  + `NodeStateSyncPostgresTests` + `NodeConfigArtifactPostgresTests` 51/51; `VmsFs.Tests` 167/167;
  `VmsSingleton.Tests` 229/229; `web_srv.Tests` 220/220; `video_srv` собран, `cpp-recording-policy-test.sh`
  и `cpp-node-write-gate-test.sh` зелёные; клиент собирается (`npm run build`). `npm test` клиента:
  450/451, единственный провал — уже существовавшая на `master` нехватка 10 ключей `mediaMtx.*` в
  `zh/translation.json`, к этой ветке не относится.

**2027-01-02, §2.**
- §2.1 (частично; самый пункт ещё не отмечен): `VmsMapExecutableSliceAssembler` подключён в
  `VmsMap` и собирает для среза 47d `MapSliceDocument` из `VmsJournal.MapSliceContracts` —
  начальное effective armed по каждому `device`/`digital_input` и все границы `bypass_until`, в
  том числе у предков, с учётом `restore_mode` (`ArmingPlanBuilder`; правила совпадают с
  `EffectiveArmingResolver`/`NodeArmingService.ExpireBypassAsync`/`ArmingBypassSweep`, дерево не
  передаётся). На Node локальный `VmsCfg` материализует план (миграция
  `0003_node_arming_plan.sql`, `NodeArmingPlanStore`), применяет наступившие границы в транзакции
  apply и по RPC `ApplyDueNodeArmingBoundaries`, хранит водяной знак исполнения по субъекту в
  `node_arming_execution` (перезапуск и откат часов не восстанавливают истёкшее исключение) и
  возвращает план через `GetNodeArmingPlan`. `NodeArmingRuntime` в `VmsSingleton` Node применяет
  границы по таймеру и перед приёмом факта/операции (через `ReactionsGrpcService`), новая ревизия
  заменяет набор переходов, последняя исполненная граница публикуется наверх наблюдением
  `arming.execution`. Каждое применение обновляет `camera_states.armed` и шлёт
  `camera-state-changed`/`camera-runtime-changed`, поэтому кэши `VmsOnvif`/`VmsFs`/`video_srv` и
  watches `VmsAnalytics` пересчитываются. Проверено: `VmsMap.Tests` — `ArmingPlanTests` 6/6 и
  `NodeExecutableSlicePostgresTests` 3/3 на PostgreSQL (`ta_map_test_47e`), `ArmingBypassSweepTests`
  и `ArmingBypassRacePostgresTests` зелёные; `VmsCfg.Tests` — `NodeArmingPlanPostgresTests` 2/2
  (граница применяется один раз, после перезапуска и отката часов не повторяется, новая ревизия
  заменяет план, старая отклоняется, сигнал `node-arming-plan-changed`), `NodeProfileWriteGuardTests`
  и `CameraConfigEventsPostgresTests` зелёные; `VmsSingleton.Tests` — `NodeArmingRuntimeTests` 2/2.
  Осталось для отметки пункта: пересчёт активных контактов при смене effective armed по
  скомпилированным локальным правилам (входит в §3, локальный обработчик правил) и отдельный
  тест холодного старта после истечения родительского `bypass_until`.
- §2.2: у `VmsSingleton` Node появилась собственная БД `POSTGRES_REACTIONS_DB` (миграция
  `VmsSingleton/Grpc/migrations/0000_init.sql`: `ingress_fact`, `condition_state`,
  `reaction_transition`, `reaction_job`, `ingress_operation` и таблицы outbox 47g
  `outbound_stream`/`outbound_change`/`outbound_barrier`/`outbound_unassigned`) и gRPC
  `ReactionsService` (`AcceptFact`, `AcceptRetentionOperation`, `CompleteOperation`). `ReactionsStore`
  одной транзакцией принимает факт/операцию, обновляет состояние условия с проверкой
  `(epoch, seq)`, пишет переход, задание и строку outbox 47g (`reaction.fact`, маршрутизируется в
  `VmsMap`; на Site проецируется как `recorded_history`, без второго удержания); повтор по
  ключу идемпотентен, ошибка БД возвращается источнику как `Unavailable`. Добавлены
  `POSTGRES_REACTIONS_DB=ta_reactions` в `.env` и `../ta_install` (ветка
  `autonomous-nodes/47e-node-local-schedules-and-alarms`: план Node, каталог сервисов и контракт
  окружения `vmssingleton`, золотые фикстуры пересобраны), в `../ta_install` также убрано
  подавление `DAPR_MAP_APP_ID` у `vmscfg` — реальная сборка среза работает. Проверено:
  `VmsSingleton.Tests` — `ReactionsStorePostgresTests` 4/4 на PostgreSQL; `TaVmsHost.Tests` 230/230
  (5 skip). Отдельной доставки потока `vmsreactions` в `NodeOutboundJournalLink` ещё нет — строки
  outbox пишутся атомарно, подключение источника к транспорту остаётся на §3, когда у истории
  появится получатель-проекция.
- §2.3: `OnvifEventSubscriptionService` больше не запускает `Task.Run` на каждое событие, а
  обрабатывает события камеры последовательно через per-camera очередь (start/clear не обгоняют
  друг друга). `AlarmEpisodeTracker.Decision` несёт UUID эпизода, `LastSentAt` и собственный
  `delivery_key` (отдельный для старта и каждого продления). До `RetainEvent` операция
  сохраняется RPC `AcceptRetentionOperation` в журнале входа вместе с заданием; при ошибке
  журнала `RetainEvent` не отправляется, при потере/retryable-ответе повторяется тот же запрос с
  тем же `delivery_key`, результат фиксируется `CompleteOperation`. В Node-режиме
  `VmsOnvif` требует `DAPR_SINGLETON_APP_ID`; legacy-контур сохраняет прямой путь. Проверено:
  `VmsOnvif.Tests` — `AlarmEpisodeTrackerTests` и `OnvifDeliveryTests` 6/6, весь набор 90/90;
  `VmsJournal.Tests` 7/7, `VmsMap.Tests` 706/706 (без PostgreSQL).
- Проблемы/остатки §2: (1) доставка потока `vmsreactions` в `NodeOutboundJournalLink` ещё не
  подключена — строки outbox пишутся атомарно, но источник для транспорта появится с §3; (2) в
  Windows-раннере `TaVmsHost` блок `POSTGRES_REACTIONS_*` для распределённого Node
  (`Distributed.NodeDatabaseBlock`, `Infrastructure.DatabaseNames`) не добавлен; Linux-план,
  сервисные env и золотые фикстуры обновлены; (3) пересчёт активных контактов при смене effective
  armed относится к локальному обработчику правил §3.

**2027-01-02, §2.1 остатки и блоки реакций Node.**
- Тест холодного старта Node без Site после истечения родительского `bypass_until`:
  `NodeArmingPlanPostgresTests.ColdStartWithoutSiteAppliesAnExpiredAncestorBypassBoundary` —
  срез несёт границу предка с `ReasonObjectIds=[floor]` и `SourceObjectId=building`; после
  пересоздания локального `NodeArmingPlanService` с часами за границей (только `ta_cfg`, без
  Site) первый же `ApplyDueAsync` применяет её, камера вооружена, водяной знак записан.
- `../ta_install` (ветка `autonomous-nodes/47e-node-local-schedules-and-alarms`, коммит
  `cd22a89`): `TaVmsHost` и `Install-TaVms.ps1` генерируют/дополняют `POSTGRES_REACTIONS_*` узла
  на том же локальном PostgreSQL, что и `POSTGRES_FS_*` (общие host/port/user/password, база
  `ta_reactions`); для узла, присоединённого до блока, он сводится из сохранённого FS-блока.
  `Infrastructure.DatabaseNames` в Node-роли пропускает только `POSTGRES_FS_*` и
  `POSTGRES_REACTIONS_*`; `scripts/distributed.sh` пишет и дописывает тот же блок в `node.env`.
  В ta_vms `VmsCfg.NodePackage` больше не кладёт в `core.env` пакета узла ни `POSTGRES_FS_*`,
  ни `POSTGRES_REACTIONS_*`. Проверено: `TaVmsHost.Tests` 233/233 (5 skip); `NodePackageTests`
  28/28. Доставку потока `vmsreactions` в `NodeOutboundJournalLink` по-прежнему не подключал:
  строки outbox пишутся атомарно, получатель-проекция истории на Site ещё не сделан.

**2027-01-02, §3.1.**
- `DeviceStatePublisher` нумерует `seq` по ключу `(источник, устройство, part_kind, token)`;
  `IReliableEventPublisher` не даёт проглатывать ошибку публикации — на Node SDK регистрирует
  `NodeIngressEventPublisher`, который до pub/sub пишет факт или части снимка в журнал входа
  (`AcceptFact`, повтор с тем же ключом); ошибка журнала выбрасывается источнику, сбой pub/sub
  после commit только логируется (факт уже в outbox 47g). Снимок передаётся фактами по частям с
  `initialized=true`, `seq=0` и отдельной `snapshot_revision` (время наблюдения); `DeviceSnapshotGate`
  на Site не менялся.
- Журнал входа (`0001_ingress_epoch_and_snapshot.sql`): `condition_state` хранит `state`, список
  `retired_epochs`, `epoch_changed_at` и `last_snapshot_revision`; смена эпохи выводит старую в
  `retired_epochs` (UUID эпох не сортируются), запоздалый факт из вышедшей эпохи получает
  `stale`. События заказываются по `seq` внутри эпохи, снимки — по своей ревизии, поэтому
  повтор снимка с тем же состоянием даёт `none` и не дублирует уже записанный переход.
- `VmsOnvif`: `DeviceEventSequencer` (эпоха процесса + счётчик по части) принадлежит
  `DeviceIoStateService`; переход фиксируется в журнале (`DaprDeviceTransitionRecorder`) до
  обновления отметки `_published` и до постановки в ограниченную очередь `DeviceEventPublisher`
  (`DropWrite`), с передачей `initialized`, `previous`, `polarity_known`, `contact`, `active`.
  При отказе записи переход остаётся pending и повторяется `RetryPendingAsync` с тем же
  `delivery_key`; `DeviceEventPublisher` берёт epoch/seq из события. Legacy-контур использует
  `NullDeviceTransitionRecorder`. В акторы ничего не переносилось.
- `VmsBacnet`: `PanelZoneTransitions` до свёртки сравнивает каждый принятый снимок с устойчивым
  предыдущим состоянием зон по словарю `NORM`/`FIRE_ALARM`/`FIRE_PREALARM`/`FIRE_FAULT`: переход
  в пожарное состояние выпускает `device-event` до снимка; неизвестное состояние и исчезнувшая/не
  присутствующая зона сохраняют предыдущее условие и ничего не сбрасывают; первый `NORM` — не
  переход, `NORM` панели снимает условие; неудачная доставка перехода оставляет устойчивое
  предыдущее для следующего цикла.
- Проверено: `VmsIntegration.Contracts.Tests` 28/28 (включая порядок «журнал → шина»,
  отказ журнала без вызова шины, отдельную ревизию и ключ повтора снимка), `VmsOnvif.Tests`
  92/92 (включая запись до публикации, повтор с тем же ключом, `initialized`/`previous`/полярность),
  `VmsBacnet.Tests` 58/58 (включая переходы и неизвестную/исчезнувшую зону), `VmsSingleton.Tests`:
  `ReactionsStorePostgresTests` 7/7 на PostgreSQL (смена эпохи, `stale` из retired-эпохи,
  ревизия снимка, код состояния).
- §3.3 частично (маленькая часть, коммит `375f769b`): `MapGateway.ToFacts` несёт время события из
  журнала в `EventFacts.OccurredAt`, `ActionExecutor` считает удержание от него (не от времени
  маршрутизации), а `NodeActions` передаёт в `RetainEvent` стабильный `delivery_key` из
  `(trigger, subscription, revision, position, target)`. Проверено: `EventRouterTests` 14/14.
  Остальное по §3.3 (область исполнения в GUI, локальные подписки, cooldown/causation на Node,
  replay без физических действий) и весь §3.2 не начаты.

**2027-01-02, §3.2 и §3.3 (и закрытие §2.1).**
- Общая чистая логика вынесена в `VmsJournal`: `SensorConditionRule` (`SensorAlarmMove`,
  `SensorContacts`), `FirePanelRule`/`FirePanelStates` (пороги alarm/prealarm/fault, latch до
  `NORM`, неизвестное состояние не снимает), `RetainActionRule` (`timeout`, `raise_alarm`,
  `event_id`, `delivery_key`), общий разбор `SubscriptionJson` и шаблоны `SubscriptionTemplates`.
  Ими пользуются `SensorAlarmService`, `FirePanelTranslator`, `FireAlarmService`, `VmsBacnet`,
  `ActionExecutor` и локальный обработчик Node; правила не дублируются.
- Срез 47d несёт части устройств (`MapSliceDevicePart`) и вычисленные правила охраны входов
  (`alarm_enabled`, `trigger_on`); `LocalReactionCompiler` компилирует в артефакт Node только
  `retain_recording` по переходам собственных цифровых входов и зон пожарной панели на свои
  камеры. Контракт/валидация/материализация: `node_map_part`, `node_local_reaction_state`,
  RPC `GetNodeLocalReactions`/`GetNodeMapParts`; лишние подписки остаются Site-only.
- Локальный обработчик Node (`LocalRuleHandler`, `LocalRuleStore`, миграция
  `0002_local_rules_execution.sql`) записывает тревоги и историю даже без назначенной камеры,
  не снимает тревогу при неизвестном контакте, переоценивает активный контакт при смене
  постановки/ревизии плана, снимает пожарный latch только по `NORM`, хранит cooldown, causation и
  ключ `(trigger_id, subscription_id, revision, action_position, target)` до вызова `VmsFs` и
  повторяет неудавшийся вызов с тем же `delivery_key`. В исходящий факт действия записаны
  `scope`, `subscription_id` и `rule_version`.
- На Site проекция `reaction.fact` всегда пишет `reaction_history`; текущее состояние
  (`reaction_condition`), тревоги и журнальные события меняются только для свежего факта живой
  сессии 47g (`source_session_number == delivery_session_number` и сессия активна). Поздний
  переход по последовательности не перезаписывает живой контакт, повтор не перетирает
  подтверждение оператора; replay и неопределённая свежесть — только история. Свежий факт
  устройства порождает журнальное событие `sensor`/`relay`/`device_state` с исходным временем
  события и детерминированным id (по `delivery_key`), свежий `alarm.fact` поднимает/снимает
  тревогу через `AlarmStore`. Поток `vmsreactions` подключён к транспорту 47g:
  `ReactionsOutboundJournalSource` в VmsSingleton Node обслуживает `ListStreams`/`PullBatch`/
  `AckOutboundChanges`/барьер по своей БД, `NodeOutboundJournalLink` ведёт оба источника
  (VmsFs и реакции), шлюз Site принимает производителя `vmsreactions`; история и тревоги
  доходят до проекции.
- §3.3: `EventSubscriptionAvailability` ставит метку `local`/`site_only` с причиной
  (`non_local_action`, `cross_node`, `requires_map`, `camera_unassigned`, `requires_analytics`,
  `not_locally_matchable`, `legacy_deployment`, ...) и пересчитывает её при каждом чтении по
  текущему назначению камер; в legacy-контуре всё Site-only. В GUI подписки показаны Chip
  области исполнения и причина (переводы на пяти локалях), `device_state` добавлен в словарь
  событий; в Site-профиле `EventRouter` не повторяет подписки со `scope=local`.
- Проверено: `VmsCfg.Tests` — 34/34 точечно (`EventSubscriptionAvailabilityTests` 4/4,
  `EventSubscriptionRulesTests`, `EventSubscriptionStoragePostgresTests`,
  `NodeConfigArtifactPostgresTests` c `LocalReactionCompiler`); `VmsMap.Tests` —
  `OutboundJournalIngressPostgresTests` 13/13 (включая свежее журнальное событие и его
  отсутствие на replay, пожарную зону `device_state`, сохранение подтверждения оператора);
  `VmsSingleton.Tests` — `EventRouterTests` + `LocalRuleHandlerPostgresTests` 20/20 (включая
  персистентность causation/scope/rule_version и пропуск локальной подписки на Site),
  `ReactionsOutboundJournalSourcePostgresTests` + `OutboundJournalLinkTests` 7/7; клиент —
  `tsc -b` без ошибок, `localeParity`/`translateKey`: 20/21 (единственный провал —
  существующая нехватка 10 ключей `mediaMtx.*` в `zh`).
- Остатки/ограничения: доступность подписки проверяет форму условия и назначение камер, а
  существование `object_ids`/субъектов охраны в срезе — компилятор (при неверном `object_id`
  локальная подписка не попадёт в артефакт и на Site не выполнится; проверка существования
  `object_ids` при сохранении — отдельная задача); сквозной link-тест с реальным источником
  реакций (помимо юнит-теста источника и существующих link-тестов FS-потока) не добавлен;
  приёмка §3 (ночь/DST/перезапуски, ONVIF/BACnet без Site до клипов) остаётся открытой.

**2027-01-02, приёмка §3 (частично; автоматические проверки).**
- Панель/BACnet: `PanelPollerTests` дополнен проверкой отсутствия перехода после перезапуска
  (повтор снимка NORM не даёт события) и тестом
  `NormAlarmNormAcrossConnectionsKeepsOneStableCondition`: `NORM` → `FIRE_ALARM` → три
  неудачных чтения (один OFFLINE-снимок) → после reconnect снова `FIRE_ALARM` не даёт второго
  перехода → ещё обрыв → `NORM` после reconnect даёт один переход `NORM`, повтор `NORM` молчит.
  Существующие `FireAlarmTests`, `FirePanelTranslatorTests` (недоступная панель, восстановление
  без зоны, снятие по `NORM`), `DeviceSnapshotGateTests`, `SensorAlarmTests` прогнаны — 49/49.
- ONVIF: новый `OnvifEventPayloadTests` — моментальный импульс без boolean в `Data` считается
  активным, явный `false` — clearing edge, битый/пустой XML — импульс, `SourceKey` из `Source`;
  `AlarmEpisodeTrackerTests` дополнен импульсом: после истечения timeout следующий импульс
  открывает новый эпизод с новым UUID и ключом. Набор `DeviceIoStateServiceTests` +
  `AlarmEpisodeTrackerTests` + `OnvifEventPayloadTests` — 46/46.
- Node без Site: `LocalRuleHandlerPostgresTests` дополнен
  `LocalAlarmAndActionStayDurableWithoutAnActiveSiteSession` — без активной сессии Site
  локальная тревога, история и действие на назначенной камере (`RetainEvent` с `timeout`/временем
  факта) сохраняются, а строки outbox идут в `outbound_unassigned`, не в `outbound_change`; и
  `ARedeliveredFactAfterReconnectRunsOneEpisodeAndOneAction` — повторная доставка того же
  `delivery_key` после перезапуска обработчика даёт `Duplicate` и один эпизод/одно действие.
  Проверено 7/7. Живая, истёкшая (условие снято → `returned`) и подтверждённая тревоги
  различимы: `OutboundJournalIngressPostgresTests.AFreshLiveAlarmIsActiveThenReturnedAndAcknowledgedDistinctly`
  (14/14).
- Неподдерживаемая локальная подписка не сохраняется молча как работающая офлайн:
  `EventSubscriptionStoragePostgresTests.SavedSubscriptionsCarryAnExplicitScopeAndUnsupportedOnesStaySiteOnly`
  — локальные sensor/panel получают `local node:...`, relay/analytics/cross-node/неподдерживаемый
  `kinds` — `site_only` с причиной, legacy — `legacy_deployment`, после переноса камеры метка
  пересчитывается (6/6 вместе с availability); в `NodeConfigArtifactPostgresTests` добавлен
  инвариант: множество `local` для узла совпадает с скомпилированным `local_reactions` (7/7
  точечно с storage/availability).
- Остаётся для полного закрытия приёмки §3: живая проверка на стенде без Site с реальным клипом
  (ONVIF/вход/панель → локальная тревога → читаемый клип на назначенной камере, возврат к штатной
  записи по таймауту, интервал между срабатываниями). Компоненты этой цепочки покрыты
  (`LocalRuleHandler` → `RetainEvent`, `AlarmRecordingJobPostgresTests`/политика записи
  `video_srv` → режим потока, cooldown и возврат тревоги в `LocalRuleHandlerPostgresTests`),
  но реальная запись и чтение клипа требуют стенда. Первая половина приёмки §1 (ночь/DST и т.д.)
  в этот шаг не входила.

**2027-01-02, живая проверка приёмки §3 на стенде (Node-профиль без Site).**
- Стенд `../plan47e-live` (ta-install, один Site + один Node, отдельные PostgreSQL/RabbitMQ,
  OnvifSim с миром Maryland, BACnetSim, `VmsBacnet` отдельным экземпляром на Node): артефакт
  Node собран реальным Site `VmsCfg`/`VmsMap` из PostgreSQL, содержал локальные реакции входа и
  панели и срез карты; после применения артефакта Site остановлен и все дальнейшие срабатывания
  шли без него (link-сессия поднята только на шаге reconnect).
- Вход: замыкание реле `loop` камеры OnvifSim → `Device/Trigger/DigitalInput` → факт в журнале
  входа Node → локальная тревога `sensor` и действие `retain_recording` (timeout 8 с) →
  `AlarmRecordingService` поставил lease в локальном `VmsCfg` → `video_srv` переключил поток в
  `continuous` и записал читаемый H.264 640×360 клип 8.1 с; `ReadArchiveTs` через `VmsFs` отдал
  те же 157352 байта, `ffprobe`/`ffmpeg` декодируют без ошибок. По истечении срока lease снят,
  сегмент закрыт, поток вернулся в `off` (штатный профиль). Повторное замыкание в окне cooldown
  15 с подняло локальную тревогу, но второго действия не создало (`reaction_action` осталось 2);
  после окна cooldown следующее срабатывание создало третье действие.
- ONVIF: реальное событие движения OnvifSim (`CellMotionDetector/Motion`) прошло
  `OnvifEventSubscriptionService` → `AcceptRetentionOperation` → `RetainEvent Success` и дало
  отдельный читаемый клип 11.2 с; после timeout поток вернулся в `off`.
- Панель: `BACnetSim` Smoke-101 → `FIRE_ALARM` → `VmsBacnet` `PanelZoneTransitions` →
  журнал входа Node → локальная пожарная тревога (`reaction_alarm`, key `fire:.../zone/1`) и
  действие подписки `device_state` → клип 9.1 с, прочитан через `VmsFs` и декодирован; сброс
  панели вернул зону в `NORM`, только он снял пожарную тревогу (latch), повторные снимки
  `NORM` новых переходов не дали.
- Reconnect: после остановки и возврата Site поднялась link-сессия 1; outbox `vmsreactions`
  доставил 86 накопленных изменений (`next_seq=acked_seq=86`, `outbound_change` пуст), проекция
  Site записала 86 строк `reaction_history` без дублей (`fact_key` уникальны). Свежие факты
  при живой сессии обновили `reaction_condition` камеры и зон панели; проекция подняла живую
  `sensor`-тревогу и `retention`, после размыкания входа `sensor` стала `returned`, retention
  закрылась автоматически; всего 130 строк истории при 130 уникальных `fact_key` и 4 локальных
  `reaction_action`. Подтверждение оператором и его отличимость от активной/истёкшей проверены
  на PostgreSQL (`AFreshLiveAlarmIsActiveThenReturnedAndAcknowledgedDistinctly`); через веб-API
  на стенде подтверждение не нажималось (web_vms/Keycloak в стенд не входили).
- Живая проверка нашла и исправила два дефекта:
  1. `LinkWebHost.IsAllowedLocalPath` на Node пускал только `vms.singleton.SingletonService`,
     поэтому локальные вызовы `vms.reactions.ReactionsService` от `VmsOnvif`/интеграций
     получали 404: переходы устройств не попадали в журнал, а `RetainEvent` не отправлялся.
     Разрешён префикс `/<vms.reactions.ReactionsService>/` для Node; добавлен
     `LinkWebHostRouteTests` (2/2).
  2. `NodeMapInputVersions.CollectAsync` проецировал размещённые устройства как
     `ValueTuple.Create(Id, ConfigRevision)`, и Npgsql не мог прочитать PostgreSQL `record`
     при сборке артефакта для Node с размещённым интеграционным устройством (панель). Проекция
     заменена на обычный тип; добавлен
     `MapSliceInputsIncludeDevicesOfIntegrationInstancesPlacedOnTheNode` (1/1).
- Остаётся по приёмке §3: подтверждение через веб-API и проверки неподдерживаемой подписки
  через GUI на живом стенде не выполнялись (покрыты Postgres-тестами); первая половина приёмки
  §1 (ночь/DST/перезапуски и совмещение режимов на одной камере) по-прежнему открыта.

**2027-01-02, приёмка §1 (автоматические проверки) и четыре потока на камере.**
- `RecordingScheduleServiceTests` (VmsSingleton) переведён на настоящий `RecordingScheduleEvaluator`
  (исходник подключён в тестовый проект) с ручными часами и поддельным `VmsCfg` по расписанию:
  ночное окно через полночь с lead-in; весенний перевод часов (окно 01:00–04:00 остаётся открытым
  без ложной границы, закрывается в 04:00 по местному времени) и граница внутри пропущенного
  часа (02:30–03:30: реальная смена в 03:00 EDT, потолок сна 60 с ловит её, хотя расчётная
  граница — 03:30); осенний повтор часа (окно 05:00–09:00 UTC, закрытие 04:00 EST после
  повтора); скачок стенных часов вперёд через границу и откат назад (состояние объявляется
  заново); поздний тик после пропущенного сигнала и скачок через всё окно без нетто-изменения;
  отказ публикации и повтор после перезапуска; снятие камеры с расписания; смена снимка
  расписаний (сокращение/расширение окна, потеря и возврат назначения без дубля перехода);
  перезапуск между каждым шагом. 11/11.
- `AlarmOverrideExpiryServiceTests` (VmsSingleton): откат часов не воскрешает снятый lease,
  перевод часов через дедлайн срабатывает один раз; абсолютный UTC-дедлайн через полночь и
  весенний DST (строгое `<` на самой границе); параллельное продление во время sweep (CAS не
  снимает продлённый lease, следующий sweep после нового срока объявляет один раз); новый lease
  после истечения не теряется от старого подтверждения и получает новое поколение; отказ
  публикации и ack, повтор после перезапуска; восстановление активных lease и повтор при
  перезапуске между шагами; смена снимка заменяет восстановленный набор активных lease. 9/9.
- `RetainEventIdempotencyPostgresTests`: дедлайн эпизода в абсолютном UTC через местную полночь и
  DST; смена снимка политики между фактами (открытый эпизод сохраняет своё окно, новое задание
  несёт ревизии назначения и ручных override нового факта, новый эпизод берёт новое окно);
  параллельные продления разными ключами сходятся в один эпизод с максимальным сроком и одним
  ожидающим заданием; параллельные дубли одного ключа применяются один раз; новое срабатывание
  после истечения открывает новый эпизод, старое задание закрывается как `expired` без вызова
  исполнителя; потерянный ответ после commit восстанавливается после перезапуска тем же
  `delivery_key` без дубля эпизода и уведомления. 10/10 вместе с прежними.
- `SensorAlarmTests` (VmsMap): пропущенный переход чинится снимком после перезапуска, повтор
  снимка после ещё одного перезапуска не плодит тревогу и событие; смена снимка настроек
  (`trigger_on`) возвращает тревогу, которая больше не держится, и поднимает по новому
  триггеру после перезапуска; неизвестный контакт не снимает живую тревогу через перезапуск.
  Временных окон у правила датчика нет, поэтому ночь/DST/часы проверены в расписаниях,
  истечении override и эпизодах удержания. 17/17.
- Одна камера с четырьмя потоками: `CameraConfigEventsPostgresTests.OneCameraCombinesOffManualPrealarmAndContinuousStreamsUnderAnAlarm`
  — выключенный поток (базовый off) получает alarm lease и становится continuous 60 с, затем
  возвращается в off по истечении; ручной override (prealarm 15 с) не вытесняется; базовый
  prealarm (20 с) и continuous (60 с) остаются в своих режимах; активный lease ровно один и
  только на выключенном потоке. `AlarmRecordingJobPostgresTests.OneCameraAppliesTheAlarmDecisionPerStreamLeavingManualPrealarmAndContinuousAlone`
  — исполнитель получает по каждому из четырёх потоков своё решение и длину сегмента.
  `ConcurrentExtensionAndExpiryNeverLeaveTheRenewedLeaseCleared` — реальная гонка
  `ActivateAlarmOverride` и `ExpireAlarmOverrides` (10 итераций): продлённый lease никогда не
  остаётся снятым. Проверено: VmsSingleton.Tests 19/19, VmsMap.Tests `SensorAlarmTests` 17/17,
  VmsFs.Tests 17/17 (`RetainEventIdempotencyPostgresTests` + `AlarmRecordingJobPostgresTests`),
  VmsCfg.Tests `CameraConfigEventsPostgresTests` 20/20.
- Остаётся для закрытия приёмки §1: живая проверка четырёх потоков одной камеры с реальными
  клипами на стенде (режимы проверены юнит/Postgres-тестами); приёмка §3 — подтверждение
  тревоги через веб-API/GUI и неподдерживаемая локальная подписка через живой GUI.

**2027-01-02, живая проверка четырёх потоков одной камеры (приёмка §1).**
- Стенд `../plan47e-live`: Node `ta2` с артефактом генерации 28, Site остановлен. Одна камера
  `live camera` с четырьмя потоками на один RTSP OnvifSim: `main` — базовый профиль Recording Off;
  `manual` — базовый off и ручной override Pre-alarm (сегмент 5 с); `prealarm` — базовый
  Pre-alarm 15s; `continuous` — базовый Continuous (60 с).
- При запуске `video_srv` подключил все четыре RTSP-потока; сегменты открывали только `manual`,
  `prealarm` и `continuous`, `main` не писал.
- Реальное событие ONVIF `CellMotionDetector/Motion` 16:20:30.487–16:20:51.027 (lease до
  16:20:56.027): `AlarmRecordingService` создал задание и поставил lease только на выключенный
  `main`; `video_srv` обновил состояние по каждому потоку: `main` → `continuous`, `manual` →
  `prealarm`, `prealarm` → `prealarm`, `continuous` → `continuous`. Ручной override, prealarm и
  continuous потоки тревогой не вытеснялись и писали непрерывно. По истечении срока
  `camera-runtime-changed` снял lease `main` (`alarm_override_until` пуст), сегмент `main`
  закрыт в 16:20:56.260, поток вернулся в `off` (новых сегментов и открытых клипов `main` нет).
- Реальные клипы этого эпизода прочитаны через `FsService.ReadArchiveTs` (`fs-read` драйвера
  стенда), размер и SHA-256 совпали с файлами на диске, все декодированы `ffprobe`/`ffmpeg -f
  null -` без ошибок (H.264 640×360, 10 к/с):
  - `main` (alarm lease): 16:20:30.883–16:20:56.260, 25.38 с, 254 кадра, 542639 Б — один клип на
    весь эпизод;
  - `manual` (ручной override, сегмент 5 с): 16:20:30.882–16:20:36.851, 6.0 с, 60 кадров,
    113881 Б; соседние сегменты идут подряд по ~5.98 с;
  - `prealarm` (15 с): 16:20:35.864–16:20:51.850, 16.0 с, 160 кадров, 338370 Б; сегменты ~15 с;
  - `continuous` (60 с): 16:20:26.876–16:21:27.849, 61.0 с, 610 кадров, 1804800 Б — один сегмент
    перекрыл эпизод целиком.
- Более ранний одиночный эпизод 16:18:45–16:19:02 дал то же соответствие режимов и клипов
  (`main` 17.5 с / 175 кадров, `manual` 6 с / 60, `prealarm` 16 с / 160, `continuous` 61 с /
  610) и те же совпадения SHA-256. Приёмка §1 закрыта. Остаётся по приёмке §3: подтверждение
  тревоги через веб-API и неподдерживаемая локальная подписка через живой GUI (покрыты
  Postgres-тестами, но не живым UI).

**2027-01-02, живые проверки приёмки §3 через веб-API и GUI (закрытие §3).**
- Стенд `../plan47e-live` поднят целиком с Site (`web_vms`, Keycloak `tavms-ta1`, VmsMap,
  VmsSingleton, VmsCfg) и Node `ta2`, OnvifSim Maryland. Образ `treealarm/web_vms:latest` был
  собран до коммитов §3.3 и не отдавал `executionScope`/`executionDetail`; пересобран из текущей
  ветки (старый сохранён тегом `treealarm/web_vms:before-47e-live`), после чего API и GUI
  показывают область исполнения. Вход в GUI — `admin` с паролем realm из
  `secrets/keycloak-realm-admin.password`.
- Подтверждение тревоги через веб-API (`POST /api/map/alarms`, `GET /api/map/alarms/{id}`,
  `POST /api/map/alarms/{id}/acknowledge`). Замыкание входа `loop` через OnvifSim дало живую
  `sensor`-тревогу на `Door`: статус `active`, `conditionActive=true`, `ackRequiresComment=true`;
  подтверждение без комментария отклонено `409` («the condition is active and the node is armed;
  a comment is required»), с комментарием — `200`, статус `acknowledged`, `acknowledgedBy=admin`,
  `ackComment` сохранён, условие осталось активным. После размыкания входа тревога закрылась:
  `closed`, `closeReason=returned_to_normal`, `closedBy=admin`. Второй цикл (после cooldown 15 с:
  замыкание → размыкание без подтверждения) дал отдельную тревогу со статусом `returned` и
  `clearedAt`; retention-тревоги в закрытой ветке — `closed` с
  `auto_returned_to_normal`. Активная, истёкшая (снятое условие) и подтверждённая тревоги
  различимы по статусу, полям подтверждения и закрытия.
- Неподдерживаемая локальная подписка через живой GUI. Через веб-API сохранена подписка
  `Door relay action` (`sensor` по закрытию входа → действие `set_relay` на лампу): API вернул
  `executionScope=site_only`, `executionDetail=non_local_action`. В браузере (Playwright,
  `/admin/event-routing`) список показывает `Door relay action · Site only` рядом с
  `Door alarm · Local · node vms` и `Panel fire alarm · Local · node vms`; в карточке —
  `Execution scope: Site only — An action can only run on the Site`. После применения артефакта
  Node `node_local_reaction_state` по-прежнему содержит только две поддерживаемые локальные
  подписки и не содержит `Door relay action`.
- Живая проверка нашла дефект: сохранение/удаление подписки не увеличивало декларативную
  генерацию узлов, поэтому артефакт Node с скомпилированными `local_reactions` не обновлялся, а
  Site пропускает `local`-подписки — новая локальная подписка не исполнялась бы нигде до другой
  смены конфигурации. Добавлена миграция `0005_event_subscription_generation.sql` (триггеры на
  `event_subscriptions` и `subscription_actions` поднимают генерацию всех узлов
  `media_server_node` в той же транзакции) и тест
  `NodeConfigGenerationPostgresTests.EventSubscriptionWritesBumpEveryNodeThroughTheLocalReactionArtifact`.
  Проверено: `NodeConfigGenerationPostgresTests` 6/6 и `NodeConfigArtifactPostgresTests` 12/12 на
  PostgreSQL (`ta_cfg_test_47e_ack`); на стенде после пересборки и перезапуска `VmsCfg` сохранение
  подписки подняло генерацию 32→35, Node применил артефакт 35, набор локальных правил остался
  прежним (две поддерживаемые подписки).
- Приёмка §3 закрыта полностью. Стенд остановлен; dev-инфраструктура оставлена.
