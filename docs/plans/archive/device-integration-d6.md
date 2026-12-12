# D6. Шаблон, контрактные тесты, стенд, документы, ревью — план реализации

> **Веха D6 закрыта 2026-12-12 и влита в master; файл остаётся историей реализации.**

## Контекст

D1–D5 дали платформе всё, кроме точки входа для нового автора адаптера и финальной сверки
документов с кодом:

- SDK (`VmsIntegration.Contracts`, `VmsIntegration.Manifest`, `VmsIntegration.Testing`) и
  контрактные тесты существуют, но новый адаптер до сих пор собирается копированием
  `VmsTestSensor` или `VmsBacnet`. `dotnet new` шаблона нет; README, который провёл бы от пустого
  проекта до работающего адаптера, тоже нет.
- `VmsTestSensor` — эталонный синтетический адаптер (`test`/`test_sensor`), `devicebench` доказывает
  регистрацию → создание → узел → состояние → тревогу → команду → удаление. Палитра и размещение
  в этой цепочке не проверяются, хотя D5 их включил.
- `fire_panel_bench.py` уже провижинит панель через REST, умеет `all`, удаление/пересоздание,
  outage и зеркалирование. Нет сценариев «создание при остановленном адаптере», «отключение и
  включение», «смена адреса во время опроса».
- `init_files/bacnet` и файловые env удалены ещё в D3; в D6 остаётся только проверка, что
  хвостов нет.
- `docs/maps/devices.md` актуален после D5, а `docs/maps/states-and-alarms.md` и
  `docs/future_plans/legacy/11-devices.md` описывают состояние до платформы: камерный узел из
  `server-config-changed`, `camera_placement`, «`device_placement` не вводится». Ревью
  «камера vs устройство» не проводилось.

Цель — выполнить критерий готовности D6: `fire_panel_bench.py all` зелёный, Playwright пройден,
документы не противоречат коду; разработчик, не знакомый с внутренним устройством ta_vms,
реализует простой адаптер по шаблону и README, пользуясь только публичным SDK и контрактом;
синтетический вид проходит путь регистрация → создание → узел → палитра → размещение →
состояние → команда без правок общих сервисов.

### База ветки

**D5 ещё не влит в master** (master — `b6518776`, D5 — `3b9e7a00` и девять коммитов сверх master).
Приёмка D6 требует `device_placement`, палитры из реестра и `pendingNode`, то есть кода D5.
D5 вливает оператор сам; ветка `device-integration/d6` режется от master после этого вливания.
Ветка от чистого master без D5 недостижима по объёму приёмки.

## Решения D6

| Вопрос | Решение |
|---|---|
| Шаблон | `dotnet/templates/ta-vms-integration`: `.template.config/template.json`, short name `ta-vms-integration`, `sourceName: Company.Integration`; параметры `--integration`, `--kind`, `--port`, `--sdkRoot`, `--sdkRootTests` |
| Что генерируется | Сервис (`Program.cs`, `IntegrationHost.cs`, `IntegrationService.cs`, `SampleDeviceRegistry.cs`, `SamplePoller.cs`), `manifest.yml`, `Dockerfile`, `dapr.yaml`, проект контрактных тестов и пример собственных тестов |
| SDK в шаблоне | Ссылки на проекты SDK путями (`--sdkRoot`), не на NuGet: шаблон рассчитан на выполнение внутри checkout (`-o dotnet/<Name>`). Публикация SDK для внешних репозиториев — `future_plans/41` |
| README | `dotnet/templates/ta-vms-integration/README.md` — единственный вход автора адаптера, разделённый на два маршрута: **Local development** (шаблон → генерация → ProjectReference → sidecar → регистрация → устройство → снимки/команды → отладка и контрактные тесты) и **Production deployment** (compose, env, порты, профили, `.sln`, launch/tasks, `ta_install`, отличие продуктового адаптера от dev-фикстуры). Ссылки из `docs/README.md` и `docs/maps/devices.md` |
| Синтетический адаптер и шаблон | Шаблон выделен из `VmsTestSensor`; сам `VmsTestSensor` не перегенерируется и остаётся полным эталоном (состояния, dedup, discovery). Согласованность доказывает smoke-скрипт: генерирует одноразовый `Acme.Integration`, собирает его, гоняет его контрактные тесты и — отдельной проверкой — Docker-образ. Пункт «синтетический адаптер собирается по шаблону» трактуется так: шаблон — выделенный из него скелет, а не генератор самого `VmsTestSensor` |
| Контрактные тесты | `VmsBacnet`, `VmsTestSensor` и сгенерированный шаблоном адаптер. `VmsOnvif` не реализует `DeviceIntegration` (переход отложен вместе с capabilities), поэтому его контрактный тест в D6 недостижим — `future_plans/40` |
| Стенд панели | `fire_panel_bench.py`: новые сценарии `cold` (создание при остановленном адаптере, остановка/запуск в `try/finally`, готовность по `ListIntegrations` + `Health`), `enable` (disable/enable), `reconfigure` (смена `host` во время опроса); `all` включает их; управление адаптером — `docker compose stop/start vmsbacnet` вместе с его sidecar, `--skip` для dev-стека |
| Синтетический путь | `devicebench`: к текущим шагам добавляются палитра (`ListDevices`/`ListDeviceKinds`/`GetDeviceNodes`) и размещение (`UpsertSpace` → `UpsertDevicePlacement` → `ListDevicePlacements` → `RemoveDevicePlacement` → `RemoveSpace`); проверяются запись, её устройство/пространство, `device_node_id`, отсутствие **камерной** геометрии и каскад при удалении |
| Playwright | `tests/demo/gui/check_gui.cjs` получает условную проверку панели из палитры (обычный Demo smoke работает без панели) и строгий режим `REQUIRE_FIRE_PANEL=1` для приёмки D6: панель обязана быть в палитре и размещаться через GUI. Страница `Admin → Devices` проверяется ad-hoc сценарием (в репозиторий не коммитится, как в D4/D5) |
| Документы | `docs/maps/devices.md` (раздел об адаптере и ограничениях), `docs/maps/states-and-alarms.md` (обобщить камерные формулировки), `docs/maps-and-plans.md` (устаревший `GetCamera`), `docs/future_plans/legacy/11-devices.md` (закрывающая пометка), `docs/README.md`, раздел D6 в `docs/plans/device-integration.md` |
| Ревью «камера vs устройство» | Таблица «намеренно камерное / случайное / future_plans»; случайные швы исправляются в D6, отложенное уходит в `future_plans/40` и `41` |
| `../ta_install` | Изменений нет: нет нового сервиса, порта или env. Шаблон только документирует, как будущий продуктовый адаптер добавляется в установку |
| Dockerfile шаблона | Smoke-скрипт отдельно собирает образ сгенерированного адаптера (`docker build -f dotnet/Acme.Integration/Dockerfile -t acme-integration-smoke .`), проверяет код возврата и удаляет временный образ; `dotnet test` не считается проверкой Dockerfile |
| CI | Smoke-скрипт шаблона (`--docker`) добавляется шагом в `.github/workflows/tests.yml` рядом с тестами: правка `dotnet/**` иначе может сломать шаблон или его Dockerfile незаметно. Если runner без Docker — шаг падает явно, а не пропускается |

Сознательные отклонения и то, что D6 **не** переделывает:

- **REST-провижининг панели, `all` и удаление/пересоздание уже сделаны в D3.** D6 добавляет только
  недостающие сценарии и не трогает работающие.
- **`init_files/bacnet` и `BACNET_PANELS_FILE` уже удалены.** D6 проверяет отсутствие хвостов, а не
  удаляет их повторно.
