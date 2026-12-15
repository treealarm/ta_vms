# VmsOnvif на контракте `DeviceIntegration`

План по будущему плану 40 «VmsOnvif на контракте `DeviceIntegration`» (закрыт и удалён из
`docs/future_plans/`). Ветка: `integration/onvif-contract`.

## Статус

Выполнено 2026-12-15:

- [x] 1. SDK разделён на `AddVmsIntegrationRegistration` и `AddVmsIntegration`; тесты SDK — 19/19.
- [x] 2. `dotnet/VmsOnvif/manifest.yml`, `ProjectReference` на контракт, `Content`, константы
  `VmsOnvifHost.Version`/`IntegrationId`; из `VmsOnvif.csproj` убрана собственная генерация
  `vms_cfg.proto` — иначе в процессе было два несовместимых типа `CfgServiceClient`.
- [x] 3. `CameraIntegrationService`, `DeviceIdentityCache.Count`; тесты VmsOnvif — 81/81.
- [x] 4. `Program.cs`: `APP_ID`, регистрация через SDK, маппинг сервиса.
- [x] 5. UI-помощник `instancesComeFromDeployment` и правило «+»; тесты фронта — 403/403,
  `npm run build` проходит.
- [x] 6. Контрактные/сервисные/манифестные тесты; постгрес-тест частичной регистрации трёх
  узлов; `VmsCfg.Tests` с `VMS_CFG_TEST_DSN` — 191/191.
- [x] 7. Документы: `docs/architecture/device-model.md`, ссылки в `docs/README.md`/`CLAUDE.md`,
  `docs/maps/devices.md`, заметка в архиве главного плана; future plan 40 удалён.
- [x] Живая проверка: `Registered integration instance onvif/vmsonvif, version 0.1.0`,
  `vmsonvif` — `registered`, `vmsonvif-2` остаётся `builtin` (частичная регистрация), health —
  `healthy`, `activeDevices = 5`; стек остановлен, инфраструктура оставлена.

## Архитектурная рамка

Камера — **встроенный тип устройства платформы**, а не просто одна из равноправных
интеграций. Платформа разделяет три уровня ответственности:

1. **Ядро VMS** — универсальная модель устройств: идентичность и жизненный цикл, создание,
   удаление, включение, конфигурация, состояния и события, размещение на карте, права, общий
   интерфейс управления, реестр интеграций и экземпляров.
2. **Профильные подсистемы** — камерная подсистема (видеоконвейер, архив, PTZ, MediaMTX,
   профили потоков, запись/воспроизведение, камерная аналитика) и универсальные интеграции
   (BACnet, ОПС, радары, датчики, сторонние устройства). Профильная подсистема использует
   инфраструктуру ядра, но не дублирует его механизмы и не обязана ограничиваться универсальным
   контрактом.
3. **Адаптеры и протоколы** — ONVIF, RTSP, BACnet, Modbus и другие способы взаимодействия с
   оборудованием.

**ONVIF — не владелец камерной подсистемы.** Он отвечает за обнаружение, конфигурацию и
управление по ONVIF; видеонаблюдение не должно зависеть от того, подключена ли камера по ONVIF,
RTSP, собственному API или добавлена вручную. Камерные RPC, API и видеоспецифика остаются в
камерной подсистеме и не переносятся в универсальный контракт только ради единообразия.

Переход `VmsOnvif` на `DeviceIntegration` — это подключение камерного адаптера к общим
механизмам ядра (реестр, жизненный цикл, health, контракт), а не превращение камеры в
«обычную интеграцию» вроде BACnet. Универсальная инфраструктура не должна зависеть от
камерной специфики, а камерная подсистема не должна дублировать механизмы ядра. Текущие
границы сервисов в коде остаются прежними: выделение RTSP Connector, Video Pipeline и т.п. в
отдельные компоненты — отдельная работа, а не часть этого плана.

## Контекст

Сейчас вид `camera` интеграции `onvif` описан встроенным манифестом
`dotnet/VmsCfg/Integrations/camera.manifest.json` (`builtin: true`). VmsCfg засевает его через
`EnsureBuiltinAsync`, а `SyncOnvifInstancesAsync` проецирует узлы `media_server_node` в
`builtin`-экземпляры (`app_id = onvif_id`). Это даёт дерево устройств и описание вида, но сам
`VmsOnvif` на контракте не работает: он не вызывает `RegisterIntegration`/`Heartbeat`, не
реализует gRPC-сервис `DeviceIntegration` и не проходит `AdapterContractTests`. Поэтому:

- Admin → Integrations видит `onvif` как «встроенную» интеграцию без процесса и без `Health`;
- экземпляры `vmsonvif[-<node>]` — только проекция, а не факт работающего адаптера;
- переход `VmsOnvif` на контракт остался единственным открытым пунктом после D0–D6.

Цель — `VmsOnvif` регистрируется как настоящий адаптер `(onvif, APP_ID)`, отдаёт живой
манифест вида `camera`, реализует обязательные методы `DeviceIntegration` и проходит единый
набор контрактных тестов. Камерный конвейер (видеопотоки, PTZ, ONVIF-подписки, I/O, снимки)
остаётся прежним.

## Границы

Не делаем:

- не переносим видеоконвейер, архив, PTZ и аналитику в контракт;
- не меняем формат `camera_setup` и камерные RPC, которые ещё читают VmsFs/video_srv;
- не объявляем capabilities `ptz`/`video_stream`/`analytics`/`discovery`, пока нет их
  обработчиков: манифест не должен обещать модули, которых адаптер не обслуживает. `features`
  вида остаются базовым набором `["video_stream", "ptz", "telemetry"]`;
- не реализуем `Discover` (capability не объявлена, метод остаётся `UNIMPLEMENTED`);
- не пишем `ValidateConfig` камеры как второй парсер `camera_setup`: типизированную
  конфигурацию камеры по-прежнему проверяет VmsCfg (`CameraLifecycleHandler`);
- не превращаем переход в рефакторинг `VmsOnvif`: камерный конвейер, сервисы и текущий
  `device-snapshot` не трогаем, меняем только вхождение в общий контракт;
- не перестраиваем модель манифестов ради разделения «владение видом» и «реализация
  подключения» (см. решение 2) и не вводим источник подтверждённых per-device features,
  которого сейчас нет (см. решение 3).

## Решения

### 1. Регистрация без `IntegrationDeviceSource`

`AddVmsIntegration` из SDK поднимает не только регистрацию и heartbeat, но и
`IntegrationDeviceSource`, который каждые 10 секунд листает все устройства интеграции
(`ListDevices` + `GetDevice` на каждое). Для VmsOnvif это лишняя нагрузка: конфигурацию камер
он уже получает через собственный конвейер (`CameraConnCache`/`CameraConfigSubscriber`,
`device-config-changed`), а при масштабе 100 000 камер полный обход списка на каждом узле —
недопустимая цена.

Поэтому в `VmsIntegration.Contracts` разделяем расширения. Разделение проходит не по линии
«Dapr / без Dapr», а по линии **Dapr invocation / Dapr pub/sub**:

| Компонент | Registration | Full `AddVmsIntegration` |
|---|---|---|
| `VmsIntegrationOptions` | да | да |
| `CfgService.CfgServiceClient` через Dapr invocation | да | да |
| `IntegrationManifestLoader` | да | да |
| `IntegrationRegistrationService` (register + heartbeat) | да | да |
| `DaprClient` в DI | нет | да (`TryAddSingleton`) |
| `DaprPublishSubscribeClient`, `IEventPublisher`, `DeviceStatePublisher` | нет | да |
| `IntegrationDeviceSource` и опрос `ListDevices` | нет | да |

- `AddVmsIntegrationRegistration(Action<VmsIntegrationOptions>)` — валидирует и регистрирует
  `VmsIntegrationOptions`, `CfgService.CfgServiceClient` через
  `DaprClient.CreateInvocationInvoker(options.CfgAppId)` (через `TryAddSingleton`, чтобы
  тест/хост мог подставить свой клиент), `IntegrationManifestLoader` и
  `IntegrationRegistrationService`. Invocation-клиент создаётся внутри фабрики клиента, а не
  как DI-сервис `DaprClient`: регистрации нужен только вызов `vmscfg`, pub/sub ей не нужен.
- `AddVmsIntegration(Action<VmsIntegrationOptions>)` сохраняет прежнее поведение: вызывает
  регистрационную часть и добавляет DI-`DaprClient`, pub/sub-клиент, `IEventPublisher`,
  `DeviceStatePublisher`/`IDeviceStatePublisher` и `IntegrationDeviceSource`.
