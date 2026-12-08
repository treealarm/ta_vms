# Права `control` и `view_live`: независимость и демо-сид

> Ветка `fix/rights-control-view-live` от `master` (`a74862f2`). **Закрыт 2026-12-04.**
> Закрывает `docs/future_plans/legacy/28-rights-control-view-live.md`.

## Контекст

UX-аудит 2026-11-27 (`docs/future_plans/legacy/27-ux-audit-web-frontend.md`, сценарий O6) нашёл на
демо-мире `umd-datacenter`: у оператора `operator1` с единственной ролью `user` пуст пульт
`/operator/control` («Nothing to control in this space. 0 shown») и пуста стена `UMD DC`.

Причина не в вёрстке. Демо-мир выдаёт роли `user`:

- `view` на `space/umd` (map1) — видеть карту и дерево;
- `control` на `space/building` (plan1) — управлять устройствами этажа.

Но нигде не выдаётся `view_live`, а именно им фильтруются строки пульта
(`ControlObjectQuery`, `RightActions.ViewLive`) и содержимое стены (`MonitorController.List`).
`control` даёт действия, `view_live` — право видеть живое состояние. Демо-мир обещает сценарий,
для которого нужны оба, но выдаёт только одно.

**Решение (согласовано с пользователем): права независимы.** `control` — право записи (охрана,
реле), `view_live` — право чтения (живое состояние, строки пульта, ячейки стены). Одно не влечёт
другое. Так было в старом camera ACL (пять независимых флагов, которые `RightActions` обещает
перенести как есть), и так остаётся приватностный сценарий: роль может управлять устройством, не
получая права смотреть его поток.

Это не «починка выдачи прав» в запрещённом аудитом смысле: сначала решена семантика модели
(независимость), и только потом демо-мир приведён в соответствие со своим сценарием. Выдача права —
следствие решения, а не способ его обойти.

**Итог:** у роли `user` пульт перечисляет устройства и позволяет ими управлять, стена заполняется
пятью камерами; модель прав и её документация явно говорят, что `control` и `view_live` независимы;
тесты фиксируют и независимость, и фактическое распространение права на все пять камер.

## Проверка наследования (ответ на вопрос ревью)

Вопрос ревью: доходит ли `view_live`, выданный на корневую карту, до камер — в пульт и в
`ScopeAsync` стены — или прав ревью, что «право на карте не достигает узла устройства».

**Проверено по коду, противоречия нет; фраза в документации неточна.**

- Пульт: `RightsService.AllowedAsync` сначала идёт от узла устройства вверх (до сервера, где карты
  нет), затем через `ReferenceAnchorsAsync` берёт reference-реплику устройства и снова вызывает
  `WalkAsync` — уже от неё вверх по `parent_id`. `space/building` — ребёнок `space/umd`, поэтому
  грант на карте находится. Это тот же механизм, что уже закреплён тестом
  `RightsVisibilityParityTests.AReferenceReplicaAnchorsTheDeviceAndItsPartsButNotItsPlainChildren`.
- Стена: `RightsService.GetEffectiveAsync` разносит действия вниз по `children` и `owner_id`
  (реплика → каноническая камера), затем проставляет `camera_id` из `device_node.source_id` /
  `camera_placement.camera_id`. Это закреплено тестом
  `RightsServiceTests.EffectiveRightsExpandDownTheTreeAndNameTheCamera`.
- `web_srv.Authorization.RightsService.ScopeAsync` берёт именно узлы, у которых в `Actions` есть
  `view_live`, и объединяет их `CameraId` и `ObjectId`; `MonitorController.List` режет `CameraIds`
  и `Slots` по этому scope.

Все пять камер (`sim-master`, `sim-ptz`, `sim-master2`, `sim-ptz2`, `sim-vehicle`) имеют
reference-размещения: две на `space/building`, три на `space/umd`. Значит, грант на карте доходит
до всех пяти. Новые тесты (шаг 3) доказывают это уже исполнением, а не только трассировкой.

**Что будет исправлено:** фраза в `docs/maps/demo.md` (около строк 59–62) и комментарий в
`DemoWorldTests.cs` (около строк 384–385) о том, что «право на карте не достигает узла
устройства». Настоящая причина, почему `control` выдан на этаж, — сужение области записи: оператор
управляет устройствами здания, но не двора. Право с карты технически дошло бы и до них.

## Изменения по шагам

### 1. Сделать `view_live` доступным действием контейнера

