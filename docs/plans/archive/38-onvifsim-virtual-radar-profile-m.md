# Виртуальный ONVIF-радар: M8 — соответствие Profile M

**Начат 2026-12-19.** Ветка `virtual-radar/m8-profile-m` в `../OnvifSim` от `main`
(`virtual-radar/m6-client-docs` и `virtual-radar/m7-aircraft` влиты в `main` и запушены) и такая же
ветка в этом репозитории.

**Где делается.** Код — в соседнем репозитории `../OnvifSim`; здесь — план и его отметки. Пути к
коду ниже — относительно OnvifSim. Исходная таблица соответствия и раздел «Соответствие Profile M» —
в [`30-onvifsim-virtual-radar.md`](archive/30-onvifsim-virtual-radar.md).

**Зачем.** MVP радара публиковал метаданные в форме Profile M, но реализовывал подмножество
обязательных интерфейсов и не заявлял соответствие профилю. M8 закрывает обязательный набор
Profile M по device conformance spec 21.12 (ревизия `c7b7b65b292a86e0a403334f41ec5fc8c5466dd8`):
scope `onvif://www.onvif.org/Profile/M`, discovery-mode и scope setters, `SystemReboot`,
`AddConfiguration`/`RemoveConfiguration`, CRUD аналитических модулей и их опций, Event-сервис с
событиями профиля/конфигурации и транспорт RTP/RTSP/HTTP/TCP и RTP/RTSP/HTTPS/TCP. После M8 радар
называется Profile M-устройством; открытый режим без `users` остаётся документированным
послаблением симулятора.

**Границы.** Меняется только радар (камеры не становятся Profile M-устройствами); транспорт и
аутентификация камер продолжают работать без изменений. Правила Profile T (CreateProfile/DeleteProfile,
MQTT, правила, доп. метаданные лиц/номеров и т. п.) в M8 не входят, если не требуются
обязательным набором Profile M; из контрактов не пересобирается WSDL — все нужные операции уже
сгенерированы из ONVIF 26.06.

## Решения, зафиксированные до кода

1. **Состояние ONVIF-настроек радара хранится в `RadarModel`** и сохраняется в файл мира, как
   настройки камер, изменённые по ONVIF:
   - `Scopes` — настраиваемые scope-параметры; `null` — значение по умолчанию
     (`onvif://www.onvif.org/location/OnvifSim`), пустой список — их нет. Фиксированные scope
     вычисляются из id/имени: `Profile/M`, `type/analytics`, `hardware/OnvifSim-Radar`,
     `name/<имя>`.
   - `DiscoveryMode` (`discoverable`/`nonDiscoverable`, по умолчанию `discoverable`).
   - `ProfileConfigurations` — набор типов конфигураций фиксированного профиля «Radar View»
     (`VideoSource`, `VideoEncoder`, `Analytics`, `Metadata`); `null` — все четыре, пустой список —
     профиль без конфигураций. `ProfileName` — `null` означает «Radar View».
   - `Metadata` (`RadarMetadataModel`: `Name`, `Analytics`, `EventTopicExpression`,
     `EventTopicDialect`) — настройки конфигурации `Metadata_1`; `null` — значения по умолчанию
     (`Metadata`, `Analytics=true`, без фильтра событий).
   - `AnalyticsModuleName` — имя единственного экземпляра поддерживаемого модуля
     `ons:GroundTruth` (не более одного); `null` — модуля нет.
   Старые файлы без этих полей читаются как прежнее поведение; валидация мира проверяет URI
   scope, допустимые типы конфигураций, уникальность, длины строк/списков.
2. **Scope и discovery.** `GetScopes` отдаёт фиксированные scope как `Fixed` (они не удаляются),
   настраиваемые — как `Configurable`. `SetScopes` заменяет только настраиваемые, `AddScopes`
   добавляет новые (дубликаты не плодятся, лимит 32 настраиваемых), `RemoveScopes` удаляет только
   настраиваемые; удаление фиксированного — `ter:OperationProhibited/FixedScope`, отсутствующего —
   `ter:InvalidArgVal/NoScope`. Scope — абсолютный URI (RFC 3986), не длиннее 255 символов.
   `SetDiscoveryMode` в режиме `NonDiscoverable` исключает радар из ответов Probe и из Hello/Bye;
   переход в него отправляет Bye, обратный — Hello. Изменение scope отправляет Hello; Probe
   фильтрует по актуальным scope, включая `Profile/M` у радара.