- `AddVmsIntegrationRegistration` не создаёт подписок и не запускает опрос устройств. У
  `VmsOnvif` свой pub/sub-конвейер (`DeviceEventPublisher`/`CameraConfigSubscriber`) остаётся
  нетронутым; SDK-шный `DeviceStatePublisher` и `IntegrationDeviceSource` ему не нужны.

VmsOnvif использует только `AddVmsIntegrationRegistration`: регистрация, heartbeat и
`VmsIntegrationOptions` для `Health`/версии нужны, опрос чужих `ListDevices` — нет. Существующие
адаптеры (`VmsBacnet`, `VmsTestSensor`, шаблон) продолжают вызывать `AddVmsIntegration` без
изменений. В SDK-тестах проверяем: регистрация-only хост поднимается, отправляет register и
heartbeat, не резолвит/не регистрирует `IntegrationDeviceSource`, `IDeviceStatePublisher` и
pub/sub-клиент, не вызывает `ListDevices` (счётчик в `FakeCfgService`); полная
`AddVmsIntegration` работает как раньше.

### 2. Манифест `VmsOnvif/manifest.yml`

Добавляем `dotnet/VmsOnvif/manifest.yml` — тот же вид `camera`, что во встроенном JSON, но без
`builtin: true` (адаптер регистрирует свой манифест; `builtin` — признак только встроенной
заглушки), с `title_key: integration.onvif`, `instance.config: []`, `capabilities: []`,
`features: [video_stream, ptz, telemetry]`, состояниями `NO_VIDEO`, объектными типами
`digital_input`/`relay`, `map.children_placeable: false`.

Манифест копируется в выходную папку (`Content Include="manifest.yml"
CopyToOutputDirectory="PreserveNewest"`, как у `VmsBacnet`) и попадает в Docker-образ через
`dotnet publish`. При первом `RegisterIntegration` VmsCfg уже умеет заменить встроенный
placeholder каноническим манифестом адаптера (`HasInstancesAsync` игнорирует `builtin`-строки,
`UpsertInstanceAsync` переводит `builtin` в `registered`), поэтому изменения в VmsCfg не нужны.

`builtin` в манифесте — признак заглушки без процесса адаптера, а не признак «камера ли это
ядру». Встроенность камеры как типа устройства держится на `config_storage: typed` и
core-owned `CameraLifecycleHandler`, а не на этом флаге; после живой регистрации флаг снимается,
чтобы VmsCfg и Admin → Integrations видели живой экземпляр и его `Health`.

**Владение типом `camera`.** Определение типа `camera` принадлежит платформе (ядру), а
`VmsOnvif` регистрирует реализацию подключения к этому типу по ONVIF. Текущая модель манифестов
ключует вид парой `(kind, integration)` и не умеет отдельно выразить «платформенное описание
вида + адаптер подключения», поэтому в этом плане манифест `VmsOnvif` — **технический носитель**
описания вида `camera` для интеграции `onvif`, а не владелец камерной модели. Модель камеры
остаётся в ядре (`config_storage: typed`, `CameraLifecycleHandler`), её жизненный цикл не
привязывается к ONVIF. Появление второго адаптера подключения камер потребует явного решения
на уровне платформы, без дублирования описания вида по адаптерам; перестройка реестра в этот
план не входит. Правило фиксируем в `docs/architecture/device-model.md`.

Проверка согласованности: тест в `VmsOnvif.Tests` загружает YAML через
`IntegrationManifestLoader` и проверяет ключевые поля вида (включая `container: server`,
`config_storage: typed`, `identity: caller`, `features`, `object_types`, `map`, пустые
`capabilities`/`instance.config` и отсутствие `builtin`); остальные тесты VmsCfg уже
покрывают замену placeholder'а и поведение реестра.

### 3. `CameraIntegrationService` в VmsOnvif

Новый gRPC-сервис `DeviceIntegration.DeviceIntegrationBase` (имя по аналогии с
`PanelIntegrationService` у BACnet), зарегистрированный на существующем Kestrel-порту
`ONVIF_SRV_PORT` (`app.MapGrpcService<CameraIntegrationService>()`).

Зависимости и семантика:

- **`ValidateConfig`** — у вида `camera` `config_storage: typed`, `config: []`; схема
  типизированной конфигурации принадлежит VmsCfg. Пустой/отсутствующий `request.Config`
  возвращает `Valid = true`; любое переданное поле возвращает `ConfigError` с
  `code = "unknown_field"` и именем поля. Ошибок может не быть только при `Valid = true`
  (требование контрактного теста).
- **`ProbeDevice`** — по `DeviceRef.device_id` проверяет камеру через существующий
  `CameraReachabilityProbe` (`ICameraConnectionSource` + ONVIF/TCP-проверка). Внутри
  сохраняем различение исходов `ReachabilityResult` (`Reachable` / `Unreachable` / `NoOnvif` /
  `Unknown` — неизвестный id, не удалось прочитать конфигурацию, сбой маршрута) и логируем
  причину; контракт отдаёт только `Reachable`. `Reachable = true` и
  `ObservedAt = TimeProvider.GetUtcNow()` — только для `Reachable`, для остальных — `false`
  без исключения. Отсутствие камеры в `DeviceIdentityCache` (камера ещё не прошла discovery)
  **не** означает недоступность: доступность определяет probe по конфигурации, а не кэш.
  Сведения manufacturer/model не выдумываем; если адаптер их не читал — `Device` не заполняется.
- **`Features` в `ProbeDevice`/`GetObjects`** — только подтверждённые возможности конкретной
  камеры, не базовый набор манифеста. Манифест объявляет, что умеет адаптер/вид; `ptz` не
  должен появляться у камеры, у которой он не подтверждён. Сейчас в `VmsOnvif` нет источника
  подтверждённых per-device features: `DeviceIdentityCache.Features` хранит features вида из
  дескриптора, а не факт о камере, поэтому использовать его как фактический набор нельзя.
  В этом переходе оба метода возвращают пустой `Features`; контракт не различает «неизвестно»
  и «не поддерживается» (`repeated string`), поэтому пустой список означает «не подтверждено»,
  а не отрицание возможности. Это фиксируем в комментарии и тестах; появление подтверждённых
  per-device features — отдельная работа.
- **`GetObjects`** — пассивно, только из уже известного: читает `IDeviceIoPresence.TryGetDevices`
  для `Relay` и `DigitalInput` (ничего не запрашивает у камеры, как требует контракт).
  Возвращает части `relay`/`digital_input` с `Token`, `Name = Token`, `Present = true`.
  `TryGetDevices` возвращает актуальное состояние: если успешный повторный опрос камеры больше
  не содержит часть, `DeviceIoStateService.ReportDevicesAsync` заменяет список, и устаревшая
  часть не возвращается. `null` (список ещё не читали) и пустой список одинаково дают пустой
  `Parts`; для неизвестной камеры — пустой `Parts`, без ошибки.
- **`ExecuteCommand`** — команды в манифесте не объявлены: возвращает `Accepted = false` и
  `Error` с именем `command_id`.
- **`Health`** — `Ok = true` (состояние самого адаптера; отключение отдельной камеры health
  адаптера не делает красным), `Version = VmsOnvif.Version` (одна константа для регистрации и
  Health, как `BacnetHost.Version`), `LastError` пустой, `InvalidConfigs` пустой (валидацию
  камеры держит VmsCfg). `ActiveDevices` — `DeviceIdentityCache.Count` (добавляем свойство
  `Count`), **не** число доступных камер: это число камер, известных последнему успешному
  discovery-свипу (настроенных на узле); `ForgetNotIn` удаляет из кэша камеры, которых больше
  нет в конфигурации. Поле контракта называется `active_devices`, поэтому в коде/документации
  явно фиксируем его семантику «известные камеры, а не онлайн».
- **`Discover`** — не переопределяем: SDK/ASP.NET отвечает `UNIMPLEMENTED`, capability не
  объявлена.

### 4. Хост VmsOnvif

В `VmsOnvif/Program.cs`:

- читаем `APP_ID` через `Require("APP_ID")` — это app id узла (`vmsonvif` / `vmsonvif-<node>`);
  он уже передаётся всеми способами запуска (docker-compose, services.json/TaVmsHost,
  distributed compose, launch.json);
- добавляем `builder.Services.AddVmsIntegrationRegistration(options => ...)` с
  `IntegrationId = "onvif"`, `AppId = APP_ID`, `CfgAppId = DAPR_CFG_APP_ID`,
  `Version = VmsOnvif.Version`, `ManifestPath = Path.Combine(AppContext.BaseDirectory,
  "manifest.yml")` (интервалы по умолчанию, как у остальных адаптеров);