- **`VmsTestSensor` не генерируется шаблоном.** Генератор, воспроизводящий синтетический вид,
  зашивал бы `test_sensor` в шаблон; вместо этого шаблон проверяется собственной сборкой и
  контрактными тестами, а `VmsTestSensor` остаётся эталоном.
- **`AppId` не параметр манифеста.** `app_id` — deployment-факт; шаблон читает его из `APP_ID`,
  как остальные сервисы.
- **Пакет NuGet SDK не публикуется.** Это отдельная работа (`future_plans/41`); в D6 README честно
  говорит, что шаблон работает внутри checkout.
- **Универсальный `Discover`, `ProbeDevice` и `GetObjects` в GUI не добавляются.** Они остаются в
  контракте и в `future_plans/36`.

## Поведенческие правила

### Шаблон

Структура шаблона:

```
dotnet/templates/ta-vms-integration/
  .template.config/template.json
  README.md                      # исключён из результата через sources.exclude
  Company.Integration.csproj
  Program.cs
  IntegrationHost.cs
  IntegrationService.cs
  SampleDeviceRegistry.cs
  SamplePoller.cs
  manifest.yml
  Dockerfile
  dapr.yaml
  Tests/
    Company.Integration.Tests.csproj
    ContractTests.cs
    IntegrationServiceTests.cs
```

`sourceName` заменяет `Company.Integration` во всех именах файлов и в коде; параметры:

| Параметр | По умолчанию | Где подставляется |
|---|---|---|
| `--name` / `-n` | `Company.Integration` | namespace, имена проектов, `manifest.yml` не меняет |
| `--integration` | `company` | `integration.id` манифеста, `IntegrationId` в host |
| `--kind` | `company_sensor` | `kinds[0].kind`, `title_key` по умолчанию `deviceKind.<kind>` |
| `--port` | `5160` | `INTEGRATION_PORT` в README/Dockerfile/dapr.yaml; порт не хардкодится в коде |
| `--sdkRoot` | `..` | `ProjectReference` сервиса на `VmsIntegration.Contracts`/`Manifest` |
| `--sdkRootTests` | `../..` | `ProjectReference` тестов на `VmsIntegration.Testing` |

Сгенерированный сервис:

- **Обязательные env без fallback.** `APP_ID`, `INTEGRATION_PORT`, `DAPR_CFG_APP_ID`, `PUBSUB_NAME`;
  отсутствие — исключение при старте, как у `VmsTestSensor`/`VmsBacnet`.
- **Kestrel** слушает loopback на `INTEGRATION_PORT` с HTTP/2 (Dapr `app-protocol: grpc`).
- **`IntegrationService`** реализует `ValidateConfig`, `ProbeDevice`, `GetObjects`, `ExecuteCommand`,
  `Health`; `Discover` не реализуется, пока манифест не объявляет capability `discovery`.
- **`SampleDeviceRegistry`** — демонстрационная модель «устройства за протоколом»: конфигурация
  (`label` обязателен, `value` 0..1000), состояние `SAMPLE_OK`/`SAMPLE_ALARM`, одна часть `sensor`,
  признак `Enabled` из summary. Выключенное устройство адаптер не опрашивает и не выполняет его
  команды (защита в глубину: ядро тоже отвергает такую команду). Это место, где автор адаптера
  заменяет модель на свой протокол; оно компилируется и работает без оборудования.
- **`SamplePoller`** читает `IntegrationDeviceSource`, пропускает `Enabled = false`, публикует
  `device-snapshot` на каждый цикл с `Generation`/`ConfigRevision` из summary, а по команде
  `set_value` — `device-event` и затем снимок. Команда обязана дедуплицировать
  `(device_id, request_id)` ≥ 5 минут; шаблон показывает это на месте и объясняет в комментарии.
  Для проверяемости времени используется встроенный `TimeProvider` (в production —
  `TimeProvider.System`, в тестах — минимальный ручной наследник); отдельного интерфейса времени
  и пакета ради теста не вводится.
- **Ошибка публикации не считается отказом устройства**: следующий цикл повторит снимок.
- **Недоступный VmsCfg: локальное состояние и публикация — разные вещи.** Ошибка чтения реестра
  не означает удаления устройств: `IntegrationDeviceSource.Current` сохраняет последний успешный
  набор, `Changed` не поднимается, пустой/частичный ответ не применяется; чтение повторяется.
  Это сохранение состояния, а не заявление, что конфигурация актуальна. Поллер не публикует
  снимок *из-за* ошибки чтения и не публикует набор из пустого/неполного ответа. Свои обычные
  снимки по последнему известному набору он продолжает публиковать (адаптер работает на последней
  конфигурации, как требует план), но несёт в них последние известные `Generation`/`ConfigRevision`;
  это отчёт о железе, а не утверждение о свежести конфигурации — гейт VmsMap сравнивает ревизию с
  каталогом. После успешного чтения набор заменяется целиком, и следующие снимки несут новые пары.
  Если успешного чтения ещё не было, снимков нет вовсе. Локального кэша сверх `Current` шаблон не
  заводит.
- **Никакого прямого SQL, БД и прав** — только gRPC к VmsCfg и `IDeviceStatePublisher`.
- **`manifest.yml`** — один вид, `config_storage: generic`, `identity: server`,
  `connection_loss_state: OFFLINE`, `placeable: true`, `children_placeable: false`,
  `features: [telemetry]`, без capabilities и extensions; команды `ping` (идемпотентная) и
  `set_value` (идемпотентная, с параметром `value`). Все ключи подставляются параметрами.
- **`Dockerfile`** собирает сервис из контекста корня checkout; пути — `dotnet/<Name>/...`.
- **`dapr.yaml`** — один app для локального запуска; `appID` — kebab-case имени, `appDirPath: .`,
  `appPort` — `--port`, `appProtocol: grpc`, отдельные sidecar-порты. README поясняет, что в dev-стек
  ta_vms sidecar объявляется в корневом `dotnet/dapr.yaml`, а не в файле адаптера.
- **`<Name>.csproj`** исключает тестовый подкаталог из компиляции
  (`<Compile Remove="Tests/**" />`), чтобы тесты не попадали в сервис.
- **Тесты** наследуют `VmsIntegration.Testing.AdapterContractTests` и добавляют собственные
  проверки сгенерированной модели; `FakeCfgHost` и динамический порт — как в
  `VmsTestSensor.Tests`. `IntegrationServiceTests` покрывает семантику примера, а не только форму
  контракта:
  1. повтор `(device_id, request_id)` в пределах окна не выполняет действие повторно: значение
     устройства не изменилось, `StateChanged` не поднялся, новых `device-event` и снимков нет;
  2. тот же `request_id` с другими параметрами возвращает результат первого выполнения, не
     выполняет новое действие и не меняет значение устройства;
  3. новый `request_id` для того же устройства выполняет команду заново и меняет значение;
  4. команда выключенному устройству (`Enabled = false`) отвергается адаптером;
  5. снимок несёт актуальные `Generation` и `ConfigRevision`; после изменения конфигурации
     `ConfigRevision` растёт, а `Generation` остаётся прежним (поколение меняется только при
     пересоздании устройства);
  6. повтор того же `(device_id, request_id)` после окна (часы сдвинуты за пять минут) выполняется
     заново — окно не «вечное».
  Граница окна проверяется через `TimeProvider`, а не ожиданием пяти минут; окно — константа не
  меньше пяти минут, сложная абстракция времени не вводится. Для проверки недоступного VmsCfg
  `FakeCfgService` получает очередь
  ошибок `ListDevices` (по аналогии с `HeartbeatFailures`): тест читает набор успешно, затем
  отвечает ошибкой, убеждается, что `IntegrationDeviceSource.Current` не опустел и `Changed` не
  поднялся, и что после снятия ошибки чтение возвращается к полному набору. Поведение самого SDK
  при ошибке чтения дополнительно описано в его тестах; шаблон не дублирует реализацию.