`dotnet/VmsMap/Domain/Rights/RightActions.cs`:

- `ContainerActions` сейчас `[View, Edit, Control]`; добавить `ViewLive`:
  `[View, Edit, ViewLive, Control]`.
- Обновить комментарий: контейнер и наблюдают, и охраняют как целое; `view_live` — чтение
  устройств, стоящих в нём, `control` — запись; действия остаются раздельными.

**Зачем это обязательно.** Демо-сид пишет строку через `RightService.Update`, который не валидирует
вид узла, поэтому серверная часть работала бы и без этого. Но Admin → Rights строит колонки из
`GetRightActions` (`RightActions.For`), поэтому грант на пространстве был бы **невидим и неотзываем
в UI**, а `tests/demo/gui/build_world.cjs` не смог бы воспроизвести мир через браузер — ломается
задокументированная гарантия GUI-паритета демо. Это не `control → view_live`: добавляется только
возможность выдать право чтения на контейнер.

Заодно обновить комментарии, где перечислен набор действий: `proto/vms_map.proto` (около строк
241–243 и 1529) и `dotnet/web_srv.client/src/dto/mapDtos.ts` (около строки 392) —
`view, edit, view_live, control` для пространства, а `view_archive`, `ptz`, `export` добавляет
камера. Только комментарии.

### 2. Демо-сид

`dotnet/VmsMap/Demo/DemoWorlds.cs`:

- В список `Rights` мира `UmdDataCenter()` добавить
  `new DemoRight("space/umd", "user", RightActions.ViewLive)`.
  Карта — корень мира: право наследуется вниз до плана, reference-реплик и их камер (механизм
  проверен выше), поэтому покрывает пульт и все пять камер стены. `control` остаётся на
  `space/building` — сужение записи до этажа.
- Обновить комментарий рядом: `view` и `view_live` на карте дают наблюдение, `control` на этаже —
  действия; независимость намеренная.
- Поднять `UmdDataCenterVersion` с 23 до 24 и добавить строку в нумерованную историю:
  `// 24: the operator's role gets view_live on the map, so the Control panel lists devices and the
  //     wall shows its cameras; control stays scoped to the floor and does not imply watching.`
  Переустановка идёт при каждом старте (`DemoInstallService`), поэтому строка применится и к уже
  установленному миру; версия — это `DemoStatus`.

### 3. Тесты

`dotnet/VmsMap.Tests/DemoWorldTests.cs`

- `Assert.Equal(23, _world.Version)` → `24`.
- В блоке прав (около строк 381–389): сохранить `view` на карте и `control` на этаже; добавить
  `view_live` на `MapSpaceKey` для `OperatorSubject`; добавить негативы — на карте нет `control`, на
  этаже нет `view_live`.
- Добавить проверку, что у всех пяти камер есть reference-размещение, и каждое стоит в
  `space/umd` или в его поддереве. Это доказывает, что грант на карте достаёт до каждой.
- Исправить комментарий о том, что право с карты не доходит до устройства: причина `control` на
  этаже — сужение области, а не недостижимость.

`dotnet/VmsMap.Tests/RightsServiceTests.cs`

- `ControlDoesNotImplyLiveView`: выдать узлу только `Control`; `Control` разрешён, `ViewLive` (и
  `View`) — нет. Контракт модели.
- `AViewLiveGrantOnAnAncestorReachesADeviceThroughItsReferenceReplica`: дерево
  `building → floor`, каноническая камера под сервером, reference-размещение на этаже
  (`DBCameraPlacement` + `TestCameras.DeviceNode`), грант `ViewLive` на `building`; проверить
  `AllowedAsync(camera)`. Это путь пульта.
- `EffectiveRightsNameTheCameraUnderAViewLiveGrantOnAnAncestor`: тот же стенд; проверить, что
  `GetEffectiveAsync` содержит каноническую камеру с `camera_id == TestCameras.One` и `view_live`.
  Это путь стены (вход для `ScopeAsync`).
- Недорогое закрепление шага 1: `RightActions.For(NodeKind.Space)` содержит и `ViewLive`, и
  `Control` — чтобы UI/паритет не отвалились незаметно.

`dotnet/VmsMap.Tests/ControlObjectTests.cs`

- **Обязательный** (не опциональный) `AControlGrantAloneDoesNotPutARowInTheList`: enforced-режим,
  на сайте только `Control`, список digital inputs для `OperatorRole` пуст. Существующий
  `ARowTheCallerMayNotViewNeverLeavesTheService` проверяет обратную связку (`view_live` без
  `control`); этот — «control есть, view_live нет». Фиксирует фактическое поведение пульта, а не
  абстрактную модель.

