# 36 — Терминология английского интерфейса и порядок в словарях i18n

**Начат 2026-12-18. Закрыт 2026-12-18.** Ветки этапов: `ui-terminology-m1`, `-m2`, …

Повод — аудит английского и русского словарей `dotnet/web/web_srv.client/src/i18n/locales/`
(русский перевод не меняется по смыслу, британский предмет — английские термины самого продукта
ta_vms). Аудит дал два класса находок: (а) английские формулировки, которые неточно называют
сущность (`Media Routers`, `Storages`, `On guard`), и (б) вопросы к предметной модели — что
именно в интерфейсе означают `Monitor`, `Video wall`, `Node`, `Device`, `Object`, `Space`,
`Part`, `Alarm`/`Event`, `Guard`/`Arming`, `analytics watch`. Массовую замену терминов без
утверждённого глоссария план не начинает.

## 1. Что проверено (2026-12-18)

Факты по словарям `src/i18n/locales/{en,ru,de,es,zh}/translation.json`:

| Локаль | Ключей | Расхождение с `en` |
|---|---|---|
| `en` | 1981 | — |
| `ru` | 1995 | +14: только формы `_few`/`_many` (`events.count_*`, `forensic.*Count_*`, `monitors.cameras_*`, `schedule.windowCount_*`, `wall.noAnswerCount_*`) |
| `de` | 1981 | 0 |
| `es` | 1981 | 0 |
| `zh` | 1974 | −7: нет форм `_one`; для `zh` это верно (CLDR-категория только `other`) |

- Дублирующихся JSON-ключей нет ни в одной локали.
- Совпадающих значений в `en` — 184 группы; большинство намеренные (`Name`, `Camera`,
  `Refresh`, `Add`, названия разделов в меню и заголовке). Правило «одно слово в двух местах —
  повод объединить» не применяется.
- Теста паритета ключей между локалями нет; `d4Keys.test.ts` проверяет только обязательный
  набор D4, `languages.test.ts` — выбор языка.
- Подтверждено по исходникам React-компонентов (grep по `src` без `locales`):
  - `nav.forensic` — **0 использований** (мёртвый ключ);
  - `forensic.openPlayback` — **0 использований** (мёртвый ключ);
  - `nav.objectFindings` — 1 (`navGroups.ts:155`), `forensic.findingsTitle` — 1
    (`ForensicSearchTab.tsx:388`);
  - `nav.videoWalls` — **0 использований**;
  - `wall.openOnMonitor` — 2 (`OpenCameraInPlayback.tsx`, `EventOpenInPlayback.tsx`);
  - `onvifSubs.noCamerasWithOnvif`, `onvifSettings.noCamerasWithOnvif`,
    `edge.noOnvifCameras` — по 1 в разных компонентах;
  - `control.guardOn`/`guardOff` — через `control/guardState.ts:42-43`; при этом предметная
    модель и документация (`docs/maps/control.md`) говорят `arm`/`disarm`/`armed`/`inherit`,
    а в интерфейсе параллельно живут `objectSettings.arming`, `eventRouting.armed*` и
    «guard»-словарь (`control.guard*`, `cameraCard.guard*`, `onvifSettings.deviceIoGuard*`).
- Ключи вида `deviceKind.*`, `deviceObject.*`, `command.*`, `events.kind.*`, `events.value.*`
  приходят из бэкенда (манифесты интеграций, дескрипторы), поэтому аудит использований обязан
  искать строки-ключи по всему репозиторию, а не только в `src/`.

## 2. Цель и границы

Цель:

1. Утвердить глоссарий основных сущностей интерфейса и записать его по-английски в
   `docs/ui-glossary.md` рядом с архитектурными документами (и сослаться на него из
   `docs/README.md`).
2. Привести английские строки к утверждённому глоссарию и обычному английскому.
3. Навести порядок в ключах: удалить мёртвые, развести значения, которые сейчас совпадают
   у разных состояний, объединить только настоящие дубли; закрепить паритет локалей тестом.