3. **Event-сервис радара — тот же pull-point Event-сервис** (`EventHandlers`, `PullPointHandlers`,
   `SubscriptionManagerHandlers`), обобщённый на устройство (камера или радар): у радара нет
   motion/device-событий, но есть `GetServiceCapabilities` (`MaxPullPoints` ≥ 2), `GetEventProperties`
   с деревом `tns1:Media/ProfileChanged` и `tns1:Media/ConfigurationChanged`, `CreatePullPointSubscription`,
   `PullMessages`, `SetSynchronizationPoint`, `Renew`, `Unsubscribe`. События:
   - `Media/ProfileChanged` (Source `Token` = токен профиля) — после успешных
     `AddConfiguration`/`RemoveConfiguration`;
   - `Media/ConfigurationChanged` (Source `Token`, `Type`) — после `SetMetadataConfiguration`
     (`Metadata_1`, `Metadata`) и после успешных `CreateAnalyticsModules`,
     `ModifyAnalyticsModules`, `DeleteAnalyticsModules` (`VideoAnalytics_1`, `Analytics`).
   События ставятся в очередь только подписчикам этого радара с подходящим фильтром; не-property
   события не шлют начального состояния. `GetServices` радара включает Event-сервис, а
   `GetCapabilities` радара — категорию Events.
4. **Media2-конфигурации профиля становятся изменяемыми.** Профиль остаётся `fixed=true` (его
   нельзя удалить), но `AddConfiguration`/`RemoveConfiguration` добавляют/убирают конфигурации
   по типу (`VideoSource`, `VideoEncoder`, `Analytics`, `Metadata`), игнорируют `All` в
   `AddConfiguration` и очищают профиль при `RemoveConfiguration` с `All`; неизвестные токены
   проверяются на соответствующий токен конфигурации, удаление отсутствующей конфигурации
   игнорируется. `AddConfiguration` с `Name` переименовывает профиль. Get-операции учитывают
   `ProfileToken`: если запрошенная конфигурация не входит в профиль, список пуст. `GetStreamUri`
   для неполного профиля (нет `VideoSource` или нет ни `VideoEncoder`, ни `Metadata`) отвечает
   `ter:Action/IncompleteConfiguration`. Модуль `ons:GroundTruth` в `AnalyticsConfiguration`
   отражает `AnalyticsModuleName`; аналитические модули — не фиксированные (`fixed=false`,
   `maxInstances=1`), без параметров: `CreateAnalyticsModules`/`DeleteAnalyticsModules`/
   `ModifyAnalyticsModules` меняют имя/наличие модуля и проверяют `NoConfig`,
   `NameAlreadyExistent`, `NameNotExistent`, `TooManyModules`, `InvalidModule`,
   `TypeChangeProhibited`; `GetSupportedAnalyticsModules`, `GetAnalyticsModules`,
   `GetAnalyticsModuleOptions` возвращают описание/экземпляры/пустые опции (неизвестный тип —
   `TypeNotExistent`); `AnalyticsModuleSupport=true`, `AnalyticsModuleOptionsSupported=true`.
5. **`SetMetadataConfiguration` действительно применяется:** сохраняет `Name`, `Analytics` (теперь
   можно выключить и включить; при выключенном аналитика в metadata-треке не отправляется) и
   фильтр событий `Events.Filter/TopicExpression` (диалект и выражение; отсутствие `Events` очищает
   фильтр), `PTZStatus` по-прежнему отклоняется (`ConfigModify`), остальные поля фиксированы;
   ответы `GetMetadataConfigurations`/`GetProfiles` возвращают сохранённые значения. Успешный
   `Set` публикует `ConfigurationChanged`.
6. **`SystemReboot` — контролируемый перезапуск виртуального устройства, не no-op.** Ответ
   `SystemRebootResponse` с сообщением отправляется до перезапуска; после отправки ответа
   (хук диспетчера после ответа) асинхронно: закрываются RTSP-сессии этого радара, завершается
   радиосессия (сбрасываются `ObjectId`), удаляются pull-point подписки радара, ONVIF-листенер
   радара останавливается и создаётся заново на том же адресе/порту (WS-Discovery видит Bye и
   затем Hello), настройки восстанавливаются из модели мира. Остальные устройства не
   затрагиваются. Операция доступна только радару.