Smoke-проверка `tests/device-integration/check-template.sh`:

1. `DOTNET_CLI_HOME` указывает во временный каталог, чтобы `dotnet new install` не трогал кэш
   пользователя.
2. `dotnet new install dotnet/templates/ta-vms-integration`.
3. `dotnet new ta-vms-integration -n Acme.Integration -o <out>/dotnet/Acme.Integration
   --integration acme --kind acme_sensor --port 5161 --sdkRoot <repo>/dotnet
   --sdkRootTests <repo>/dotnet`.
4. `dotnet test <out>/dotnet/Acme.Integration/Tests/Acme.Integration.Tests.csproj`.
5. Проверяет, что в результате не осталось `Company.Integration`, `__INTEGRATION__` и других
   плейсхолдеров.
6. Удаляет временный каталог; выход ненулевой на любой ошибке.

**Режим `--docker`** (его запускает CI) добавляет проверку Dockerfile, потому что `dotnet test`
её не доказывает:

- Каталог генерации — не `/tmp`, а `dotnet/Acme.Integration` внутри checkout: Dockerfile
  рассчитывает на контекст корня и пути `dotnet/<Name>/...`. Скрипт отказывается работать, если
  каталог уже существует, и удаляет его через `trap` в любом исходе.
- `docker build -f dotnet/Acme.Integration/Dockerfile -t acme-integration-smoke .`; ненулевой код
  возврата — ошибка скрипта.
- В `trap` — `docker image rm -f acme-integration-smoke` и `rm -rf dotnet/Acme.Integration`, чтобы
  ни образ, ни сгенерированный проект не остались после прогона (в том числе после падения).
- Если Docker недоступен, скрипт в режиме `--docker` падает с явным сообщением; CI-шаг не
  пропускается молча. Локальный запуск без `--docker` не требует Docker.

Скрипт не запускает Dapr и не поднимает адаптер; это делает живая проверка README.

### README автора адаптера

Один README, два явно разделённых маршрута. Автор адаптера, не знакомый с внутренностями ta_vms,
проходит путь до работающего адаптера, не читая исходники `VmsTestSensor` и `VmsBacnet`.

**Local development**

1. **Что такое интеграция.** `integration_id`, `kind`, экземпляр `(integration_id, app_id)`,
   манифест; кто чем владеет: VmsCfg — конфигурация, VmsMap — представление, адаптер — связь с
   оборудованием. Без карты ссылок на внутренние классы ядра.
2. **Что нужно.** .NET 10, Dapr CLI, dev-стек ta_vms, `dotnet new install`.
3. **Генерация.** Команда из корня checkout с `-o dotnet/<Name>` (`--sdkRoot` по умолчанию
   рассчитан на это), `dotnet sln add` для обоих проектов.
4. **SDK — ProjectReference.** Как шаблон ссылается на `VmsIntegration.Contracts`/`Manifest`/
   `Testing`, почему это путь, а не NuGet, и что менять при переносе в другой checkout.
5. **Что сгенерировано.** Файл за файлом, что менять, что оставить.
6. **Манифест.** Виды, поля конфигурации и их проверки (`required`, `pattern`, `min`/`max`,
   `enum`), `identity` (`caller`/`server`/`uuid5` и когда какой), `config_storage`, состояния и
   классы, object types и `parent_token`, команды и `idempotent`, capabilities/extensions,
   `connection_loss_state`, `placeable`; чего манифест не может (права, тревоги, размещение).
7. **Контракт.** Шесть RPC: обязательные и `Discover`; `ValidateConfig` — диагностика, не гейт;
   дедупликация `ExecuteCommand`; `Health` против `last_error`/`invalid_configs`.
8. **Чтение устройств.** `IntegrationDeviceSource`: страницы `ListDevices`/`GetDevice` по своему
   `app_id`, `device-config-changed` как сигнал, `Enabled`, `Generation`, `ConfigRevision`; что
   делать при недоступном VmsCfg (последний набор сохраняется, пустой/частичный не публикуется).
9. **Публикация.** `IDeviceStatePublisher`: снимок и событие, `epoch`/`seq`, `observed_at`,
   `features`, `parts[].parent_token`, `reachable`; снимок не создаёт устройство, гейт карты; что
   публиковать при недоступном оборудовании (состояние связи, а не удаление).
10. **Пример.** Конфигурация → опрос → снимок; команда → событие → состояние; дочерняя часть.
11. **Локальный запуск и отладка.** Env, sidecar (`dapr run`), как убедиться, что адаптер
    зарегистрирован (`ListDeviceKinds`, `Admin → Integrations`, `Health`), как создать устройство
    (`Admin → Devices`), как увидеть снимок и выполнить команду, типичные ошибки (манифест
    отклонён, `FAILED_PRECONDITION`, пустой `request_id`, `UNAVAILABLE`).
12. **Контрактные тесты.** Как запускать, что проверяют общие и собственные тесты, как
    расширять; повтор `(device_id, request_id)` — обязательство адаптера, а не SDK.

**Production deployment**

13. **Сервис и sidecar в compose.** Пара «сервис + sidecar» по образцу `vmstestsensor`, с
    `profiles: [app]`, `app-protocol grpc`, env и портами.
14. **Env и порты.** `APP_ID`, `INTEGRATION_PORT`, `DAPR_CFG_APP_ID`, `PUBSUB_NAME`,
    `DAPR_HTTP_PORT`/`DAPR_GRPC_PORT`; обязательность без fallback.
15. **Профили.** Чем `profiles: [app]` отличается от `[test]`; почему dev-фикстура не стартует с
    обычным `--profile app`.
16. **`.sln`, launch и tasks.** Добавление проектов, конфигурация `.vscode/launch.json` и
    `prepare:`/`dapr:*` задач по образцу `vmslogger`/`vmsbacnet`.
17. **Продуктовый адаптер в `ta_install`.** Compose, `.env`, `push-images.sh`, при необходимости
    Windows `services.json`; для dev-фикстуры — ничего из этого.
18. **Отличие продуктового адаптера от dev-фикстуры.** Продуктовый получает image, установку и
    Windows-манифест; фикстура остаётся за профилем `test` и в установку не входит.

**Ограничения** — один раздел в конце: SDK — project reference, а не NuGet; типизированная
конфигурация только у core-owned вида; `secret` не определён; динамическая регистрация не
отменяет deployment-записи.

README пишется по-английски (это код и документация), шаги проверяются на реально
сгенерированном одноразовом адаптере. Другие документы ссылаются на него, а не повторяют его
инструкции.

### Стенд панели

Новые сценарии `tests/fire-panel/fire_panel_bench.py`; каждый начинается с `quiet_start`,
создаёт своё пространство при необходимости и убирает за собой.