Не входит:

- переименование сущностей в коде, proto, таблицах, API-путях и логах — меняется только текст
  интерфейса (и, где это оправдано, ключи `translation.json`);
- переделка русского перевода как такового (русские строки правятся только вслед за сменой
  английского термина, остальные локали — тоже);
- переезд на другую библиотеку i18n и изменение набора языков.

## 3. Глоссарий: решения для оператора (M1)

До правок оператор утверждает таблицу. Ниже — предлагаемые термины, выведенные из
`docs/architecture/device-model.md`, `docs/maps/control.md`, `docs/maps/devices.md`,
`docs/maps/states-and-alarms.md`; там, где код и документация расходятся с интерфейсом,
вариант предложен в пользу модели.

| Сущность | Предложение для интерфейса | На что опирается / вопрос |
|---|---|---|
| MediaMTX server | **Media server** (не router) | в CLAUDE.md это «MediaMTX servers», медиасервер; `Media Routers` — ошибка сущности |
| Хранилище записей | **Storage** (неисчисляемое; «No storage configured») | в английском `storage` как система хранения обычно uncountable |
| Устройство | **Device** | ядро модели: всё, что создаётся/включается, любого вида |
| Часть устройства | **Part** | `docs/maps/control.md`: строка — устройство или его часть (`part_kind`) |
| Узел развёртывания | **Node** (deployment node только где нужно различить) | `nodes.*`, узлы в Deployment; проверить, что «node» дерева карты и «node» развёртывания не смешаны в одном разделе |
| Пространство карты | **Space** | `docs/maps-and-plans.md`: зоны, этажи, вложенные планы |
| Объект карты | **Object** (узел дерева: space, device, part, diagram, …) | но обнаруженный видеоаналитикой объект — **Detection**, не Object: проверить `forensic`, `maps/tracks` |
| Операторский экран наблюдения | **Monitor** или **Video wall** — выбрать одно; второе оставить для отличия | сейчас `monitors` — админская сохранённая раскладка («board», «layout», «camera pool»), а `wall` — операторская стена live/playback. Вопрос: «Monitor» = сохранённая раскладка на стену, «Video wall» = операторская стена, или наоборот |
| Тревога / событие | **Alarm** / **Event** | `alarms` — состояние с подтверждением и кольцами; `events` — журнал и маршрутизация. Проверить, что слова не подменяют друг друга в `eventRouting` и `operator.tab.alarms` |
| Охранный режим | **Armed / Disarmed / Inherited**, действие **Arm / Disarm**; `Guard` — только если это название раздела/механизма | модель уже armed/disarmed/inherit (`objectSettings`, `eventRouting`, `docs/maps/control.md`); `On guard`/`Not on guard` в английском интерфейсе охранных систем нетипичны |
| Настройка аналитики | **Analytics rule** (не watch) | `analytics.*`: `watch` — внутреннее слово; заменить на rule/configuration после решения |
| Интеграция | **Integration** | `device-model.md`: интеграция + экземпляр |
| Экземпляр интеграции | **Instance** | `devices.instance.*` |
| Находки поиска | **Search results** или **Found objects** | `nav.objectFindings`, `forensic.findingsTitle`; «object findings» неестественно; зависит от решения по Object/Detection |
| Раскладка расследования | **Investigation board** | уже в `monitors.newBoard`, `boardHint`; закрепить или заменить |

Вопросы, на которые M1 ждёт ответа явно, и **решения от 2026-12-18** (после проверки модели):

1. **Monitor vs Video wall.** Оператор предложил рабочую гипотезу двух сущностей; проверка
   модели её не подтвердила: `MonitorDto` — одна сущность (`MonitorKind = 'wall' |
   'investigation'`), оба вида — сохранённые раскладки (`MonitorsView.tsx:55-58`,
   `docs/maps/demo.md:123`: стена `UMD DC` — это monitor вида `wall`). Отдельного «комплекса
   из нескольких мониторов» в модели нет. Решение: **Monitor** — единственный термин для
   сущности (общий monitor и board расследования); **Video wall** отдельной сущностью не
   объявляется, в подписях не используется; карточка оператора — **Investigation board**.
   Если оператор всё же захочет разделить понятия, это будет изменение модели, а не словаря.