`dotnet/VmsMap.Tests/DemoSeederTests.cs` (или отдельный тест рядом)

- Обязательная проверка на реальном мире: установить `DemoWorlds.UmdDataCenter()` в in-memory стенд
  с каталогом из пяти камер, затем `RightsService.GetEffectiveAsync` для
  `CallerContext("operator1", ["user"], Unrestricted: false)` и проверить, что эффективные права
  содержат `view_live` **для всех пяти** `DemoIds.Camera(...)`. Это ответ на P1 ревью: не наличие
  `DemoRight`, а фактическое распространение.
- Если полный мир в in-memory окажется неподъёмным (много ассетов/сервисов), эквивалентная замена:
  пяти-камерный стенд с той же топологией (map → building → reference-размещения) плюс проверка
  `DemoWorldTests`, что все пять размещений — потомки карты. Отступать к этому варианту только
  если первый не собирается; решение записать в коммите.

`dotnet/web_srv.Tests` (новая проверка видеостены)

- `MonitorListKeepsCamerasTheCallerMayWatch`: `MonitorManager` с фейковым
  `CfgService.CfgServiceClient` через `CallInvoker` (образец — `DeviceSettingsCacheTests.HeldListInvoker`)
  отдаёт стену с пятью `CameraIds`/слотами; фейковый `IRightsService` возвращает scope из пяти
  камер — `MonitorController.List` сохраняет все пять. Второй случай: scope из двух — остаются
  две, слоты обрезаны. Это проверяет, что `MonitorController.List` ничего не теряет, когда
  `view_live` выдан. Сам маппинг `ScopeAsync` — однострочная проекция эффективных прав
  (`RightsService.cs:106–112`), его вход доказан тестом выше.

### 4. GUI-паритет демо

- `tests/demo/gui/build_world.cjs` (около строки 901): добавить `await grantRight(page, MAP,
  'view_live')` рядом с `view` на карте и `control` на плане.
- `tests/demo/gui/check_parity.py` (около строк 119–124): добавить проверку, что `view_live` выдан
  на корне карты; существующие проверки `view` на карте и `control` на плане сохранить.

Без шага 1 эти скрипты не смогут выдать право через GUI.

### 5. Документация

- `docs/maps/states-and-alarms.md`, пункт о правах (около строки 100): добавить явное предложение,
  что действия независимы — `control` не подразумевает `view_live`; `view_live` читает живое
  состояние, `control` пишет; пространство может нести любое из них или оба; наследование идёт по
  каждому действию отдельно.
- `docs/maps/control.md` (около строки 104): после пункта о фильтрации — строка требует `view_live`,
  чтобы появиться, и `control`, чтобы действовать; одно не влечёт другое.
- `docs/maps/demo.md`:
  - около строк 59–62 — исправить неточность: `control` на этаже сужает область записи, а не
    компенсирует недостижимость права с карты;
  - около строк 129–131 — описать права мира: `view` и `view_live` на карте, `control` на этаже;
    следствия: при выбранном этаже пульт перечисляет устройства здания (`sim-master`, `sim-ptz` и
    их части), при выбранной карте/All — все пять камер; стена показывает пять камер.
- `docs/architecture/login.md` — **не менять**: модель прав (строки, наследование, кэш, режим
  open/enforced) не изменилась; изменились демо-сид и таблица действий по видам узлов.

### 6. Закрытие темы

- Переместить `docs/future_plans/28-rights-control-view-live.md` в
  `docs/future_plans/legacy/28-rights-control-view-live.md` с баннером по образцу
  `legacy/29-event-journal-server-filters.md`: «**Закрыто 2026-12-04** на ветке `<branch>`.
  Работа — [archive/rights-control-view-live.md](../../plans/archive/rights-control-view-live.md)».
  Текст находки ниже оставить историей.
- Удалить строку 28 из таблицы `docs/future_plans/README.md`.
- Поправить три ссылки в `docs/future_plans/legacy/27-ux-audit-web-frontend.md` (строки 46, 77, 145) на
  путь в `legacy/`; в строке O6 пометить, что вопрос разобран и закрыт; гипотезу о пустом Control
  пометить подтверждённой.
- Скопировать этот план в `docs/plans/archive/rights-control-view-live.md` (история работы).