- **`cold` — создание при остановленном адаптере.**
  Остановка и запуск адаптера обёрнуты в `try/finally`: запуск выполняется в любом исходе — и при
  ошибке создания устройства, и при ошибке ожидания, и при падении любой проверки. Основная ошибка
  запоминается; если восстановление тоже упало, его ошибка добавляется к исходной через
  `add_note` (Python 3.11+, проверка `sys.version_info`) и пробрасывается исходная, а не ошибка
  восстановления. На более старом Python ошибка восстановления печатается в `stderr` рядом с
  исходной, а пробрасывается всё равно исходная. Если основной ошибки не было, пробрасывается
  ошибка восстановления. Так в диагностике остаются **обе** ошибки, и сценарий не маскирует
  провал проверки провалом `docker compose start`.
  После запуска готовность подтверждается не кодом возврата `docker compose start`, а
  повторными (раз в секунду) `ListIntegrations` и `Health` с ограниченным таймаутом
  (`FIRE_PANEL_ADAPTER_START_TIMEOUT`, по умолчанию не меньше `3 * POLL + 30` секунд); только
  затем проверяется узел. Если за это время адаптер не зарегистрировался или `Health` не стал
  `healthy`, сценарий падает с диагностикой: время ожидания, последний ответ `ListIntegrations`,
  последний статус `Health`, имя сервиса и подсказка проверить `docker compose logs <service>`.
  `all` останавливается на этой ошибке и не запускает следующие сценарии, чтобы они не работали
  с оставленным остановленным адаптером.
  1. `docker compose stop vmsbacnet vmsbacnet-dapr` (имя приложения настраивается
     `FIRE_PANEL_ADAPTER_SERVICE`, по умолчанию `vmsbacnet`; sidecar останавливается вместе с ним);
     дождаться, что интеграция стала недоступной.
  2. Удалить панель, если была; создать заново через `POST /api/devices`.
  3. Проверить: `GET /api/devices` отдаёт устройство; `GET /api/integrations` показывает
     `available=false` при сохранённой строке экземпляра; `GET /api/integrations/bacnet/health` —
     `unavailable`; канонического узла нет.
  4. В `finally` — `docker compose start vmsbacnet-dapr vmsbacnet`; дождаться `available=true` и
     `health=healthy`.
  5. Проверить, что созданное во время недоступности устройство получило канонический узел,
     зоны и `CONNECTED`.
  6. Оставить панель для следующих сценариев (как `provision`): `Bench` переиспользует её.

  Наблюдаемые состояния адаптера (используются фактические поля и статусы, новых не вводится):

  | Ситуация | `GET /api/integrations` | `GET /api/integrations/{id}/health` | Устройство / узел |
  |---|---|---|---|
  | Интеграция ещё не зарегистрирована | строки `bacnet` нет либо `instances=0`, `available=false` | `unknown`/`unavailable` по тому, что ответил VmsCfg | устройство можно создать, узла нет |
  | Зарегистрирована, адаптер недоступен | строка экземпляра ещё есть, но `availableInstances=0`, `available=false` (после порога stale) | `unavailable` — живых экземпляров нет | устройство в реестре, узла нет |
  | Адаптер запущен, регистрация/инициализация не завершены | `available=false`, heartbeat ещё не обновился | опрос экземпляра не проходит или `ok=false` | узла ещё нет |
  | Адаптер восстановился | `available=true`, `availableInstances≥1` | `healthy` (все живые ответили `ok`) | узел есть, `CONNECTED` |

  Точную семантику `stale`/`available` (порог 90 с — внутренняя константа, `availableInstances`) и
  поведение `Health` при частично живых экземплярах **проверить по коду при реализации**; если
  фактическое поле отличается от таблицы, план правится по факту, а не подгоняется тест. Тест
  ждёт публичные признаки (`available`, статус `Health`) с таймаутом и **не** зашивает число 90
  секунд: это не часть публичной семантики API. Сценарий не удаляет `integration_manifest`:
  состояние «ещё не зарегистрирована» на установленном стеке недостижимо и остаётся в таблице
  только как граница семантики.
- **`enable` — отключение и включение.**
  1. `PUT /api/devices/{id}/enabled {"enabled": false}`; дождаться `DISABLED` на панели и
     отсутствия `CONNECTED`; зоны сохраняют последнее доменное состояние, снимки не применяются.
  2. `PUT ... {"enabled": true}`; дождаться `CONNECTED`, зон и того, что `DISABLED` ушёл.
  3. Проверить, что выключенное устройство не опрашивается: в `Health` адаптера оно не входит в
     `ActiveDevices`, а после включения снимок приходит заново (а не остаётся старым).
- **`reconfigure` — смена адреса во время опроса.**
  1. Прочитать устройство, запомнить `configRevision`.
  2. `PUT /api/devices/{id}` с новым `host` (заведомо недоступный, например `127.0.0.2`) и
     `expectedRevision`; дождаться `OFFLINE` после порога, не раньше.
  3. Проверить: старый снимок не вернул `CONNECTED`, зоны и открытая пожарная тревога сохранены,
     `configRevision` вырос.
  4. Вернуть прежний `host`; дождаться `CONNECTED` и снятия `OFFLINE`; пожарная тревога не
     закрыта. `expectedRevision` — из свежего чтения, иначе 409 (это тоже проверяется).
- **`all`** запускает сценарии в порядке `provision`, `cold`, `enable`, `reconfigure`, `alarm`,
  `prealarm`, `fault`, `point`, `rights`, `outage`, `delete`. `cold` управляет процессом
  адаптера, поэтому `all` требует compose-адаптер; для dev-стека — `--skip cold`. Если `cold`
  не смог восстановить адаптер, он падает и `all` на нём останавливается — последующие сценарии
  не выполняются.
- **`--skip`** принимает список имён через запятую; неизвестное имя — ошибка, а не тихий пропуск.
- **Помощники** в `vmsapi.py`: управление compose (`adapter_stop`/`adapter_start`), чтение
  `integrations()` и `integration_health(id)` (REST-обёртки над `GET /api/integrations` и
  `GET /api/integrations/{id}/health`); `configRevision` уже есть в `device()`. Новых HTTP-маршрутов
  не нужно.
- **README стенда** дополняется: сценарии, требование compose-адаптера для `cold`, `--skip`,
  что делать при F5/dev_stack.

Проверки не различают «адаптер недоступен» и «адаптер ещё стартует» магическим `sleep`:
ожидание идёт по `ListIntegrations`/`Health` и по состояниям карты с таймаутом от `POLL`.

### `devicebench` — палитра и размещение

В `tests/device-integration/DeviceBench/Program.cs` после создания узла и части:

1. **Палитра.** `ListDevices(kind=test_sensor, integration=test)` содержит устройство;
   `ListDeviceKinds` содержит `test_sensor` с `placeable=true`; `GetDeviceNodes` находит
   канонический узел. Это ровно три источника, из которых палитра строит строку.
2. **Размещение.** `UpsertSpace` создаёт временное пространство (`kind=map`,
   `real_coordinates=true`); `UpsertDevicePlacement` ставит устройство с координатами `Lat`/`Lon`
   (это координаты **записи размещения**, а не камерная модель). «Нет геометрии» в этом плане
   означает отсутствие именно камерной геометрии — `height_m`/`heading_deg`/`hfov_deg`/`range_m` —
   а не отсутствие координат. Проверяется:
   - `ListDevicePlacements` возвращает ожидаемую запись, привязанную к правильному `device_id` и
     `space_id`;
   - `device_node_id` указывает на канонический узел устройства (`canonical.Id`), `node_id`
     непустой и принадлежит реплике;
   - `kind` — `test_sensor`, камерной геометрии у записи нет;
   - `RemoveDevicePlacement` снимает строку, не трогая канонический узел.
   Затем размещение ставится снова и остаётся до удаления устройства — так проверяется каскад:
   после `DeleteDevice` в `ListDevicePlacements` строки нет, а реплика исчезла.
   `RemoveSpace` убирает пространство в конце.
3. **Состояние и команда** остаются как есть; размещение проверяется до команды, чтобы ошибка
   размещения не маскировалась состоянием.
4. **Удаление** устройства в конце снимает узел и оставшуюся реплику; каскад проверяется по
   `ListDevicePlacements`: строки второго размещения больше нет.

`tests/device-integration/README.md` описывает новые шаги и что они доказывают: строка палитры,
одно действие размещения и состояние проходят без правок VmsMap/web_srv.

### Playwright

Два разных результата, и они не подменяют друг друга:

- **Обычный Demo smoke** — `node tests/demo/gui/check_gui.cjs`. Секция «панель из палитры»
  выполняется, только если `GET /api/devices?kind=fire_panel` вернул хотя бы одну панель: фильтр
  вида `fire_panel`, клик по строке, подсказка над картой, клик по карте, реплика с именем
  `... repN`; затем реплика удаляется. Если панели нет — `check` пишет «skipped: no panel
  provisioned» и не валит прогон. Этот прогон допустим без панели.
- **Строгая приёмка D6** — `REQUIRE_FIRE_PANEL=1 node tests/demo/gui/check_gui.cjs`. В этом режиме
  отсутствие панели в палитре — **ошибка**, а не пропуск: панель обязана присутствовать,
  отображаться в палитре и размещаться через GUI. Только этот прогон считается доказательством
  GUI-критерия D6; прогон без панели им не является.

Ad-hoc (не коммитится): `Admin → Devices` — создать `test_sensor`, открыть универсальную форму,
изменить значение, отключить, удалить; палитра показывает `OFFLINE` у панели при остановленном
`VmsBacnet`. Сценарий пишется в `/tmp`, как в D4/D5.

Строгий прогон требует demo-мир, OnvifSim и панель, созданную стендом
(`fire_panel_bench.py provision`), и выполняется в живой проверке D6.

### Документы и ревью

- **`dotnet/templates/ta-vms-integration/README.md`.** Единственное руководство автора адаптера,
  с двумя маршрутами — Local development и Production deployment; другие документы ссылаются на
  него, а не повторяют инструкции.
- **`docs/maps/devices.md`.** Добавить раздел «Writing an adapter»: шаблон, README, контрактные
  тесты, `devicebench`, чего ядро не требует менять. Обновить ограничения: SDK — project reference,
  `VmsOnvif` ещё не на контракте, `secret` не определён.
- **`docs/maps/states-and-alarms.md`.** Первый раздел переписать с «камеры» на «устройства»:
  `device-config-changed` вместо `server-config-changed` для узлов, канонический узел под сервером
  у камеры и в корне у manifest-driven вида, `EnsureDeviceAsync`/`EnsurePartsAsync`,
  `DeviceSnapshotGate`, `DISABLED`; камерные детали (presence, диаграммы, `CONNECTED`) оставить, но
  пометить как камерные; права — опорная реплика у камеры, любая гео-реплика у остальных;
  сослаться на `devices.md` за общим путём.
- **`docs/maps-and-plans.md`.** Заменить «placement write checks the camera exists через
  `GetCamera`» на `IDeviceCatalog.GetAsync` и явно сказать, что размещение — любого вида.
- **`docs/future_plans/legacy/11-devices.md`.** Закрывающая пометка сверху: все три темы
  реализованы D1–D6; актуальные документы — `docs/maps/devices.md`, `docs/maps-and-plans.md`; файл
  остаётся историей решений 2026-11/12, разделы ниже описывают состояние до платформы.
- **`docs/README.md`.** Строка об открытом плане D6; ссылка на README шаблона в разделе системы
  или работы (одна строка, без дублирования).
- **`docs/plans/device-integration.md`.** Раздел D6: ссылка на этот план, решения и отклонения
  (база D5, `VmsOnvif` вне контракта, трактовка «синтетический адаптер по шаблону»), чекбоксы.
- **`docs/future_plans/40-vmsonvif-device-contract.md`** — переход `VmsOnvif` на
  `DeviceIntegration`: регистрация, манифест `onvif`/`camera`, capabilities `ptz`/`video_stream`,
  контрактные тесты; что осталось на камерном пути.
- **`docs/future_plans/41-integration-sdk-distribution.md`** — публикация
  `VmsIntegration.Contracts`/`Manifest`/`Testing` как NuGet и шаблона вне checkout; сейчас шаблон
  работает только внутри репозитория.
- **Ревью «камера vs устройство».** Пройти по списку мест и записать в этом плане таблицу:
  `ICameraCatalog` (калибровка, presence, retention, диаграммы, demo), `CameraNodeService`
  (`EnsureCameraAsync` для камерных вызывающих), `SpatialDb` (геометрия), `DeviceSettingsService`
  (arming), `CameraGeoFollower`, `CameraPresenceSweep`, `VmsCfg.CameraLifecycleHandler`,
  `web_srv.CameraManager`, `VmsOnvif`. Для каждого: намеренно камерное (видео, PTZ, ONVIF,
  калибровка), случайное (общий путь всё ещё называет камеру), future_plans. Случайное чинится в
  D6; найденное, но не следующее — в `40`/`41` или `39`.

## Ревью «камера vs устройство»

Пройдены места, где камерная специализация ещё видна. Случайных камерных ветвей в общем пути
(`DeviceNodeService`, `GenericDeviceTranslator`, `DeviceRegistryStorage`, `DevicesController`,
`GenericDeviceForm`) не найдено: камера отличается типом конфигурации и своим рабочим местом, а не
копией общего механизма.

| Место | Что делает | Классификация | Действие |
|---|---|---|---|
| `VmsCfg.CameraLifecycleHandler`, `CameraSetup` в `oneof`, камерные контроллеры | типизированная конфигурация и побочные эффекты камеры | намеренно: core-owned вид | нет |
| `VmsMap.ICameraCatalog` в `CameraNodeService`, `CameraPresence*`, `CameraGeoFollower`, `DeviceDiagramService`, `RetentionEventSubscriber`, `AnalyticsEventSubscriber`, `DemoSeeder`, калибровочная часть `SpatialDb` | камерные имена частей, presence, наведение, диаграммы, видео-тревоги, демо-мир, калибровка | намеренно: видео/PTZ/ONVIF-домен | нет |
| `DeviceResyncService.LegacyCameraPassAsync` / `LegacyArmingImporter` | импорт режима охраны из legacy-колонок VmsCfg | переходное, только для старых установок | `future_plans/23` |
| `DeviceResyncService` добавляет `camera` в набор видов каталога | страховка, если встроенный манифест камеры не вернулся | намеренно до регистрации `VmsOnvif` | `future_plans/40` |
| `DeviceSnapshotGate` принимает камерный снимок без `generation`/`config_revision` | старый wire shape камерного пути | намеренно до контракта `VmsOnvif` | `future_plans/40` |
| `web_srv.CameraManager`, `CameraDeviceDetail`, камерные страницы | рабочее место камеры, потоки и discovery | намеренно | нет |
| `SpatialController` — комментарии «worlds cameras are placed in» | формулировка до D5 | случайное, только текст | исправлено в D6 |
| `docs/maps-and-plans.md` (`GetCamera`), `docs/maps/states-and-alarms.md` (камерный первый раздел) | документация до D5 | случайное | шаг 8 |
| `VmsOnvif` не реализует `DeviceIntegration` | камера ещё на камерном пути | отложено | `future_plans/40` |

`DeviceDiagramService` остаётся камерным по источнику модели (`device_infos` наполняет камера);
обобщение — `future_plans/39`. `children_placeable` и размещение частей не-камерных видов уже
записаны там же.

## Контракты

### `template.json` (эскиз)