7. **RTSP over HTTP/HTTPS на том же порту, что и ONVIF-сервис.** `GetStreamUri` радара
   поддерживает `RtspUnicast`, `RTSP`, `RtspOverHttp`; для `RtspOverHttp` отдаёт
   `http(s)://<authority>/<путь радара>` на порту ONVIF-листенера (схема `https`, если запрос
   пришёл по TLS). Kestrel-листенер устройства читает первый байт TCP-соединения: TLS
   ClientHello (`0x16`) обслуживается через `SslStream` с эфемерным самоподписанным
   сертификатом (SAN `localhost`/`127.0.0.1`), соединение помечается TLS-фичей (`IsHttps=true`),
   остальное идёт нешифрованным HTTP как прежде. В listener добавлен HTTP-туннель: GET с
   `Accept: application/x-rtsp-tunnelled` отвечает `200`, `Content-Type:
   application/x-rtsp-tunnelled`, `Transfer-Encoding: identity`, `Connection: close`, сразу
   отдаёт заголовки и льёт в тело RTSP-ответы и interleaved RTP (`$`-пакеты); POST с
   `Content-Type: application/x-rtsp-tunnelled` принимает base64 (пробелы игнорируются, декодер
   потоковый), декодирует RTSP-запросы, отвечает `200` и может переиспользоваться для
   нескольких запросов. GET и POST спариваются по `X-SessionCookie`, а без него — по пути и
   адресу клиента. Логическое RTSP-соединение переиспользует `RtspConnection` через
   потоковый транспорт (не сокет), с `LocalPort` RTSP-порта радара (разрешение пути) и режимом
   туннеля: SETUP принимает только `RTP/AVP/TCP` (interleaved). Digest-аутентификация RTSP —
   внутри туннеля (HTTP GET/POST не требуют отдельной авторизации), DESCRIBE/SETUP/PLAY/
   TEARDOWN работают как в TCP; видео и метаданные — те же два трека и та же радиосессия.
   `GetNetworkProtocols` радара сообщает `HTTPS` с портом ONVIF-листенера.
8. **Документация.** README/CHANGELOG честно перечисляют реализованный обязательный набор
   Profile M; фраза «не Profile M-устройство / отсутствует scope Profile/M» заменяется на
   соответствие профилю, открытый режим остаётся послаблением симулятора, самоподписанный
   HTTPS-сертификат документируется; панель радара в редакторе (если меняется текст) —
   соответствует новому поведению. Правила именования тестов из `CLAUDE.md` ta_vms соблюдаются
   (сущности и значения в нижнем регистре, повторяющиеся строки и размеры — именованные
   константы, ассерты называют объект, а не позицию).

## План работ

### Модель, валидация и persistence

- [x] `World/WorldModel.cs`: поля `RadarModel` (`Scopes`, `DiscoveryMode`, `ProfileConfigurations`,
  `ProfileName`, `Metadata` с `RadarMetadataModel`, `AnalyticsModuleName`), enum
  `RadarDiscoveryMode`; старые миры читаются с прежними значениями по умолчанию.
- [x] `Editor/WorldValidation.cs`: `CheckRadar` проверяет scope (абсолютный URI, длина ≤ 255,
  уникальность, ≤ 32 настраиваемых), `ProfileConfigurations` (только допустимые типы,
  уникальность), `ProfileName`/`Metadata.Name` (1..64), `EventTopicExpression`/`Dialect`
  (непустые, длина), `AnalyticsModuleName` (1..64).
- [x] Тесты `RadarModelTests`/`EditorApiTests`: round-trip новых полей, значения по умолчанию
  старого мира, отказ невалидных scope/конфигураций/имён.

### Scope, discovery, `SystemReboot`

- [x] `Onvif/DeviceIdentity.cs`: фиксированные и настраиваемые scope радара, `Profile/M`,
  `ConfigurableScopes`; `GetScopes` в `DeviceHandlers` отдаёт `Fixed`/`Configurable` (у камер
  поведение прежнее).