- регистрируем `CameraIntegrationService` в DI и `app.MapGrpcService<CameraIntegrationService>()`
  рядом с существующими сервисами;
- `VmsOnvif.csproj`: `ProjectReference` на `VmsIntegration.Contracts`, `Content` для
  `manifest.yml`.

Регистрация идёт через Dapr invocation к `vmscfg`, поэтому `RegisterIntegration` видит
`caller-app-id = APP_ID`; heartbeat поддерживает экземпляр живым; при `NotFound` SDK
перерегистрирует его. Камерный `ServerPairRegistry.InitAsync` и остальные hosted-сервисы
остаются как есть.

### 5. Дерево устройств: ручное создание экземпляра `onvif`

После живой регистрации `integration.builtin` у `onvif` становится `false` (так устроено в
`TheBuiltinCameraIsReplacedByTheFirstLiveRegistrationAndThenFixed`), а экземпляры — `registered`
по app id узла. Это правильно для `Admin → Integrations` (health начинает опрашивать VmsOnvif),
а встроенность типа `camera` сохраняется через `config_storage: typed` и ядро, как описано выше.
При этом текущее правило кнопки «+» в `DevicesAdminPanel` (`integration.builtin`) начнёт предлагать
создать onvif-экземпляр вручную — тогда как экземпляры камеры всегда соответствуют узлам
развёртывания (`media_server_node.onvif_id`), а не произвольной определённой записи.

Добавляем в `deviceTree.ts` чистый помощник (например, `instancesComeFromDeployment(integration)`
= среди видов интеграции есть `container === 'server'`) и используем его в `DevicesAdminPanel`
для «+»: для `onvif`/camera кнопка ведёт в Deployment, как раньше. В комментарии к помощнику
отмечаем, что `container === 'server'` — временная эвристика для текущей модели, а не
универсальное значение поля `container`; если понадобится явная политика создания экземпляров,
она должна стать отдельным полем модели, а не выводиться из контейнера. Покрываем помощник
тестом в `deviceTree.test.ts`. Поведение `instanceStatus` не меняем: `registered` отображается
как external, `builtin`-проекция до появления VmsOnvif — online/offline по узлу.

**Частичная регистрация узлов.** Реестр уже поддерживает смешанное состояние: `builtin`-строка
для узла без адаптера и `registered` для живой регистрации; при первом `RegisterIntegration`
манифест-заглушка заменяется, глобальный `integration.builtin` становится `false`, а
`SyncOnvifInstancesAsync` продолжает проецировать и обновлять только `builtin`-строки, не
трогая `registered`/`defined` и их placement. Если адаптер остановился, heartbeat перестаёт
обновлять `last_seen_at`, строка остаётся `registered`, `Available = false`, placement на узел
сохраняется, и она не превращается в ручную запись. Это фиксируем отдельным постгрес-тестом в
`VmsCfg.Tests`: три узла, два зарегистрированы, один остаётся `builtin`; затем один из
зарегистрированных «останавливается» (старый `last_seen_at`), после повторного
`SyncOnvifInstancesAsync` все три строки на месте с ожидаемыми `managed_by`/`available` и
placement. Конфликт разных манифестов уже покрыт
`ADifferentManifestForTheSameIntegrationIsRefused`; повторная регистрация после потери VmsCfg
строки — `AHeartbeatNotFoundRegistersTheInstanceAgain` в SDK и контрактных тестах.

### 6. Документация

- Новый `docs/architecture/device-model.md`: зафиксировать трёхуровневую модель (ядро VMS —
  профильные подсистемы — адаптеры/протоколы) и главный принцип: камера — встроенный тип
  устройства платформы, ONVIF — один из способов подключения, а не граница камерной модели;
  универсальная инфраструктура не зависит от камерной специфики, профильные подсистемы не
  дублируют механизмы ядра. Отдельно записать: определение типа `camera` принадлежит
  платформе, манифест адаптера — технический носитель его описания, а не владелец камерной
  модели; `features` манифеста — базовый набор адаптера/вида, а не факт о конкретном
  устройстве. Ссылка на документ в `docs/README.md` и короткий пункт-ссылка в `CLAUDE.md`,
  чтобы правило было видно при любых изменениях.