```json
{
  "$schema": "http://json.schemastore.org/template",
  "author": "treealarm",
  "identity": "TreeAlarm.Vms.Integration",
  "name": "ta_vms device integration adapter",
  "shortName": "ta-vms-integration",
  "sourceName": "Company.Integration",
  "tags": { "language": "C#", "type": "project" },
  "sources": [
    { "source": "./", "target": "./", "exclude": [ ".template.config/**", "README.md" ] }
  ],
  "symbols": {
    "integration": { "type": "parameter", "datatype": "text", "defaultValue": "company",
                     "replaces": "__INTEGRATION__" },
    "kind":        { "type": "parameter", "datatype": "text", "defaultValue": "company_sensor",
                     "replaces": "__KIND__" },
    "port":        { "type": "parameter", "datatype": "text", "defaultValue": "5160",
                     "replaces": "__PORT__" },
    "sdkRoot":     { "type": "parameter", "datatype": "text", "defaultValue": "..",
                     "replaces": "__SDK_ROOT__" },
    "sdkRootTests":{ "type": "parameter", "datatype": "text", "defaultValue": "../..",
                     "replaces": "__SDK_ROOT_TESTS__" }
  }
}
```

### Сгенерированный `manifest.yml` (схема)

```yaml
integration:
  id: __INTEGRATION__
  api_version: 1
kinds:
  - kind: __KIND__
    title_key: deviceKind.__KIND__
    icon: sensor
    container: root
    config_storage: generic
    config_schema_version: 1
    connection_loss_state: OFFLINE
    identity:
      rule: server
    config:
      - { name: label, type: string, required: true, pattern: '.{1,64}' }
      - { name: value, type: integer, required: false, default_value: '0', min: '0', max: '1000' }
    features: [telemetry]
    capabilities: []
    extensions: []
    states:
      - { code: SAMPLE_OK,    class: normal }
      - { code: SAMPLE_ALARM, class: alarm }
    object_types:
      - { kind: sensor, title_key: deviceObject.sensor }
    map:
      placeable: true
      children_placeable: false
    commands:
      - { id: ping, title_key: command.ping, idempotent: true, params: [] }
      - id: set_value
        title_key: command.setValue
        idempotent: true
        timeout_seconds: 5
        params:
          - { name: value, type: integer, required: true, min: '0', max: '1000' }
```

### `docker-compose.yml` — фрагмент для README

Шаблон не правит корневой compose. README даёт пару «сервис + sidecar» по образцу
`vmstestsensor`, с `profiles: [app]`, `app-protocol grpc`, `APP_ID`, `INTEGRATION_PORT`,
`DAPR_CFG_APP_ID`, `PUBSUB_NAME`, `DAPR_HTTP_PORT`/`DAPR_GRPC_PORT`.

### `vmsapi.py` — новые помощники стенда

```python
def adapter_stop(service: str) -> None
def adapter_start(service: str) -> None
def integrations(self) -> list[dict]
def integration_health(self, integration_id: str) -> dict
```

`adapter_stop`/`adapter_start` — `docker compose stop/start <service>` из корня репозитория;
ошибка docker — понятное исключение с подсказкой `--skip cold`. `integrations`/
`integration_health` — REST-чтение фактических статусов для таблицы состояний `cold`.

### `devicebench` — новые вызовы

```csharp
var space = await map.UpsertSpaceAsync(new Space { Name = $"bench {deviceId:N}", Kind = SpaceKind.Map,
                                                    RealCoordinates = true });
await map.UpsertDevicePlacementAsync(new DevicePlacement { DeviceId = deviceId, SpaceId = space.Id,
                                                           Lat = ..., Lon = ... });
var placements = await map.ListDevicePlacementsAsync(new Empty());
var placement = placements.Placements.Single(p => p.DeviceId == deviceId);
// Lat/Lon belong to the placement row; "no geometry" means no camera height/heading/hfov/range.
// kind == test_sensor; SpaceId == space.Id; NodeId != ""; DeviceNodeId == canonical.Id;
// HeightM/HeadingDeg/HfovDeg/RangeM are all absent.
await map.RemoveDevicePlacementAsync(new DevicePlacementRequest { DeviceId = deviceId,
                                                                   SpaceId = space.Id });
// A second placement stays until DeleteDevice, so the cascade is checked too.
await map.UpsertDevicePlacementAsync(new DevicePlacement { DeviceId = deviceId, SpaceId = space.Id,
                                                           Lat = ..., Lon = ... });
// ... DeleteDevice ...
// placements after DeleteDevice: no row for deviceId
await map.RemoveSpaceAsync(new SpaceRequest { SpaceId = space.Id });
```

## Шаги (каждый — отдельный коммит)

Чекбокс отмечается в этом файле сразу после проверки шага, в том же коммите. Пуш и мерж — только по
просьбе пользователя.

- [x] **1. План в репозитории.** Этот файл; ссылка из раздела D6
  `docs/plans/device-integration.md`; строка в `docs/README.md`;
  `docs/future_plans/40-vmsonvif-device-contract.md`,
  `docs/future_plans/41-integration-sdk-distribution.md` и обе строки в
  `docs/future_plans/README.md`. Кода нет.
- [x] **2. Шаблон и smoke-проверка.** `dotnet/templates/ta-vms-integration`: `.template.config`,
  сервис, `manifest.yml`, `Dockerfile`, `dapr.yaml`, `Tests/` (контрактные и собственные тесты,
  включая дедупликацию по `TimeProvider`, выключенное устройство, `Generation`/`ConfigRevision` и
  недоступный VmsCfg); `tests/device-integration/check-template.sh` с режимом `--docker`;
  шаг `--docker` в `.github/workflows/tests.yml`. Проверка: сгенерировать `Acme.Integration`,
  `dotnet test` зелёный, плейсхолдеров нет, `docker build` образа сгенерированного адаптера
  успешен, временный образ и проект удалены.
- [x] **3. README автора адаптера.** `dotnet/templates/ta-vms-integration/README.md` с двумя
  маршрутами — **Local development** и **Production deployment** — по разделам выше; ссылки из
  `docs/README.md` и `docs/maps/devices.md`. Проверка: пройти README на одноразовом адаптере,
  сгенерировать, собрать, запустить с sidecar, зарегистрировать, создать устройство и увидеть его
  в `Admin → Devices`.
- [x] **4. Стенд панели: новые сценарии.** `fire_panel_bench.py`: `cold` (остановка/запуск в
  `try/finally`, обе ошибки в диагностике, готовность по `ListIntegrations` + `Health`, затем
  узел), `enable`, `reconfigure`, `--skip`, порядок `all`; `vmsapi.py` —
  `adapter_stop`/`adapter_start`/`integrations`/`integration_health`;
  `tests/fire-panel/README.md`. Проверка: `all` на compose-стеке с `bacnetsim` и `VmsBacnet`.
- [x] **5. `devicebench`: палитра и размещение.** Шаги `ListDevices`/`ListDeviceKinds`/
  `GetDeviceNodes`, `UpsertSpace`/`UpsertDevicePlacement`/`ListDevicePlacements`/
  `RemoveDevicePlacement`/`RemoveSpace`; проверки записи, устройства/пространства, `device_node_id`,
  отсутствия камерной геометрии и каскада; `tests/device-integration/README.md`. Проверка:
  `docker compose --profile app --profile test up -d`, `docker compose wait devicebench` → 0.
- [x] **6. Playwright: панель из палитры.** Условная секция в `tests/demo/gui/check_gui.cjs` и
  строгий режим `REQUIRE_FIRE_PANEL=1`; ad-hoc сценарий `Admin → Devices` в `/tmp`;
  `tests/demo/gui/README.md` — как прогнать оба режима. Проверка: обычный smoke зелёный с панелью
  и без; строгий прогон с панелью зелёный, без панели — падает; ad-hoc сценарий зелёный.
- [x] **7. Ревью «камера vs устройство».** Пройти по списку мест из раздела выше; таблица
  «намеренно / случайное / future_plans» в этом файле; мелкие исправления случайных швов; новые
  пункты в `40`/`41`/`39`, если нашлись. Тесты затронутых проектов зелёные.