- [x] Новый `Onvif/Services/RadarDeviceHandlers.cs` (`Kinds = Radar`, `Listed = false`):
  `GetDiscoveryMode`, `SetDiscoveryMode`, `SetScopes`, `AddScopes`, `RemoveScopes`,
  `SystemReboot`; нужные `OnvifFault` (в т. ч. `FixedScope`, `NoScope`, `TooManyScopes`).
  Зарегистрировать в `Program.cs`.
- [x] `Onvif/WsDiscoveryResponder.cs`: учитывать discovery mode радара, include scope в
  сравнении объявлений (Hello при смене scope), Bye при уходе в `NonDiscoverable`/Hello при
  возврате, фильтр Probe по актуальным scope.
- [x] `Onvif/OnvifHost.cs`: `RebootDeviceAsync` — пересоздание листенера устройства с
  `ListenersChanged` (Bye/Hello), закрытие RTSP-сессий радара; `OnvifRequestContext`: хук
  `AfterResponse` и вызов перезапуска; `OnvifDispatcher` регистрирует `OnCompleted` для
  post-response действия. `RadarSessionManager.ShutdownRadar`; `PullPoints.RemoveAll`.
- [x] Тесты: scope fixed/configurable, Set/Add/Remove и ошибки, лимит, `Profile/M` и фильтр
  Probe, discovery mode (Probe не отвечает, Bye/Hello), persistence, SystemReboot (ответ до
  перезапуска, сессии RTSP закрыты и ObjectId сброшены, листенер поднят снова, другой радар и
  камера работают, конфигурация сохранена).

### Event-сервис и события Media

- [x] `Onvif/Events/PullPoints.cs`, `PullPoint.cs`: ключ по устройству (камера/радар), analytics
  опционален, начальные/синхронизирующие события только для камеры, `Publish(topic, notification)`,
  фильтр тем общий; `RemoveAll(deviceId)`.
- [x] Новый `Onvif/Events/MediaEvents.cs`: `ProfileChanged`/`ConfigurationChanged` уведомления и
  описание дерева тем; `EventXml` умеет сообщение без обязательного `PropertyOperation` при
  необходимости.
- [x] `Onvif/Services/EventHandlers.cs` (+ PullPoint/SubscriptionManager): `Kinds = Camera,Radar`;
  `GetEventProperties` радара отдаёт Media-темы; `GetCapabilities`/`GetServices` радара
  включают Event-сервис.
- [x] Тесты: capabilities Event (`MaxPullPoints` ≥ 2), properties радара, pull point с фильтром
  `tns1:Media/ProfileChanged` и `ConfigurationChanged` получает уведомление, без фильтра/с
  другим фильтром не получает; камерные события не изменились.

### Media2: профиль, конфигурации, метаданные

- [x] `Onvif/Services/RadarMedia.cs`: эффективные `ProfileName`, `Configurations`, `Metadata`,
  `AnalyticsConfiguration(radar)` с модулем; `MetadataConfiguration(radar)` с сохранёнными
  полями; helper событий профиля/конфигурации; `IncompleteConfiguration` fault.
- [x] `Onvif/Services/RadarMedia2Handlers.cs`: `AddConfiguration`, `RemoveConfiguration`,
  `SetMetadataConfiguration` с сохранением и событием; get-операции с учётом состава профиля;
  `GetStreamUri`: `RtspUnicast`/`RTSP`/`RtspOverHttp` (http/https, порт ONVIF-листенера),
  проверка полноты профиля; capabilities не изменились по смыслу.
- [x] `Onvif/Services/AnalyticsHandlers.cs`: `AnalyticsModuleSupport`,
  `AnalyticsModuleOptionsSupported`, `GetSupportedAnalyticsModules`, `GetAnalyticsModules`,
  `CreateAnalyticsModules`, `ModifyAnalyticsModules`, `DeleteAnalyticsModules`,
  `GetAnalyticsModuleOptions`; события `ConfigurationChanged`.
- [x] `Onvif/Services/DeviceHandlers.cs`: `GetNetworkProtocols` радара с HTTPS; при
  необходимости scheme в `XAddr`/`SnapshotUri` по запросу.
- [x] `Onvif/Services/RadarMedia2Handlers.cs`/`CameraStreams.cs`: metadata-трек радара не
  отправляет документы при `Analytics=false`.