- `docs/maps/devices.md`: убрать оговорку, что `VmsOnvif` не регистрируется на контракте;
  описать, что встроенный манифест — заглушка до первой живой регистрации, после неё экземпляры
  `onvif` — `registered` факты, а `SyncOnvifInstancesAsync` по-прежнему создаёт проекции для
  узлов без живого адаптера и переводит их в `registered` при регистрации.
- `docs/maps/states-and-alarms.md`: если осталась оговорка про камерный путь вне контракта —
  убрать/обновить (в текущем тексте явной оговорки нет, проверить при правке).
- `docs/future_plans/40-vmsonvif-device-contract.md` — удалить после начала работы; строку из
  `docs/future_plans/README.md` убрать.
- `docs/plans/README.md` — указать открытый план `onvif-device-contract.md`; после закрытия
  перенести его в `docs/plans/archive/` и обновить README.
- В `docs/plans/archive/device-integration.md` добавить короткую отметку о переходе VmsOnvif на
  контракт (ссылка на этот план/архив).

## Шаги реализации

1. **SDK**: разделить `ServiceCollectionExtensions` на
   `AddVmsIntegrationRegistration` (invocation-клиент `CfgService` остаётся, pub/sub и
   `IntegrationDeviceSource` нет) и полную `AddVmsIntegration`; добавить SDK-тест, что
   registration-only хост регистрируется и шлёт heartbeat, не резолвит/не регистрирует
   `IntegrationDeviceSource`/`IDeviceStatePublisher`/pub-sub клиент и не вызывает `ListDevices`
   (счётчик в `FakeCfgService`); полная `AddVmsIntegration` по-прежнему проходит существующие
   тесты.
2. **Манифест и проект VmsOnvif**: `dotnet/VmsOnvif/manifest.yml`, `ProjectReference` на
   `VmsIntegration.Contracts`, `Content`-копирование манифеста, константы
   `VmsOnvif.Version`/`IntegrationId`.
3. **Сервис контракта**: `CameraIntegrationService.cs` с `ValidateConfig`, `ProbeDevice`
   (внутренняя классификация `ReachabilityResult`, `Features` только подтверждённые — сейчас
   пустые), `GetObjects` (пассивный, актуальное состояние `TryGetDevices`), `ExecuteCommand`,
   `Health` (семантика `ActiveDevices` задокументирована); `DeviceIdentityCache.Count`.
4. **Program.cs**: `APP_ID`, `AddVmsIntegrationRegistration`, регистрация и маппинг
   `CameraIntegrationService`.
5. **UI**: помощник в `deviceTree.ts` с комментарием про временную эвристику и правило «+» в
   `DevicesAdminPanel`; тест помощника.
6. **Тесты**: `dotnet/VmsOnvif.Tests/VmsOnvifContractTests.cs : AdapterContractTests`
   (FakeCfgHost, динамический порт, фейковые `ICameraConnectionSource`/presence, короткие
   интервалы heartbeat/retry), `CameraIntegrationServiceTests` (валидация; probe по всем исходам
   `ReachabilityResult`: reachable/unreachable/no_onvif/unknown id/конфигурация недоступна,
   камера вне `DeviceIdentityCache` не считается недоступной, manufacturer/model не выдуманы;
   `Features` не берутся из базового набора и `ptz` без подтверждения не появляется; пассивный
   getObjects: relay+input, камера без I/O, неизвестная камера, исчезнувший после повторного
   опроса I/O-объект, без обращений к камере; отказ команды; health/Count, отключение одной
   камеры не делает `Health.Ok=false`, удалённая камера исчезает из Count через `ForgetNotIn`),
   тест загрузки `manifest.yml` (включая отсутствие `builtin`, пустые capabilities/instance.config
   и ключевые поля вида); в `VmsCfg.Tests` постгрес-тест частичной регистрации трёх узлов и
   остановки одного; подключить `manifest.yml` в тестовый csproj как `Content Link`.
7. **Документы и закрытие плана**: новый `docs/architecture/device-model.md` с архитектурной
   рамкой (включая владение типом `camera` и семантику `features`) и ссылками из
   `docs/README.md`/`CLAUDE.md`; правки `docs/maps/devices.md` (и `states-and-alarms.md` при
   необходимости); удалить `future_plans/40` и строку README, перенести план в архив после
   проверки; отметить прогресс по шагам в этом файле.

## Проверка