### 7. Ветка и коммиты

- Ветка от `master`: `fix/rights-control-view-live`.
- Коммиты (английские сообщения):
  1. `Offer live view as a container right` — `RightActions`, proto-комментарии, тест таблицы.
  2. `Grant live view to the demo operator role` — сид, версия мира, тесты пульта/стены/эффективных
     прав, GUI-паритет.
  3. `Record that control and live view are independent rights` — документация.
  4. `Close the control/view_live rights plan` — перенос в legacy, README, ссылки, архив плана.
- Пуш и PR — только по запросу пользователя.
- Незакоммиченные изменения `.vscode/launch.json` и `.vscode/settings.json` уже есть в рабочем
  дереве; в коммиты они не входят.

## Проверка

1. **Сборка и юнит-тесты:**
   - `dotnet build dotnet/ta_vms.sln`;
   - `dotnet test dotnet/ta_vms.sln` (или сначала фильтр
     `FullyQualifiedName~DemoWorldTests|~RightsServiceTests|~ControlObjectTests|~DemoSeederTests`);
   - отдельно `dotnet test dotnet/web_srv.Tests` для проверки видеостены.
2. **Живой стенд:**
   - `docker compose up -d postgres rabbitmq mediamtx db-init`; Keycloak на `localhost:8080`;
   - OnvifSim: `tests/onvifsim/onvifsim_lab.py up --world maryland` и `provision --world maryland`,
     иначе камеры демо не появятся и стена будет пуста не из-за прав;
   - `DEMO_CONFIG=umd-datacenter` в `.env`, затем `scripts/dev-up.sh --build`; при частичном
     перезапуске только VmsMap перезапустить и web_srv (или подождать до 60 с): установка демо
     пишет права в обход `rights-version`, и кэш web_srv может остаться старым;
   - `npx vite` в `dotnet/web_srv.client` (5173).
3. **Пользователь:** `operator1` с **единственной** realm-ролью `user` (в аудите заводился вручную;
   в репозитории его нет). Убедиться, что `default-roles-myrealm` не даёт `admin` — иначе проверка
   прав бессмысленна.
4. **Сценарий O6 заново:**
   - `/operator/control` с выбранным `plan1`: видны строки устройств здания (`sim-master`,
     `sim-ptz` и их части), переключатель реле и охрана работают; камеры двора под `plan1` не
     видны (они при выборе карты/All, где всего пять и действия `can_control` только у этажных);
   - стена `UMD DC`: пять заполненных ячеек (слоты 0, 1, 3, 4, 6), а не девять пустых; каждая
     камера в своей ячейке;
   - негативная проверка: под admin отозвать `view_live` у `user` на карте, дождаться
     `rights-version`/60 с — пульт и стена снова пусты, а команда реле по этажному объекту всё ещё
     принимается (независимость в обратную сторону);
   - под `admin` поведение не изменилось.
5. **GUI-паритет:** прогнать `tests/demo/gui/build_world.cjs` и проверки `check_parity.py` по
   README паритета; мир, собранный через браузер, должен снова совпадать с демо.

## Что сознательно не делается

- `RightsService` / `GetEffectiveRights` / наследование не меняются: никакого неявного
  `control → view_live`. Меняется только таблица допустимых действий контейнера (UI/паритет).
- `docs/architecture/login.md` не правится: модель авторизации не изменилась.
- Роли `user` не выдаются `view_archive`, `ptz`, `export`: аудит их не требовал, YAGNI.
- `control` на карту не выдаётся: право записи остаётся узким (этаж).

## Затрагиваемые файлы

- `dotnet/VmsMap/Domain/Rights/RightActions.cs` — `ViewLive` в наборе контейнера.
- `proto/vms_map.proto`, `dotnet/web_srv.client/src/dto/mapDtos.ts` — комментарии о наборе действий.
- `dotnet/VmsMap/Demo/DemoWorlds.cs` — право `view_live` роли `user` на карту, версия 24.
- `dotnet/VmsMap.Tests/DemoWorldTests.cs`, `RightsServiceTests.cs`, `ControlObjectTests.cs`,
  `DemoSeederTests.cs` — тесты независимости, наследования, пульта и эффективных прав.