- [x] **8. Документы.** `docs/maps/devices.md`, `docs/maps/states-and-alarms.md`,
  `docs/maps-and-plans.md`, `docs/future_plans/legacy/11-devices.md`; сверка терминов и ссылок;
  `grep` на `camera_placement`, `GetCamera`, `server-config-changed` в местах, где уже должно быть
  общее; `BACNET_PANELS_FILE` и `init_files/bacnet` отсутствуют.
- [x] **9. Финализация.** Полный прогон тестов, стендов и Playwright; чекбоксы этого плана и
  раздела D6; удалить одноразовый сгенерированный адаптер; проверить, что `docker compose` и
  `docs/README` не противоречат друг другу.

## Тесты

- `dotnet build dotnet/ta_vms.sln`.
- `dotnet test dotnet/VmsIntegration.Contracts.Tests`, `VmsBacnet.Tests`, `VmsTestSensor.Tests`,
  `VmsMap.Tests` (с `VMS_MAP_TEST_DSN`), `VmsCfg.Tests` (с `VMS_CFG_TEST_DSN`), `web_srv.Tests`.
- `tests/device-integration/check-template.sh`: `dotnet new install` → `dotnet new` →
  `dotnet test` сгенерированного адаптера; отсутствие плейсхолдеров; в режиме `--docker` —
  `docker build` образа сгенерированного адаптера и удаление образа/каталога в `trap`; в CI — тот
  же скрипт с `--docker`.
- Сгенерированные `IntegrationServiceTests`: дедупликация в пределах окна — ответ прежний,
  значение устройства не изменилось, новых `device-event`/снимков нет; повтор с другими
  параметрами тоже не меняет значение; новый `request_id` выполняет команду; выключенное
  устройство отвергается; `Generation`/`ConfigRevision` в снимке, после изменения конфигурации
  ревизия растёт, поколение остаётся; недоступный VmsCfg сохраняет последний набор, не публикует
  пустой и не выдаёт сохранение состояния за свежесть конфигурации; сбой публикации перехода не
  теряет его, повтор идёт после паузы, порядок переходов сохраняется, а остановка во время паузы
  завершает poller.
- `devicebench` (compose, профиль `test`): регистрация → создание → узел → часть → палитра
  (`ListDevices`/`ListDeviceKinds`/`GetDeviceNodes`) → размещение (`Upsert`/`List`/`Remove`) →
  состояние → тревога → команда → удаление; у размещения проверяются устройство, пространство,
  `device_node_id`, отсутствие камерной геометрии и каскад.
- `fire_panel_bench.py all` (compose, профили `app` и `bacnet`): прежние сценарии плюс `cold`
  (готовность по `ListIntegrations` + `Health` с ограниченным таймаутом и диагностикой,
  восстановление в `try/finally`, остановка `all` при неудаче), `enable`, `reconfigure`; 409 на
  устаревшую `expectedRevision` в `reconfigure`.
- Frontend: `npm test` и `npm run build` — существующие тесты не регрессируют; новых
  пользовательских компонентов D6 не добавляет.
- Playwright: `node tests/demo/gui/check_gui.cjs` (обычный smoke, панель необязательна) и
  `REQUIRE_FIRE_PANEL=1 node tests/demo/gui/check_gui.cjs` (строгая приёмка — панель обязательна);
  ad-hoc `Admin → Devices`.

## Проверка вживую

Инфраструктура: `docker compose up -d postgres rabbitmq mediamtx db-init`, Keycloak :8080,
`scripts/dev-up.sh --build`; для панели — `docker compose --profile bacnet up -d bacnetsim`;
для синтетики — профиль `test`.

1. **Шаблон.** `dotnet new install dotnet/templates/ta-vms-integration`; `check-template.sh
   --docker` собирает и тестирует одноразовый `Acme.Integration`, затем собирает его образ и
   удаляет образ и каталог; сгенерировать адаптер в `dotnet/`, добавить в `.sln`, поднять sidecar;
   адаптер регистрируется, виден в `Admin → Integrations` с версией и манифестом; устройство
   создаётся через `Admin → Devices`, узел появляется, состояние меняется, команда `set_value`
   доходит; удалить устройство; проект и записи deployment убрать после проверки.
2. **Панель.** `fire_panel_bench.py all` на compose-адаптере: `cold` (адаптер остановлен, устройство
   создано, `available=false` и `health=unavailable`, затем запуск в `finally`, ожидание
   `available=true` и `health=healthy` с ограниченным таймаутом, узел и `CONNECTED`; при неудаче —
   диагностика и остановка `all`), `enable` (`DISABLED` → `CONNECTED`), `reconfigure` (`OFFLINE`
   при недоступном `host`, восстановление, пожар не закрыт), прежние сценарии.
3. **Синтетика.** `docker compose --profile app --profile test up -d`, `docker compose wait
   devicebench` → 0; в логе видны палитра и размещение с проверками привязки и каскада.
4. **GUI.** Demo-мир + OnvifSim: обычный `check_gui.cjs` зелёный; со строгим
   `REQUIRE_FIRE_PANEL=1` панель, созданная стендом, обязана найтись в палитре и поставиться
   кликом; ad-hoc `Admin → Devices`: создание/правка/отключение/удаление `test_sensor`.
5. **Документы.** Прочитать `devices.md`, `states-and-alarms.md`, README шаблона и раздел D6
   главного плана против кода; `psql`: в `ta_map` нет `camera_placement`; в репозитории нет
   `BACNET_PANELS_FILE` и `init_files/bacnet`.
6. **CI.** Прогон `.github/workflows/tests.yml` с шагом шаблона (после пуша — по просьбе).

**Выполнено 2026-12-12.** Шаблон собран и проверен: `check-template.sh` (12 тестов) и
`--docker` (образ `acme-integration-smoke`, затем удалён); сгенерированный `Acme.Integration`
поднят с sidecar, зарегистрировался, устройство создано и прошло путь `SAMPLE_OK` →
`SAMPLE_ALARM`, команда `set_value` дошла, строка видна в `Admin → Devices`. После этого
`FakeCfgService` получил очередь ошибок `ListDevices`, а в шаблоне появились тесты дедупликации,
выключенного устройства, `Generation`/`ConfigRevision` и недоступного VmsCfg.

Стенд панели: `provision`, `cold`, `enable`, `reconfigure` и `all` зелёные на compose-стеке
(`bacnetsim`, `VmsBacnet`); `cold` останавливает и поднимает пару `vmsbacnet`+`vmsbacnet-dapr`,
готовность ждёт по `ListIntegrations` и `Health`, а `reconfigure` проверяет 409 на старую
`configRevision` и сохраняет открытую тревогу. `devicebench` завершился 0 и прошёл палитру и
размещение синтетического вида, включая отсутствие камерной геометрии и каскад. GUI: обычный
`check_gui.cjs` — 38/38, строгий `REQUIRE_FIRE_PANEL=1` — 38/38; без панели строгий прогон падает
на панельной проверке (34/35, exit 1), что и требуется. Ad-hoc `Admin → Devices` создал,
отредактировал, отключил и удалил `test_sensor` через универсальную форму.

### Правки по ревью после реализации

Ревью ветки нашло четыре пункта; все исправлены, границы D6 не расширялись.