- [x] Тесты: Add/Remove конфигураций (включая All, неизвестные токены, Name), ProfileChanged,
  фильтрация Get-операций и `GetStreamUri`, `IncompleteConfiguration`, SetMetadataConfiguration
  (Name/Analytics/Events/PTZ отказ) и ConfigurationChanged, включение/выключение метаданных в
  потоке, модули CRUD и ошибки, Analytics-конфигурация и профиль отражают модуль,
  `GetSupportedAnalyticsModules`/`GetAnalyticsModuleOptions`.

### RTSP over HTTP и HTTPS

- [x] `OnvifSim.Rtsp/RtspConnection.cs`: конструктор/запуск на произвольном дуплексном
  `Stream`, флаг туннеля (только `RTP/AVP/TCP`); `RtspServer`: точка запуска туннельного
  соединения с заданным локальным портом (RTSP-порт радара) и логгером.
- [x] TLS-сниффинг в `Onvif/OnvifHost.cs`: connection middleware Kestrel, `SslStream` с
  эфемерным самоподписанным сертификатом и `ITlsConnectionFeature`; хелпер адаптера
  `IDuplexPipe`/`Stream` (вынести в `Onvif/` или `Streaming/`).
- [x] `Onvif/HttpTunnel.cs` (или рядом в `Onvif/`): менеджер туннелей радара — pairing
  GET/POST по cookie/пути, GET-ответ с `Transfer-Encoding: identity`, POST с потоковым
  base64-декодером, остановка RTSP-соединения при закрытии GET; обработка пути `<radar path>`
  в `OnvifHost.HandleAsync` до `/onvif/`; Digest RTSP внутри туннеля.
- [x] `GetNetworkProtocols` радара с HTTPS; `GetStreamUri` с `RtspOverHttp`.
- [x] Тесты: `GetStreamUri(RtspOverHttp)` возвращает http/https URI на порту ONVIF;
  HTTP-туннель: GET+base64 POST, DESCRIBE/SETUP/PLAY/TEARDOWN, видео и metadata interleaved,
  Digest при `users`; HTTPS-туннель по TLS на том же порту, `GetStreamUri` по HTTPS даёт
  https-URI; обычный HTTP и HTTPS SOAP работают на одном порту; camera/radar TCP и UDP
  транспорт не сломан.

### Документация и проверки

- [x] README и CHANGELOG (`## Unreleased`): Profile M теперь заявлен (scope, операции,
  discovery setters, SystemReboot, Add/RemoveConfiguration, модули, события, HTTP/HTTPS);
  открытый режим — послабление симулятора; самоподписанный HTTPS-сертификат; описание
  транспортов и URI.
- [x] При изменении текста `RadarInspector.tsx`/веба — `npm run build` и `npm run e2e` в
  `src/OnvifSim.Web`.
- [x] Проверки: `dotnet build OnvifSim.slnx`; `dotnet test tests/OnvifSim.Tests --no-build`;
  при изменении веба — `npm run build`, `npm run e2e`.
- [x] Закрыть план: отметить пункты, записать итоги, перенести в `archive/`, обновить
  `docs/plans/README.md` и историю в `docs/README.md`; обновить ссылку на M8 в архивном плане
  радара.

**Итоги M8 (2026-12-19).** Реализовано в `../OnvifSim` на ветке `virtual-radar/m8-profile-m`
(`main` перед ней: `virtual-radar/m6-client-docs` и `virtual-radar/m7-aircraft` влиты и запушены).

- **Модель и валидация.** `RadarModel` получил `Scopes`, `DiscoveryMode`,
  `ProfileConfigurations`, `ProfileName`, `Metadata` (`RadarMetadataModel` с именем, флагом
  `Analytics` и фильтром событий) и `AnalyticsModuleName`; старые миры читаются с прежним
  поведением, новые поля сохраняются в файле мира и проверяются `WorldValidation`.
- **Discovery и Profile M.** Радар объявляет `onvif://www.onvif.org/Profile/M`; фиксированные
  scope (`Profile/M`, `type/analytics`, hardware, name) неизменны, настраиваемые хранятся в
  мире и меняются `SetScopes`/`AddScopes`/`RemoveScopes` (лимит 32, ошибки `FixedScope`,
  `NoScope`, `TooManyScopes`). `GetDiscoveryMode`/`SetDiscoveryMode` умеют `NonDiscoverable`:
  радар не отвечает на Probe и получает Bye/Hello при смене режима; при смене scope
  WS-Discovery рассылает Hello.