- `dotnet/web_srv.Tests/` — новая проверка `MonitorController.List`.
- `tests/demo/gui/build_world.cjs`, `tests/demo/gui/check_parity.py` — GUI-паритет.
- `docs/maps/states-and-alarms.md`, `docs/maps/control.md`, `docs/maps/demo.md` — модель и демо-сид.
- `docs/future_plans/28-rights-control-view-live.md` → `docs/future_plans/legacy/` (с баннером);
  `docs/future_plans/README.md`; `docs/future_plans/legacy/27-ux-audit-web-frontend.md` (три ссылки);
  `docs/plans/archive/rights-control-view-live.md` (архив работы).

## Риски и границы

- **Изменение таблицы действий — несущая часть.** Без `ViewLive` в `ContainerActions` грант
  работает на сервере, но невидим в Admin → Rights и не воспроизводим GUI-паритетом.
- Грант на карту расширяет и чтение тревог: журнал и лента тревог тоже фильтруются по `view_live`,
  так что оператор увидит тревоги всего мира, а `control` останется только по этажу. Это
  согласуется с решением и должно быть ожидаемым.
- Стена требует, чтобы камеры существовали: без OnvifSim/`provision` слоты пусты независимо от
  прав, и живая проверка ничего не докажет.
- Кэш прав web_srv может отставать до 60 с после переустановки демо (права пишутся в обход
  `rights-version`); при сомнении перезапустить web_srv.
- В open-режиме новая строка ничего не меняет по сути: `view` уже закрывает узел для чужих; демо
  стартует в enforced.
- `view_live` на карте — самое широкое право в демо; это осознанно («оператор видит мир»). Если
  понадобится узкий сценарий, право можно выдать на `space/building`, но тогда стена покажет две
  камеры этажа, а не пять.

## Результат проверки (2026-12-04)

- Весь solution: VmsMap 641, web_srv 42, VmsCfg 83, VmsOnvif 60, VmsPtzTrackingSingleton 99,
  VmsSingleton 38, VmsAnalyticsSingleton 28, VmsFs 18, VmsOnvifActors 8 — падений нет.
- Живой стенд: dev-стек с `DEMO_CONFIG=umd-datacenter` и OnvifSim `--world maryland`, вход
  `operator1` с единственной ролью `user`.
  - Пульт по `plan1`: 8 строк (cam1, cam2, четыре реле, два входа), у всех `canControl: true`.
  - Пульт по карте/All: 11 строк; cam3, cam4, cam5 видны, но `canControl: false` — запись
    осталась на этаже.
  - Стена `UMD DC`: пять камер в слотах 0, 1, 3, 4, 6; в браузере — пять `<video>`, четыре
    пустые ячейки.
  - Обратная проверка: отзыв `view_live` у `user` на карте опустошил пульт (0 строк) и стену
    (0 камер), а `POST .../relay-outputs/lamp/state` с одним `control` ответил 200; право
    возвращено, пульт снова 8 строк.
  - Admin → Rights: у пространства колонки `View / Edit / Live / Control`; у `user` на map1
    отмечены `View` и `Live`.
- GUI-паритет `build_world.cjs` целиком не прогонялся: он требует отдельного инстанса без
  `DEMO_CONFIG`, а стенд был занят демо. Оба скрипта прошли синтаксическую проверку, а изменённый
  путь `grantRight` (колонка `Live`) проверен в Admin → Rights вживую.

### GUI-паритет (2026-12-04)

- `build_world.cjs --phase build`: 23/23 проверок — мир собран только через браузер.
- `parity_inventory.py compare`: паритет покрывает все 44 дескриптора демо.
- `check_parity.py`: все проверки, включая `view_live` на карте и стену со слотами.
- `functional_smoke.py`: все проверки — реле замыкает вход, тревога срабатывает, правило
  включает лампу, PTZ-слейв следует за мастером, `geo_from_device` двигает размещение.
- По ходу починены инструменты паритета: подтверждения панели стали MUI-диалогами (ответ теперь
  после действия, и очистка удаляет стену), вкладка называется `Select`, вложенные узлы
  открываются раскрытием дерева, на доску возвращает дерево, а не кнопка Up, тип реплики
  читается от владельца, добавлен шаг явного режима охраны камеры.
- Чистая демо-база обязательна: снимок поверх пережившей очистку стены давал ложные «пробелы»
  (`monitor`, `device_diagram`, `device_object_settings`); после чистой переустановки демо
  сравнение зелёное.
- По ревью (P2) тест стены усилен: фейковый `IRightsService` запоминает запрошенное действие,
  тесты проверяют именно `view_live`, а отдельная проверка утверждает
  `[RequiresRight(view_live, Source = Action)]` на `MonitorController.List`.