| Замечание | Исправление |
|---|---|
| Команда без `request_id` выполнялась без дедупликации | `IntegrationService` отвергает пустой `request_id` с ошибкой `request_id is required: a command without it cannot be retried safely`; тест `ACommandWithoutARequestIdIsRefused` |
| Переход состояния мог потеряться: событие несло только `device_id`, а поллер читал состояние позже, уже после следующей команды | `StateChanged` несёт неизменяемый `DeviceTransition` (состояние, `Generation`, `ConfigRevision`), зафиксированный в критической секции команды; `SamplePoller` складывает переходы в очередь и публикует их в порядке выполнения. Тесты: `ATransitionKeepsTheStateItCaused`, `ConcurrentCommandsEachCaptureTheirOwnTransition`, `ThePollerPublishesTransitionsInExecutionOrder` |
| Smoke-скрипт с постоянным тегом мог удалить уже существовавший образ разработчика | тег включает PID запуска: `acme-integration-smoke:$$`; `trap` удаляет только свой образ |
| CI не запускался при изменении самого smoke-скрипта | `tests/device-integration/**` добавлен в `paths` для `pull_request` и `push` |
| Сбой публикации события терял переход: `TryDequeue` выполнялся до публикации | `SamplePoller` делает `TryPeek`, публикует и снимает переход только после успеха; при ошибке — пауза и повтор, более поздний переход ждёт в очереди. Тесты: `AFailedTransitionIsRetriedBeforeTheNextOne`, `ThePollerStopsWhileWaitingToRetry` |

Шаблонный smoke после правок: 18 тестов зелёные; `--docker` собрал образ
`acme-integration-smoke:<pid>` и удалил его вместе со сгенерированным проектом. README шаблона
дополнен отказом на пустой `request_id`, правилом «переход фиксируется при выполнении команды,
публикуется очередью поллера» и повтором неотправленного перехода.

- Smoke шаблона проходит в CI: генерация, `dotnet test`, `docker build`, очистка образа и проекта;
  плейсхолдеров в результате нет.
- README пройден на одноразовом адаптере вживую: регистрация, устройство, снимок, команда.
- `fire_panel_bench.py all` зелёный на compose, включая `cold` с `try/finally`, ограниченным
  ожиданием готовности по `ListIntegrations`+`Health`, диагностикой при неудаче и остановкой `all`,
  если адаптер не восстановился; созданное в простое устройство после восстановления получает узел.
- `docker compose wait devicebench` → 0; палитра и размещение синтетического вида проверены,
  включая отсутствие камерной геометрии и каскад.
- Обычный `check_gui.cjs` зелёный без обязательной панели; строгий
  `REQUIRE_FIRE_PANEL=1 check_gui.cjs` зелёный и без панели падает.
- Документы не противоречат коду; `camera_placement`, `BACNET_PANELS_FILE`, `init_files/bacnet`
  отсутствуют; `../ta_install` не менялся.

## Документация и future_plans

- `docs/plans/device-integration.md` — раздел D6: ссылка, решения, отклонения, чекбоксы.
- `docs/README.md` — D6 как открытый план; строка о README шаблона.
- `docs/maps/devices.md` — «Writing an adapter», ограничения, ссылка на шаблон и `devicebench`.
- `docs/maps/states-and-alarms.md` — общий путь устройств вместо камерного.
- `docs/maps-and-plans.md` — размещение любого вида и `IDeviceCatalog`.
- `docs/future_plans/legacy/11-devices.md` — пометка «реализовано платформой, актуально там-то».
- `docs/future_plans/40-vmsonvif-device-contract.md`, `41-integration-sdk-distribution.md`.
- `../ta_install` — изменений нет.

## Вне D6

Границы не расширяются: `VmsOnvif` не переводится на `DeviceIntegration`; NuGet-публикации SDK
нет; универсальные `Discover`/`ProbeDevice`/`GetObjects` в GUI не добавляются; новая
геометрическая функциональность не вводится; `../ta_install` не переделывается без реальной
необходимости; ревью «камера vs устройство» не превращается в рефакторинг. Найденное, но не
блокирующее критерии D6, фиксируется в future_plans.

- Регистрация `VmsOnvif` в контракте и его capabilities — `future_plans/40`.
- NuGet-публикация SDK и шаблон вне checkout — `future_plans/41`.
- Универсальный `Discover`, `ProbeDevice`, `GetObjects` в GUI — `future_plans/36`.
- Диаграммы не-камерных видов, `children_placeable`, виртуализация палитры — `future_plans/39`.
- Формальная спецификация схемы extensions и семантика `secret` — главный план, ограничения.
- Hot-plug интеграций без deployment-записей.

## Риски

- **Шаблон разойдётся с SDK.** CI гоняет smoke-скрипт (с `--docker`) на каждое изменение
  `dotnet/**`; README — проза, его проверяет только живой прогон D6.
- **Docker-сборка в CI дороже `dotnet test`.** Она тянет базовые образы `dotnet/sdk` и
  `dotnet/aspnet`; шаг ограничен таймаутом job, временный образ удаляется в `trap`, но при
  отсутствии Docker на runner шаг падает явно. Если стоимость окажется непропорциональной, шаг
  можно оставить только в живой проверке — это изменение фиксируется в плане, а не молчаливым
  пропуском.
- **`dotnet new install` трогает кэш шаблонов.** Скрипт изолирует `DOTNET_CLI_HOME`; без этого
  повторный прогон в CI/локально мог бы брать старую версию.
- **Шаблон предполагает `-o dotnet/<Name>`.** Dockerfile и `--sdkRoot` рассчитаны на checkout;
  внешний репозиторий без NuGet не соберётся — это явно записано в README и `41`.
- **`cold` управляет процессом адаптера.** На dev-стеке (F5/`dev_stack.py`) сценарий неприменим;
  `--skip cold` документирован, а `all` на compose — основной прогон. Остановка и запуск — в
  `try/finally` с ограниченным ожиданием готовности; если упали и проверка, и восстановление, в
  диагностике остаются обе ошибки, а если адаптер не восстановился — `cold` падает и `all` не
  запускает следующие сценарии. `add_note` требует Python 3.11+; на стенде 3.14, но скрипт всё
  равно проверяет версию и на старом Python печатает ошибку восстановления в `stderr`, сохраняя
  исходную.
- **Старые снимки при недоступном VmsCfg.** Сохранение последнего набора — не утверждение, что
  конфигурация актуальна: адаптер продолжает отчёт о железе с последними
  `Generation`/`ConfigRevision`, а гейт VmsMap отбрасывает снимок, если каталог ушёл вперёд. При
  длительном недоступном VmsCfg это осознанное поведение «работать на последней конфигурации», а
  не обещание свежести; после восстановления набор и пары заменяются.
- **Тесты `cold` не зашивают внутренний stale-порог.** Проверки ждут публичные `available` и
  статус `Health`; число 90 секунд остаётся деталью реализации и сверяется по коду, а не
  превращается в контракт теста.
- **`all` стал длиннее.** Добавляются stop/start и ожидания порога; таймауты берутся из `POLL`, а
  не из фиксированных пауз.
- **`reconfigure` может быть флаки.** Недоступный `host` и ожидание `OFFLINE` зависят от порога
  адаптера; тест ждёт состояния карты, а не времени, и возвращает `host` в `finally`.
- **`enable` и снимки в полёте.** Гейт VmsMap отбрасывает снимки выключенного устройства, но
  проверка ждёт `DISABLED` до отправки следующего шага, чтобы не ловить промежуточное состояние.
- **Строгий Playwright зависит от стенда.** `REQUIRE_FIRE_PANEL=1` падает без панели — это
  намеренно: обычный smoke без панели GUI-критерий D6 не доказывает. Панель создаётся
  `fire_panel_bench.py provision` до строгого прогона.
- **`FakeCfgService` меняется ради тестов шаблона.** Очередь ошибок `ListDevices` расширяет общий
  тестовый хелпер; поведение production-кода не меняется, но правка затрагивает SDK-тесты.
- **Ревью может раздуться.** Границы зафиксированы списком мест; найденное вне списка и не
  следующее уходит в future_plans, а не чинится в D6.
- **Порядок мержа.** D6 стоит на D5; если D5 изменится по ревью, D6 перебазируется, а не
  дублирует его правки.