- **SystemReboot.** Ответ с сообщением отправляется до перезапуска; после ответа закрываются
  RTSP-сессии радара, завершается радиосессия (счётчик `ObjectId` сбрасывается), удаляются
  pull-point подписки радара, ONVIF-листенер пересоздаётся (с повтором при занятом порте), а
  настройки восстанавливаются из мира; остальные устройства не затрагиваются.
- **Events.** Event-сервис обобщён на устройство: у радара `GetServiceCapabilities`
  (`MaxPullPoints` ≥ 2), `GetEventProperties` с `tns1:Media/ProfileChanged` и
  `tns1:Media/ConfigurationChanged`, pull points и фильтры; события профиля поднимаются после
  `AddConfiguration`/`RemoveConfiguration`, события конфигурации — после
  `SetMetadataConfiguration` и CRUD аналитических модулей. `GetServices`/`GetCapabilities`
  радара включают Event-сервис.
- **Media2 и аналитика.** Профиль «Radar View» принимает `AddConfiguration`/`RemoveConfiguration`
  по типам `VideoSource`, `VideoEncoder`, `Analytics`, `Metadata` (включая `All`, переименование
  профиля, фильтрацию get-операций по составу профиля и `IncompleteConfiguration` в
  `GetStreamUri`). `SetMetadataConfiguration` сохраняет имя, `Analytics` (при `false`
  metadata-трек молчит) и фильтр событий, отклоняя `PTZStatus`. Analytics-сервис объявляет
  `AnalyticsModuleSupport` и `AnalyticsModuleOptionsSupported`, поддерживает модуль
  `ons:GroundTruth` (`fixed=false`, `maxInstances=1`) и операции
  `GetSupportedAnalyticsModules`, `GetAnalyticsModules`, `CreateAnalyticsModules`,
  `ModifyAnalyticsModules`, `DeleteAnalyticsModules`, `GetAnalyticsModuleOptions` с
  конформантными ошибками.
- **RTSP over HTTP/HTTPS.** `GetStreamUri` радара принимает `RtspOverHttp` и отдаёт
  `http(s)://<authority>/<путь радара>` на порту ONVIF-листенера; `GetNetworkProtocols`
  сообщает HTTPS. На листенере работает TLS-сниффинг (самоподписанный эфемерный сертификат,
  `IsHttps=true`) и HTTP-туннель: GET отдаёт `application/x-rtsp-tunnelled` с
  `Transfer-Encoding: identity` и потоком RTSP-ответов/interleaved RTP, POST принимает
  base64-encoded RTSP-запросы; `RtspConnection` работает поверх потокового транспорта с
  RTSP-портом радара для разрешения пути и разрешает только `RTP/AVP/TCP`. Digest-аутентификация
  RTSP выполняется внутри туннеля. Проверены HTTP и HTTPS туннели, Digest при `users`, открытый
  режим, видео/метаданные и TEARDOWN.
- **Документация.** README и CHANGELOG (`## Unreleased`) описывают Profile M-соответствие,
  scope `Profile/M`, новые операции, туннель и самоподписанный HTTPS; открытый режим без
  `users` остаётся задокументированным послаблением симулятора. Веб-часть не менялась, поэтому
  `npm run build`/`npm run e2e` не запускались.
- **Проверки.** `dotnet build OnvifSim.slnx` — успешно; `dotnet test tests/OnvifSim.Tests
  --no-build` — 489 тестов пройдено (добавлены `RadarProfileMTests`, `HttpTunnelTests` и
  обновлены ожидания существующих тестов радара).

**Доработка по ревью M8 (2026-12-19).** Замечания ревью закрыты в `../OnvifSim` на ветке
`virtual-radar/m8-review-fixes`:

- состав Media2-профиля управляет RTSP: без `VideoEncoder` (или `VideoSource`) нет видеотрека, без
  `Metadata` нет metadata-трека, без `Analytics` не отправляется GroundTruth; восстановление
  конфигураций возвращает треки и документы;