2. **Guard vs Armed.** Решение: в интерфейсе **Armed / Disarmed / Arm / Disarm /
   Inherited**; `Guard` остаётся только названием механизма или заголовком раздела.
3. **Analytics watch.** Проверена сущность: `AnalyticsWatch` (`proto/vms_cfg.proto:839`) —
   настройка обнаружения на камеру (классы, порог, FPS, таймаут, embeddings), без условия и
   действия, то есть не «rule». Решение: **Analytics configuration** (не `rule`, не `watch`);
   имя в бэкенде не меняется.
4. **Object vs Detection.** Решение: **Object** — только узел дерева карты; обнаруженное
   аналитикой — **Detection** (трек — несколько detection'ов). `docs/maps/tracks.md` называет
   это «moving object», в UI — Detection.
5. **Node.** Проверка модели: пользователь действительно может спутать две вещи. **Node** —
   машина распределённой установки (`docs/architecture/distributed.md`); в Deployment UI сейчас
   смешаны «Servers» (заголовок) и «node» (тексты). Решение: машина развёртывания — **Node**
   везде (Deployment — «Nodes», не «Servers», чтобы не путать с Media server). Элемент дерева
   карты — **Object**; страница `nav.nodes` остаётся **Logical tree**. «Deployment node» не
   вводится.
6. **Storage.** Решение: раздел — **Storage**; конкретное хранилище — **Storage location**;
   текст пустого списка — `No storage configured` / `No storage locations configured`.
7. **Object findings.** Решение: раздел — **Object search**, заголовок результатов —
   **Search results** (результаты — сгруппированные появления трекинга по камерам,
   `ForensicSearchTab.tsx`, `groupMatches`).
8. **MediaMTX, Part, Space, Device, Alarm/Event, Integration/Instance, Investigation board**
   — приняты как в таблице выше, без изменений.

Результат M1: [`docs/ui-glossary.md`](../../ui-glossary.md) (по-английски) с термином,
определением, местом в модели и списком запрещённых в UI синонимов; строка в
`docs/README.md` добавлена. Ключи не менялись.

## 4. Этапы

### M1 — Глоссарий (решение оператора)

- [x] Ответить на пять вопросов §3, утвердить таблицу.
- [x] Написать `docs/ui-glossary.md`; добавить его в `docs/README.md`.
- [x] Зафиксировать в плане решения и дату.

Ветка: `ui-terminology-m1` (только docs). Закрыт 2026-12-18.

### M2 — Аудит использований ключей

- [x] Одноразовым скриптом пройти весь репозиторий (исключая `node_modules`, `obj`, `bin`,
      `dist`, `build`, `docs`): литералы ключей, шаблонные префиксы (`t(\`prefix.${x}\`)`,
      `` `ptzCalibration.method_${m}` ``), конкатенацию, `titleKey`/`title_key` в манифестах
      (`*.yml`) и тестах, плюральные формы (`_one`/`_other`/…). Скрипт одноразовый: в
      `scripts/` его не добавляли — это аудит, а не постоянная проверка.
- [x] Отделить **динамические семейства**: 30 префиксов в `src/` (`alarms.severity.`,
      `cameraCard.liveStatus.`, `diagramEditor.` и др., полный список ниже) + ключи из
      манифестов интеграций (`integration.onvif`, `integration.bacnet`, `deviceKind.*`,
      `deviceObject.*`, `command.*` — `*/manifest.yml`). Все остальные неподтверждённые
      префиксы и выдуманные семейства в классификацию не попали.
- [x] Группы одинаковых значений в `en` — 170 после чистки; разобраны: подавляющая часть —
      нормальные повторы одного слова в разных контекстах (`Name`, `Camera`, `Refresh`,
      `nav.X` + `X.title`). Кандидаты на `merge`/`split` — §Приложение A.2.
- [x] Проверка обратной стороны: все `t('...')`/`labelKey`-литералы в `src/` есть в `en`
      (0 отсутствующих).
- [x] Удалить подтверждённые мёртвые ключи из всех пяти локалей: **87 баз (88 плоских форм,
      включая плюральное `forensic.resultCount`)**. После удаления `en` — 1893 ключа,
      `ru` — 1907 (+14 плюральных форм), `de`/`es` — 1893, `zh` — 1887 (−6 `_one`-форм, для
      `zh` верно). `vitest`: 48 файлов / 403 теста — проходят.

**Приложение A. Результат аудита**

A.1. Мёртвые ключи (удалены из `en`, `ru`, `de`, `es`, `zh`), по пространствам:

| Пространство | Ключи (базовые) |
|---|---|
| `alarms` | `cannotAcknowledge` |
| `archive` | `cameraAlarm` |
| `auth` | `password` |
| `cameraControl` | `hide`, `listTitle`, `newCameraOn`, `newStreamOn`, `selectHint`, `serverHint`, `showControls` |
| `cameras` | `cameraId`, `cameraLabel`, `onvifEventsEnabled` |
| `control` | `allSpaces`, `guardPending`, `space` |
| `entityState` | `entityId`, `title` |
| `events` | `camId` |
| `forensic` | `hint`, `imageProbeUnavailable`, `openFromObject`, `openPlayback`, `resultCount` (+`_one`/`_other`), `title` |
| `fsActivity` | `retainedChip` |
| `gaps` | `alreadyComplete`, `nothingOnCamera`, `refillFailed` |
| `integrations` | `integration`, `loadError` |
| `logs` | `source` |
| `maps` | `alarmEnded`, `alarmNow`, `alarmSince`, `alarmsHint`, `cameras`, `camerasHint`, `devices.input`, `devices.relay`, `devicesHint`, `editor.nodeInTree`, `inside`, `noCamerasHereOperator`, `noLive`, `node.enter`, `node.enterHint`, `openInMonitor`, `states.tab`, `status.disabled`, `status.live`, `status.quiet`, `status.recording`, `tree.tab`, `viewAlarm`, `viewLive` |
| `monitors` | `cameraPool` |
| `nav` | `control`, `forensic`, `groups.map`, `logs`, `map`, `videoWalls` |
| `onvifFilters` | `noCameraSelected`, `tabSetup` |
| `onvifSettings` | `encoding` |
| `serverSetup` | `cameraId`, `changeParent`, `hide`, `ip`, `mediaServers`, `noServer`, `parentChanged`, `path`, `port`, `refreshList`, `selectServer`, `server`, `setup`, `show`, `title` |
| `slaveBinding` | `title` |
| `storage` | `gbReserved` |
| `wall` | `jumpedToLastArchive`, `noDayWithArchive`, `noEvents`, `snapshot` |

Отдельно: `serverSetup.*` и `cameraControl.*` — остатки прежней панели настройки камер; `maps.devices.input/relay` заменены на `control.kindLabel.*`; `maps.alarms*`/`maps.status.*` — прежняя отрисовка тревог и статусов.

A.2. Вердикты по совпадающим значениям, требующим действия:

| Группа | Вердикт | Действие (M5) |
|---|---|---|
| `cameraCard.liveStatus.noStream` / `noSignal` (оба «No video stream») | **split** | разные состояния: «No stream configured» / «No video signal» |
| `forensic.openPlayback` / `wall.openOnMonitor` (оба «Open in playback») | `forensic.*` — **dead**, удалён; `wall.openOnMonitor` — keep | дублирующего ключа больше нет; переименование ключа в `common.openInPlayback` — отдельно, по желанию |
| `onvifSubs.noCamerasWithOnvif`, `onvifSettings.noCamerasWithOnvif`, `edge.noOnvifCameras` | **merge** (одна фраза, один смысл, три панели) | один общий ключ `common.noCamerasWithOnvif` (или оставить три — решить в M5) |
| `nav.*` + `X.title`, `monitors.editMonitor`/`editTitle`, `events.param.*`/`events.prop.*` и остальные 166 групп | **keep** | не объединять: разные контексты/роли (меню и заголовок, кнопка и диалог, имя события и параметр) |
| `maps.standsIn` / `nodes.standsIn` | **keep** (одинаковый текст, разные места) | менять текст согласованно в M3 («Located in {{name}}») |

A.3. Динамические семейства, которые нельзя удалять по grep-аудиту:
`alarms.severity.`, `alarms.source.`, `alarms.status.`, `analytics.class.`, `analytics.source.`,
`auth.changePassword.errors.`, `cameraCard.liveStatus.`, `cameraCard.notReady.`,
`control.kindLabel.`, `devices.field.`, `devices.instance.managedBy.`, `devices.instance.status.`,
`devices.status.`, `diagramEditor.`, `edge.state.`, `events.kind.`, `gaps.cause.`, `gaps.state.`,
`gaps.window.`, `integration.` (манифесты), `integrations.health.`, `maps.node.kind.`,
`maps.tracks.kind.`, `objectSettings.`, `onvifFilters.topicPresets.`, `operator.group.state.`,
`operator.group.type.`, `ptzCalibration.direction.`, `ptzCalibration.method_`, `rights.action.`;
из манифестов — `deviceKind.*`, `deviceObject.*`, `command.*`.

### M3 — Однозначные исправления английского текста

Правки значений во всех пяти локалях (для `de`, `es`, `zh` — перевод по смыслу, не копия `en`):

| Ключи | Сейчас | Станет |
|---|---|---|
| `nav.mediaMtx`, `mediaMtx.title` | Media Routers | Media servers |
| `cameras.mediaMtxServer` | Media Router | Media server |
| `mediaMtx.addServer`, `newServer`, `deleteServer`, `noServers`, `selectHint`, `confirmDeleteServer*`, `nodeServerIdHelper` | router/routers | server/servers (уточнить падеж/число по фразе) |
| `nav.storages`, `storage.title` | Storages | Storage |
| `storage.noStorages`, `storageControl.noStorages` | No storages configured / assigned | No storage configured / No storage assigned |
| `nodes.standsIn`, `maps.standsIn` | Stands in {{name}} | Located in {{name}} |
| `eventRouting.sourceFilter` | Source selector | Source filter |
| `devices.tree.addNode` | Add node in Deployment | Add node to deployment |
| `devices.instance.placementHint` | The deployment machine that applies this instance. | The machine in the deployment that applies this instance. (или «Deployment node …» по M1) |
| `deployment.mediaMtx` | Own MediaMTX | Local MediaMTX (или Self-hosted MediaMTX — по M1) |
| `nodes.replica` | view of {{name}} | Representation of {{name}} |
| `cameras.geoFromDeviceHelper` | its survey and calibration | its positioning and calibration |
| `objectSettings.viaZone` | via zone | Inherited from zone |
| `nodes.results` | {{count}} match(es), fetched from the server | плюральные формы `_one`/`_other` («{{count}} match fetched…»), как уже сделано для `monitors.cameras_*` |
| `recording.prealarm` | Pre-alarm | Pre-alarm recording |
| `control.guardOn`, `guardOff` | On guard / Not on guard | Armed / Disarmed (если M1 не оставит Guard) |

Проверка M3: `npm test` (vitest) в `dotnet/web/web_srv.client`; поиск оставшихся `router`,
`Storages`, `Stands in`, `match(es)` в `en`-словаре.

**Выполнен 2026-12-18**, ветка `ui-terminology-m3`: все строки таблицы обновлены в пяти
локалях; `nodes.results` заменён плюральными формами (`en`/`de`/`es` — `_one`/`_other`,
`ru` — `_one`/`_few`/`_many`/`_other`, `zh` — `_other`). Заодно удалены оставшиеся в `ru`
формы мёртвого `forensic.resultCount_few/_many`. Проверка: `en`-словарь больше не содержит
`router`, `Storages`, `Stands in`, `match(es)`; `vitest` — 48 файлов / 403 теста проходят.
Остальные `On guard`/`Not on guard` (`control.guardOnInherited`, `onvifSettings.deviceIoGuard*`,
`maps.alarmsUnguarded`) — предмет M4.

### M4 — Термины по решению M1 (глобальная замена)

Для каждого принятого решения — отдельный коммит, чтобы откат не задевал соседние:

- [x] **Arming/Guard**: все `guard`-значения (`control.guard*`, `cameraCard.guard*`,
      `onvifSettings.deviceIoGuard*`, `maps.alarmsUnguarded*`, `control.spaceGuardHint`,
      `control.guardNotArmable`) привести к Armed/Disarmed/Arm/Disarm/Inherited; проверить, что
      `objectSettings` и `eventRouting` уже называют то же самое и не появилось двух слов для одного
      режима. Ключи можно не переименовывать в этом же коммите; переименование ключей — отдельно,
      если оператор захочет (`control.guardOn` → `control.armed`, только если это не ломает
      динамические ссылки — здесь они статические).
- [x] **Analytics watch → Analytics configuration**: значения `analytics.*` (`noWatches`,
      `addWatch`, `newWatch`, `deleteWatch`, `confirmDeleteWatch*`, `selectHint`, `invalidWatch`) и
      заголовок панели; проверить `AnalyticsWatchesPanel.tsx` на подписи, не идущие через i18n.
- [x] **Monitor / Video wall**: оставить один термин **Monitor**; `nav.videoWalls` удалить
      (мёртвый); `board` в секции `monitors.*` — только для kind `investigation`
      (**Investigation board**); стену в demo-подписях назвать Monitor (или переформулировать без
      «Video wall»).
- [x] **Object findings → Object search / Search results**: `nav.objectFindings` = Object search,
      `forensic.findingsTitle` = Search results; `nav.forensic` удалить (мёртвый).
- [x] **Node / Object**: Deployment — `deployment.title` «Nodes», `selectHint`/`removeNode`/
      `notDistributed`/`newNodeHelper` — node вместо server; `deployment.serverId` остаётся
      «Media server». `nav.nodes` = «Logical tree» (элементы — Object).
- [x] **Space / Part / Device / Alarm / Event**: пройти словарь по секциям на смешение
      (`deployment`, `devices`, `maps`, `nodes`, `control`, `eventRouting`, `operator`), исправлять
      только явные расхождения с глоссарием.

**Выполнен 2026-12-18**, ветка `ui-terminology-m4`. Коммиты: `271bc0a7` (Arming/Guard),
`f4646d53` (Analytics configuration), `93d9f7f1` (Monitor вместо Video wall), `22590da8`
(Object search / Search results, Detection в Object search), `38667f14` (Node для машин
развёртывания, Object для элементов дерева карты, Media server в подписях), `1f8f6429` (Storage
locations, Integration вместо adapter, located вместо stands in), `c77bfad5` (испанские
формулировки arming). `nav.forensic` и `nav.videoWalls` уже удалены в M2. Дополнительно в
Logic tree и map-editor элементам дерева возвращено слово Object (`nodes.pick`,
`nodes.partHint`, `maps.objectOnItsTab`, `maps.editor.tabNodes/nodesHint/zoomNeedsShape/
moveToHint`, `maps.dictionaries.levelsHint`, `rights.*`, `alarms.blocked.noRight`,
`events.cameraHasNoNodes`, `devices.commands.noNode`), `cameras.server` → Node, а подписи
MediaMTX-сервера в карточке камеры и палитре карты — Media server. Проверка: `vitest` — 48
файлов / 403 теста проходят; в `en` нет `guard`, `router`, `storages`, `stands in`, `match(es)`,
`video wall`, `adapter`; паритет локалей сохранён (`en` 1894, `ru` 1908, `de`/`es` 1894,
`zh` 1887).

### M5 — Дубли и разделение значений

- [x] `cameraCard.liveStatus.noStream` / `noSignal`: сейчас оба «No video stream» при разных
      подсказках. Развести: «No stream configured» и «No video signal» (все локали).
- [x] `forensic.openPlayback` (мёртвый) и `wall.openOnMonitor` — оставить один ключ
      (`wall.openOnMonitor` используется; либо переименовать в общий `common.openInPlayback` после
      M2). Проверить, одно ли это действие по смыслу двух компонентов.
- [x] `onvifSubs.noCamerasWithOnvif`, `onvifSettings.noCamerasWithOnvif`,
      `edge.noOnvifCameras`: две первые строки совпадают буквально, третья отличается артиклем.
      Решить, общий ли это текст; при объединении — один ключ (например
      `common.noCamerasWithOnvif`), если контексты не требуют разных подсказок.
- [x] Повторения вида `nav.X` + `X.title` (monitors, storages, analytics) — **не трогать**:
      это нормальное совпадение названия в меню и заголовке.

**Выполнен 2026-12-18**, ветка `ui-terminology-m5`. Коммиты: `09a94f1e` (разделение
`noStream` — «No stream configured» / `noSignal` — «No video signal» во всех пяти локалях),
`ced96e63` (общий ключ `common.noCamerasWithOnvif`: три прежних ключа
`onvifSubs.noCamerasWithOnvif`, `onvifSettings.noCamerasWithOnvif`, `edge.noOnvifCameras`
удалены, обращения в `OnvifSubscriptionsPanel.tsx`, `OnvifCameraSettingsPanel.tsx` и
`EdgeArchivePanel.tsx` переведены на общий ключ). По `wall.openOnMonitor`: `forensic.openPlayback`
уже удалён в M2, а оба оставшихся потребителя (`OpenCameraInPlayback.tsx`,
`EventOpenInPlayback.tsx`) открывают одно и то же меню назначения (новая доска расследования,
существующая доска или монитор со стеной), поэтому ключ один и остаётся под прежним именем;
переименование в `common.openInPlayback` не требуется. Пары `nav.X` + `X.title` оставлены как
есть. Проверка: `vitest` — 48 файлов / 403 теста проходят; ключей: `en` 1892, `ru` 1906
(+14 плюральных форм), `de`/`es` 1892, `zh` 1885 (−7 `_one`-форм); старых ключей в `src` не
осталось.

### M6 — Паритет локалей и тест

- [x] Привести `zh` к полному набору: недостающие `_one`-формы для `zh` не нужны, но тест
      должен это знать; для `ru` — `_few`/`_many` по правилам CLDR.
- [x] Добавить тест `i18n/localeParity.test.ts`: для каждого ключа всякой локали есть значение
      с учётом её плюральных категорий (`Intl.PluralRules`), нет ключей, которых нет в `en`
      (кроме известных форм `ru`), нет дублирующихся JSON-ключей.
- [x] Добавить при наличии желания тест «все ключи используются» с явным списком динамических
      семейств из M2 — иначе не вводить: ложные падения дороже пользы.

**Выполнен 2026-12-18**, ветка `ui-terminology-m6`. Коммиты: `eaa3edce` (испанские формы
`_many` для семи плюральных семейств), `52a6aa30` (тест `i18n/localeParity.test.ts`).
`zh` по-прежнему содержит только `_other`, `ru` — все четыре категории (`_one`/`_few`/`_many`/
`_other`), как и требуют CLDR-правила; менять их данные не пришлось. При этом `Intl.PluralRules`
для `es` в текущем ICU/CLDR возвращает категории `one`, `many`, `other`: `many` выбирается для
чисел, кратных миллиону, и без `_many` i18next на таком числе уходил бы в английский `_other`.
Поэтому в `es` добавлены семь форм `_many` («{{count}} de eventos» и т. п.). Тест проверяет для
каждой локали: отсутствие дубликатов JSON-ключей (сканер по сырому тексту, так как `JSON.parse`
молча оставляет последний дубль), непустое строковое значение каждого ключа и точное совпадение
набора ключей с набором из `en`, развёрнутым по плюральным категориям `Intl.PluralRules` этой
локали. Тест «все ключи используются» не добавлен: динамические семейства и ключи манифестов
интеграций дают ложные падения, а мёртвые ключи уже вычищены в M2. Проверка: `vitest` — 49
файлов / 418 тестов проходят; `tsc -b` без ошибок; ключей: `en` 1892, `ru` 1906,
`de` 1892, `es` 1899 (+7 `_many`), `zh` 1885.

### M7 — Проверка и закрытие

- [x] `npm test` и `npm run build` в `dotnet/web/web_srv.client`.
- [x] Точечная проверка экранов с затронутыми строками (админка MediaMTX, Storage, Analytics,
      Deployment; операторские Control/Archive/Forensic) — по необходимости, без полного
      Playwright-прогона.
- [x] Обновить `docs/ui-glossary.md` по итогам, отметить план закрытым, перенести в
      `docs/plans/archive/`, обновить `docs/plans/README.md` и `docs/README.md`.

**Выполнен 2026-12-18**, ветка `ui-terminology-m7`. `npm test` — 49 файлов / 421 тест
проходят; `npm run build` (`tsc -b && vite build`) — без ошибок. После ревью ветки исправлены
смысловые и языковые формулировки в пяти локалях (права доступа, подсказка MediaMTX, `Archive
track`, `Node` в размещении экземпляра, Storage location, Inherited, подсказки поиска) и в
`localeParity.test.ts` добавлена обработка специального суффикса i18next `_zero` с тестами;
`docs/ui-glossary.md` уточнён. По повторному ревью права доступа переведены на `permission`/
«права доступа», `Disarmed` унифицирован в немецком (`Unscharf`) и китайском (`已撤防`), а
русский фильтр — «Только для объектов, снятых с охраны». По итогам аудита локалей исправлены смысловые
ошибки в русских статусах экземпляров и `capabilities`, переведён `deployment` в подсказках
развёртывания, все заглушки `(s)`/`(n)` в строках с `{{count}}` заменены плюральными формами
девяти ключей, испанский переведён на единое обращение на «вы», уточнены подписи поиска,
ONVIF и `Built-in` в немецком и испанском. По финальному ревью исправлены грамматика
`maps.confirmRemoveSpace`, перевод `apply` в статусе экземпляра, испанская терминология
«cámara subordinada» и значения событий Armed/Disarmed в китайском. Точечная проверка на поднятом
dev-стеке и Vite через Playwright: `/admin/mediamtx`, `/admin/storages`, `/admin/analytics`,
`/admin/deployment`, `/operator/control`, `/operator/object-findings` во всех пяти локалях —
заголовки соответствуют словарям, сырых ключей в тексте нет (ошибки консоли — только фоновые
401/404 API, к i18n не относятся). `docs/ui-glossary.md` дополнен правилами о состояниях
видеопотока, общем тексте пустого списка ONVIF-камер и проверке локалей тестом. План перенесён
в `docs/plans/archive/36-ui-terminology.md`.

## 5. Риски и ограничения

- Смена **значений** в `translation.json` безопасна: на ключи могут ссылаться бэкенд и тесты,
  а значения — нет. Смена **имён ключей** опаснее: нужен поиск по всему репозиторию (включая
  манифесты интеграций и D4-тест), поэтому переименования идут только после M2.
- «Object» перегружен (узел дерева карты / объект наблюдения / «object findings»); пока M1 не
  развёл эти значения, `objectFindings` не трогается.
- Русский перевод не должен стать источником английского: правки `en` первичны, `ru`/`de`/`es`/
  `zh` следуют за ними.
- `d4Keys.test.ts` перечисляет обязательные ключи — при удалении/переименовании ключей из этого
  списка тест надо обновить в том же коммите.