1. `dotnet test dotnet/VmsOnvif.Tests` — существующие тесты VmsOnvif + новый
   `VmsOnvifContractTests` (регистрация, heartbeat, повтор регистрации после `NotFound`,
   связность обязательных методов), `CameraIntegrationServiceTests`.
2. `dotnet test dotnet/VmsIntegration.Contracts.Tests` — registration-only SDK (register,
   heartbeat, отсутствие pub/sub и `IntegrationDeviceSource`, ноль вызовов `ListDevices`) и
   полная `AddVmsIntegration` не сломаны.
3. `dotnet test dotnet/VmsCfg.Tests` с `VMS_CFG_TEST_DSN` (если поднята тестовая БД) — замена
   встроенного манифеста, проекция экземпляров и новый тест частичной регистрации трёх узлов;
   при необходимости прогон `IntegrationInstanceLifecyclePostgresTests` /
   `IntegrationRegistryPostgresTests` (включая конфликт манифестов и stale-экземпляр).
4. Сборка: `dotnet build dotnet/VmsOnvif/VmsOnvif.csproj` (и при изменении фронта
   `cd dotnet/web_srv.client && npm test && npm run build`).
5. Живой прогон на dev-стенде (`scripts/dev-up.sh`, при необходимости `scripts/dev-up.sh
   --instances`):
   - лог VmsOnvif: `Registered integration instance onvif/vmsonvif`, heartbeat-запросы в
     `VmsCfg` проходят;
   - `ListIntegrations`/`ListDeviceKinds`: `onvif` больше не `builtin`, `camera` — из живой
     регистрации; `ListIntegrationInstances onvif`: экземпляр `vmsonvif` в `registered` с версией;
   - `Admin → Integrations → onvif`: health `healthy`, опрашивается `Health` VmsOnvif;
   - камерная страница, создание/правка камеры, архив, PTZ-пресеты, I/O-панель и «Потоки» не
     регрессируют (проверить по существующему чек-листу камеры);
   - `Admin → Devices`: «+» у группы `onvif` по-прежнему ведёт в Deployment, а не в форму создания
     экземпляра.
6. Если запущен стенд с OnvifSim/демо — прогнать `tests/demo/gui` или соответствующий
   демо-чек (как в прежних проверках D5/D6), чтобы убедиться, что камеры и их части/снимки
   продолжают работать без изменений.

## Риски и контроль

- **Дублирование манифеста** в VmsCfg (JSON-заглушка) и VmsOnvif (YAML): поля вида должны
  совпадать, кроме `builtin` (заглушка ядра остаётся владельцем описания типа; YAML адаптера —
  технический носитель). Тест загрузки YAML проверяет ключевые поля у себя, а существующие
  тесты реестра — замену placeholder'а; автоматической сверки двух файлов между проектами нет,
  поэтому при изменении ядровой модели вида нужно осознанно править оба манифеста.
- **Нагрузка от SDK**: если случайно оставить `AddVmsIntegration`, VmsOnvif начнёт каждые 10 с
  обходить все свои устройства через `ListDevices`; регистрационное расширение это исключает.
- **Смешанные версии/реплики**: обе реплики `VmsOnvif` с одним `APP_ID` должны присылать один
  канонический манифест; иначе VmsCfg вернёт `FAILED_PRECONDITION` и адаптер остановится с
  ошибкой — это ожидаемая защита контракта.
- **Узлы без VmsOnvif**: проекция `builtin`-экземпляра по узлу сохраняется, дерево не ломается;
  при старте адаптера строка переходит в `registered` и получает health. Частичная регистрация
  (часть узлов живая, часть — проекция) и остановка одного адаптера проверяются отдельным
  постгрес-тестом; остановленный экземпляр остаётся `registered` с `Available = false` и
  сохранённым placement, а не исчезает и не становится ручной записью.
- **Features не выдумываются**: `ProbeDevice`/`GetObjects` возвращают пустой набор, пока нет
  подтверждённого per-device источника; это осознанно, чтобы `ptz` не объявлялся для камер без
  PTZ. Пустой список в контракте означает «не подтверждено», а не «не поддерживается».
- **`ActiveDevices`**: смысл «камеры из последнего успешного discovery-свипа», а не «онлайн»;
  отключение отдельной камеры не красит `Health` адаптера. При изменении контракта имя поля
  можно уточнить, но в этом плане контракт не трогаем.