- жизненный цикл HTTP-туннелей: `SystemReboot`, удаление устройства и смена листенера закрывают
  туннели устройства до остановки Kestrel (плюс ограниченное время остановки), закрытие туннеля
  идемпотентно, создание атомарно (один GET на туннель, второй получает 409), непарные туннели
  истекают по таймауту, некорректный base64 закрывает туннель, а POST, тело которого приходит
  после ответа, получает ранний `200`;
- `Events` в `Metadata_1` различает отсутствие, «все события» и фильтр по `TopicExpression`;
  события `ProfileChanged`/`ConfigurationChanged` доставляются в metadata-поток как `tt:Event` и не
  подавляются флагом `Analytics=false`;
- `RemoveConfiguration` проверяет токен по типу; read-modify-write операции Media2, Device и
  Analytics выполняются внутри атомарного `WorldStore.Update`; события Media не поднимаются при
  отсутствии фактического изменения; аналитические модули требуют `Type` и `Parameters`;
  `GetVideoEncoderConfigurationOptions`/`GetMetadataConfigurationOptions` фильтруются по составу
  профиля;
- HTTPS-сертификат по умолчанию содержит SAN для `localhost`, имени машины и адреса, к которому
  подключился клиент; добавлен настраиваемый PFX (`--https-certificate`/`ONVIFSIM_HTTPS_CERTIFICATE`);
  открытый радар без `users` больше не объявляет scope `Profile/M` (он зарезервирован и не может
  быть добавлен как настраиваемый); `WorldValidation` отвергает настраиваемый scope, совпадающий с
  фиксированным и неизвестные значения `AircraftModel.Kind`/`Return`.
- metadata-поток радара отслеживает только фактически нарисованные объекты: объект, вышедший за
  границы картинки, попадает в `tt:ObjectTree/tt:Delete`, а при возвращении получает новый
  `ObjectId`. Очередь кадров подписчика (`RadarFrameQueue`) при замене непрочитанного metadata-кадра
  переносит его удаления в следующий документ, поэтому `Delete` не теряется.
- **Проверки.** `dotnet build OnvifSim.slnx` — успешно; `dotnet test tests/OnvifSim.Tests
  --no-build` — 514 тестов пройдено (добавлены тесты на состав профиля и RTSP, SystemReboot с
  активным туннелем, конкурентное создание туннеля и конкурентные изменения мира, семантику
  `Events` в metadata-потоке, `RemoveConfiguration`, необязательный ответ POST, сертификат HTTPS,
  валидацию scope, перенос удалений в непрочитанном кадре, выход объекта из кадра и возвращение,
  а также валидацию enum самолёта).

**Повторное ревью M8 (2026-12-19).** Замечания повторного ревью закрыты в `../OnvifSim`:

- фильтр `Events` в `Metadata_1` больше не теряет несколько `TopicExpression` и сохраняет
  пространства имён: объявления префиксов переносятся из SOAP-запроса (включая корень операции и
  конверт), ONVIF-префиксы нормализуются в `tns1`, остальные получают сохраняемые объявления;
  неподдерживаемый `Dialect` отклоняется с `InvalidArgVal`; в `RadarMetadataModel` теперь
  `EventTopicExpressions`, `EventTopicDialect` и `EventTopicNamespaces` с проверкой в
  `WorldValidation`;
- истечение непарного HTTP-туннеля и подключение GET решаются атомарно в `TunnelPairState`:
  туннель с подключённым GET не закрывается по таймауту, а истёкший не принимает GET;
- `HttpTunnelManager.CloseDeviceAsync`/`CloseAllAsync` помечают устройство/менеджер закрытыми и
  отказывают новым туннелям (`503`) до запуска нового листенера (`ReopenDevice` в
  `StartListenerAsync`), поэтому гонка закрытия листенера исключена;
- base64-декодер POST отвергает любые данные после padding (`YQ==Yg==`), разрешая только пробелы;
- добавлены тесты на несколько выражений и произвольный префикс, неподдерживаемый диалект,
  взаимное исключение истечения и GET, отказ нового туннеля при закрытии устройства, истечение
  непарного и сохранение парного туннеля, второй GET `409` и ошибки base64.
- **Проверки.** `dotnet build OnvifSim.slnx` — успешно; `dotnet test tests/OnvifSim.Tests
  --no-build` — 526 тестов пройдено.
