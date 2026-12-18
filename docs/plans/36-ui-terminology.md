# 36 — Терминология английского интерфейса и порядок в словарях i18n

**Начат 2026-12-18.** Ветки этапов: `ui-terminology-m1`, `-m2`, …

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

Результат M1: [`docs/ui-glossary.md`](../ui-glossary.md) (по-английски) с термином,
определением, местом в модели и списком запрещённых в UI синонимов; строка в
`docs/README.md` добавлена. Ключи не менялись.

## 4. Этапы

### M1 — Глоссарий (решение оператора)

- [x] Ответить на пять вопросов §3, утвердить таблицу.
- [x] Написать `docs/ui-glossary.md`; добавить его в `docs/README.md`.
- [x] Зафиксировать в плане решения и дату.

Ветка: `ui-terminology-m1` (только docs). Закрыт 2026-12-18.

### M2 — Аудит использований ключей

- [ ] Одноразовым скриптом (в план, не в коммит, либо как `scripts/audit-i18n.mjs` — решить по
      итогу) собрать:
  - ключи, на которые нет ссылок ни в `src/`, ни в бэкенде (`dotnet/`, `video_srv/`,
    `scripts/`, `tests/`): строковые литералы и шаблонные префиксы (`deviceKind.${kind}` и
    `t(\`...\`)`, `title_key` в манифестах/дескрипторах);
  - группы одинаковых значений в `en` и в каждой локали;
  - ключи, встречающиеся только в одной локали, с учётом плюральных форм.
- [ ] Отделить **динамические семейства**, которые нельзя объявлять мёртвыми: ключи, приходящие
      из бэкенда (`deviceKind.*`, `deviceObject.*`, `command.*`, `events.kind.*`,
      `events.value.*`, `events.param.*`, `events.prop.*`, `maps.node.kind.*`,
      `diagramEditor.*`-манифесты, `title_key` интеграций). Для каждого семейства — проверка по
      бэкенду, а не догадка.
- [ ] Результат — таблица в этом плане (или приложение): ключ → вердикт (`dead` / `dynamic` /
      `keep` / `merge` / `split`). Из подтверждённых мёртвых — удалить все пять локалей
      (`nav.forensic`, `forensic.openPlayback`, `nav.videoWalls` — уже подтверждены grep; остальные
      после скрипта).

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

### M4 — Термины по решению M1 (глобальная замена)

Для каждого принятого решения — отдельный коммит, чтобы откат не задевал соседние:

- **Arming/Guard**: все `guard`-значения (`control.guard*`, `cameraCard.guard*`,
  `onvifSettings.deviceIoGuard*`, `maps.alarmsUnguarded*`, `control.spaceGuardHint`,
  `control.guardNotArmable`) привести к Armed/Disarmed/Arm/Disarm/Inherited; проверить, что
  `objectSettings` и `eventRouting` уже называют то же самое и не появилось двух слов для одного
  режима. Ключи можно не переименовывать в этом же коммите; переименование ключей — отдельно,
  если оператор захочет (`control.guardOn` → `control.armed`, только если это не ломает
  динамические ссылки — здесь они статические).
- **Analytics watch → Analytics configuration**: значения `analytics.*` (`noWatches`,
  `addWatch`, `newWatch`, `deleteWatch`, `confirmDeleteWatch*`, `selectHint`, `invalidWatch`) и
  заголовок панели; проверить `AnalyticsWatchesPanel.tsx` на подписи, не идущие через i18n.
- **Monitor / Video wall**: оставить один термин **Monitor**; `nav.videoWalls` удалить
  (мёртвый); `board` в секции `monitors.*` — только для kind `investigation`
  (**Investigation board**); стену в demo-подписях назвать Monitor (или переформулировать без
  «Video wall»).
- **Object findings → Object search / Search results**: `nav.objectFindings` = Object search,
  `forensic.findingsTitle` = Search results; `nav.forensic` удалить (мёртвый).
- **Node / Object**: Deployment — `deployment.title` «Nodes», `selectHint`/`removeNode`/
  `notDistributed`/`newNodeHelper` — node вместо server; `deployment.serverId` остаётся
  «Media server». `nav.nodes` = «Logical tree» (элементы — Object).
- **Space / Part / Device / Alarm / Event**: пройти словарь по секциям на смешение
  (`deployment`, `devices`, `maps`, `nodes`, `control`, `eventRouting`, `operator`), исправлять
  только явные расхождения с глоссарием.

### M5 — Дубли и разделение значений

- [ ] `cameraCard.liveStatus.noStream` / `noSignal`: сейчас оба «No video stream» при разных
      подсказках. Развести: «No stream configured» и «No video signal» (все локали).
- [ ] `forensic.openPlayback` (мёртвый) и `wall.openOnMonitor` — оставить один ключ
      (`wall.openOnMonitor` используется; либо переименовать в общий `common.openInPlayback` после
      M2). Проверить, одно ли это действие по смыслу двух компонентов.
- [ ] `onvifSubs.noCamerasWithOnvif`, `onvifSettings.noCamerasWithOnvif`,
      `edge.noOnvifCameras`: две первые строки совпадают буквально, третья отличается артиклем.
      Решить, общий ли это текст; при объединении — один ключ (например
      `common.noCamerasWithOnvif`), если контексты не требуют разных подсказок.
- [ ] Повторения вида `nav.X` + `X.title` (monitors, storages, analytics) — **не трогать**:
      это нормальное совпадение названия в меню и заголовке.

### M6 — Паритет локалей и тест

- [ ] Привести `zh` к полному набору: недостающие `_one`-формы для `zh` не нужны, но тест
      должен это знать; для `ru` — `_few`/`_many` по правилам CLDR.
- [ ] Добавить тест `i18n/localeParity.test.ts`: для каждого ключа всякой локали есть значение
      с учётом её плюральных категорий (`Intl.PluralRules`), нет ключей, которых нет в `en`
      (кроме известных форм `ru`), нет дублирующихся JSON-ключей.
- [ ] Добавить при наличии желания тест «все ключи используются» с явным списком динамических
      семейств из M2 — иначе не вводить: ложные падения дороже пользы.

### M7 — Проверка и закрытие

- [ ] `npm test` и `npm run build` в `dotnet/web/web_srv.client`.
- [ ] Точечная проверка экранов с затронутыми строками (админка MediaMTX, Storage, Analytics,
      Deployment; операторские Control/Archive/Forensic) — по необходимости, без полного
      Playwright-прогона.
- [ ] Обновить `docs/ui-glossary.md` по итогам, отметить план закрытым, перенести в
      `docs/plans/archive/`, обновить `docs/plans/README.md` и `docs/README.md`.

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
