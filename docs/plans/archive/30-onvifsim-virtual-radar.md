# Виртуальный ONVIF-радар в OnvifSim

**Начат 2026-12-19. Закрыт 2026-12-19.** Ветки этапов в `../OnvifSim`:
`virtual-radar/m1-model` … `virtual-radar/m5-editor` влиты в `main`; `virtual-radar/m6-client-docs`
подготовлена и запушена (PR/merge не делались по условию задачи). M7 (БПЛА) вынесен в отдельный
план и закрыт 2026-12-19: [`37-onvifsim-virtual-radar-aircraft.md`](37-onvifsim-virtual-radar-aircraft.md).

**Где делается.** Это работа в соседнем репозитории `../OnvifSim`, не в ta_vms; здесь она записана
как найденная тема. Все пути ниже — относительно OnvifSim.

**Зачем.** Нужен эталонный источник объектов для проверки VMS: устройство, которое получает
эталонное состояние всех поддерживаемых динамических сущностей виртуального мира — людей, машин, а
позже БПЛА — независимо от видимости и настроек аналитики камер, и публикует его через обычные
ONVIF-механизмы.

**Чем не является.** В ONVIF нет стандартного типа устройства «радар». Устройство — аналитическое
устройство, публикующее метаданные в форме Profile M; «радар» — наша семантика. MVP реализует
**подмножество** интерфейсов Profile M и не заявляет соответствие профилю; полный обязательный
набор — отдельный этап M8 (см. «Соответствие Profile M»), закрыт 2026-12-19:
[`38-onvifsim-virtual-radar-profile-m.md`](38-onvifsim-virtual-radar-profile-m.md).

## Решения, зафиксированные до кода

1. **Радар — самостоятельная сущность мира**, `RadarModel`, а не `CameraModel` с новым `Kind` и не
   «камера без видео». Камера и радар — два вида ONVIF-устройства, которые делят транспорт,
   аутентификацию и дискавери, но не модель.
2. **Эталон берётся из мира, а не из аналитики камер.** Источник — `SceneState.Current` плюс
   `TimeProvider`. Используются только `WalkerMotion.PoseAt` и `VehicleMotion.PoseAt`
   (`src/OnvifSim.Server/World/WalkerMotion.cs`). `ObjectDetector` и `ObjectTracker` не используются:
   первый фильтрует по `Detectable`, фрустуму, укрытиям и минимальному размеру, второй выдаёт
   временные ID конкретной камеры.
3. **В радар попадают все люди и машины**, независимо от `Detectable`, видимости камерами и укрытий.
   В M7 к ним добавляются БПЛА — самолётного типа и квадрокоптер, в том числе с камерами на борту.
   Статические объекты мира (в том числе припаркованные `WorldObject` типа `car`) в первую версию
   не входят: радар сообщает о движущихся сущностях с маршрутами.
4. **Идентификатор объекта — из мира.** В `tt:ObjectId` атрибут `ObjectId` имеет тип `xs:integer`, а
   `UUID` — `xs:string`; поэтому ID мира пишется в `UUID` (например, `walker-1`), а `ObjectId` —
   целый номер, выданный радаром при первом появлении объекта. `ObjectId` не переиспользуется,
   пока живёт сессия аналитики радара (она начинается с первым подписчиком и заканчивается, когда
   уходит последний); `UUID` — единственный авторитетный идентификатор. Тесты и сопоставление с
   миром идут по `UUID`. `UUID` уникален в пределах мира; если сравниваются несколько миров или
   экземпляров симулятора, к нему добавляется пространство имён мира.

   **Повторное появление.** Если объект исчез из мира и позже появился снова с тем же мировым ID в
   той же сцене (например, после правки мира в редакторе), `UUID` остаётся прежним — это та же
   сущность, — а `ObjectId` выдаётся новый: старый уже удалён через `ObjectTree/Delete` и повторно
   не используется. Разные сущности один мировой ID не получают, это проверяет валидация мира.
   Смена мира закрывает сессии радара, поэтому нумерация в новой сцене начинается заново и
   столкнуться со старыми `ObjectId` не может.
5. **Координаты и геометрия.** Мировые метры (X восток, Y вверх, Z юг) — в расширении
   `urn:onvifsim`; WGS84 — в стандартном `tt:Appearance/tt:GeoLocation` через `WorldGeo.ToGeo`.
   `Position` — центр основания объекта (для наземных — на поверхности, для БПЛА — в абсолютных
   мировых метрах), `Dimensions` — ширина/высота/длина-глубина, `Orientation` — ориентация
   корпуса (в MVP только yaw, градусы по часовой от мирового -Z; в M7 — yaw/pitch/roll),
   `Velocity` — скорость центра основания. Стандартные
   `tt:Behaviour/Speed` и `tt:Behaviour/Direction` заполняются. `Direction` — это `tt:GeoOrientation`
   в системе координат устройства (X вправо, Y вперёд, Z вверх), а не мировой азимут: по
   `metadatastream.xsd` yaw 0° — вправо от устройства, 90° — от устройства вперёд, pitch 90° —
   вверх. Система координат радара виртуальная и фиксированная: север — вперёд (+Y), восток —
   вправо (+X), верх — по +Z. Поэтому `Speed` — модуль скорости (горизонтальной у наземных, полной
   у БПЛА), а `Direction` — направление **вектора движения**, а не ориентации корпуса:
   `yaw = normalize(90° - trueHeadingOfVelocity)` в диапазон [−180°, 180°].

   Для наземных `Direction` содержит только yaw. Для БПЛА (M7) — yaw по горизонтальной проекции
   скорости и pitch по вертикальной составляющей: `pitch = asin(Velocity.Y / |Velocity|)`,
   положительный при наборе высоты; roll для направления движения смысла не имеет и не пишется.
   Если горизонтальная составляющая близка к нулю, yaw не пишется и остаётся только pitch; при
   нулевой скорости `Direction` не пишется целиком. `Orientation.Yaw` в расширении — ориентация
   продольной оси, и у наземных она обычно совпадает с направлением движения, а у БПЛА может не
   совпадать. Это два разных угла в разных системах: `Orientation.Yaw` отсчитывается от севера,
   `Direction/@yaw` — от направления «вправо от устройства», поэтому численно они различаются на
   90° даже тогда, когда описывают одно и то же направление.
6. **Синтетическое 2D-видео и BoundingBox.** Радар отдаёт не только метаданные, но и синтетический
   видеопоток — ортогональный вид мира сверху, построенный из того же снимка мира. Изображение —
   только визуализация; источником истины остаётся модель мира. В `tt:Appearance/tt:Shape`
   пишется `BoundingBox` в координатах синтетического кадра, совпадающий с нарисованным
   маркером; мировые координаты и габариты остаются в `GeoLocation` и расширении и из пикселей
   не выводятся. Разрешение, частота и кодек видео фиксируются по итогам M0 (ориентир —
   1280×720, 10–15 кадров/с; кадр схематичный, 1080p не нужен).
7. **Расширение — в `tt:Appearance/tt:Extension`** (`tt:AppearanceExtension`), а не в хвостовом
   `xs:any` элемента `Appearance` (он зарезервирован за ONVIF). В расширении: мировые `Position`,
   `Velocity`, `Dimensions`, `Orientation` (yaw; в M7 ещё pitch и roll).
8. **Дискавери — `tds:Device` в базовом варианте.** Радар не притворяется оптической камерой; в
   scopes MVP входят `type/analytics`, имя, расположение и hardware. Scope
   `onvif://www.onvif.org/Profile/M` **не** публикуется: по conformance spec он означает заявку на
   продукт Profile M, а MVP её не делает. Scope добавляется только в M8, вместе с полным набором.
   В базовом варианте запрос с `Types`, содержащим только `NetworkVideoTransmitter`, радар не
   получает. Если M0 покажет, что целевая VMS с видеопотоком требует
   `dn:NetworkVideoTransmitter`, это фиксируется решением M0 отдельно; модель устройства и
   семантика радара при этом не меняются.
9. **Аутентификация — как у камер**: `users` радара, WS-Security UsernameToken и HTTP Digest/Basic;
   пустой список — открытый режим симулятора. Profile M требует HTTP Digest и RTSP Digest, поэтому
   в документации открытый режим назван послаблением, а не конфигурацией профиля; тест с
   пользователем проверяет Digest на обоих транспортах.
10. **Редактор входит в MVP.** Критерий готовности начинается с «создать радар в OnvifSim»; без
    API и панели он не выполняется.
11. **События — вне MVP.** Стандартные события объектов (`tns1:RuleEngine/ObjectDetection/Object`)
    тянут за собой модель правил Analytics-сервиса; сначала нужно доказать сам поток метаданных.
12. **Отдельного HTTP API для Ground Truth нет.** Эталон отдаётся только через ONVIF; тесты
    сравнивают его с `WalkerMotion`/`VehicleMotion` внутри процесса.
13. **MVP — подмножество интерфейсов Profile M, а не Profile M-устройство.** Обязательный набор
    Profile M (по device conformance spec) шире, чем нужно радару для потока метаданных: в него
    входят AddConfiguration/RemoveConfiguration, CRUD аналитических модулей, SystemReboot,
    SetScopes/AddScopes/RemoveScopes, GetDiscoveryMode/SetDiscoveryMode, события
    ProfileChanged/ConfigurationChanged и RTSP over HTTP/HTTPS. В MVP их нет. Документация говорит
    «публикует метаданные в форме Profile M», а не «соответствует Profile M». Полный набор — M8,
    если он понадобится для конкретной VMS.
14. **Время симуляции и UTC в OnvifSim сейчас совпадают.** Позы считаются по тому же
    `TimeProvider`, что даёт `UtcTime` кадра. Отдельное поле `SimulationTime` не вводится, пока нет
    паузы, ускорения или перемотки; если такой режим появится, кадр получит второе время явно.
15. **Объекты радара — только движущиеся сущности с маршрутами.** Припаркованные автомобили —
    это `WorldObject` типа `car`, и `ObjectDetector` камер их вовсе не обнаруживает. Если включить их в
    радар, тесты начнут показывать расхождения там, где камера и не должна была ничего найти.
    Категории статических объектов добавляются вместе с детектором камер, а не раньше.
16. **Видео и метаданные — два потока одного снимка.** В Media2-профиле радара видео и метаданные
    строятся из одного `Snapshot` и одного момента времени; кадр видео и документ метаданных
    получают общий timestamp. Радар не притворяется оптической камерой: это собственная модель
    устройства с фиксированным видом сверху, без 3D-позы, FOV, перспективы и перекрытий. Профиль
    называется «Radar View» / «World View», а не «Radar Camera». Объекты передаются и в
    изображении, и в метаданных; VMS может показывать картинку как обычное видео или рисовать
    собственные рамки по метаданным (или и то и другое). Мелкие объекты обводятся маркером
    минимального видимого размера; центр маркера остаётся точным, `BoundingBox` соответствует
    нарисованному маркеру, а точные размеры — в метаданных.
17. **Масштаб фиксирован, собственного зума в MVP нет.** Вид всегда показывает весь мир целиком,
    север сверху; приближать картинку можно штатными средствами VMS/плеера. Собственный
    зум/область обзора (через PTZ или настройку редактора) в MVP не добавляется: он усложняет
    соответствие кадра и метаданных (объекты вне области, `BoundingBox`) и не нужен для эталона.
    Если понадобится позже — это отдельная настройка области/масштаба, а не PTZ-сервис радара.
18. **Один производитель кадров — `RadarSession`.** Отдельных `RadarAnalytics` и `RadarViewFeed`
    нет: сессия радара сама по таймеру берёт снимок мира, строит `GroundTruthFrame`, выдаёт
    `ObjectId`/`Delete`, рисует кадр, формирует XML и раздаёт видео и метаданные всем
    подписчикам. Это гарантирует, что кадр и метаданные относятся к одному тику; сессией по id
    радара управляет только менеджер сессий.

## Что установлено при ревью

Уже есть и переиспользуется:

- `SceneState` даёт согласованный снимок мира (`World/SceneState.cs`).
- `WalkerMotion.PoseAt` и `VehicleMotion.PoseAt` детерминированно считают положение и курс по часам
  (`World/WalkerMotion.cs`); маршрут общий для людей и машин.
- `MetadataPacketizer` упаковывает XML в RTP (`src/OnvifSim.Rtsp/Rtp/MetadataPacketizer.cs`), а
  SDP-строитель `RtspConnection` не требует видеотрека: `m=application` он выводит так же, как
  `m=video`.
- `OnvifHost` умеет поднимать отдельный Kestrel-листенер на устройство, `WsDiscoveryResponder` —
  отвечать на Probe и рассылать Hello/Bye.
- `CameraAnalytics` показывает нужный жизненный цикл: аналитика работает, пока есть подписчик,
  кадры идут через канал с вытеснением старых.

Чего не хватает и что придётся менять (это главные находки ревью):

1. **`OnvifDispatcher` не умеет два вида устройств.** Привязки — один
   `Dictionary<XName, Binding>` (`Onvif/OnvifDispatcher.cs`), а `OnvifRequestContext` типизирован
   камерой. Обработчик радара для того же `tds:GetDeviceInformation` столкнётся с камерным. Нужны
   привязки по паре «операция + вид устройства» и общее представление устройства в контексте.
2. **`OnvifHost` и `RtspHost` знают только камеры.** `OnvifHost.ReconcileAsync` перебирает
   `world.Cameras`; `RtspHost` строит листенеры только по камерам. Мир без камер и с одним радаром
   останется без ONVIF- и RTSP-листенера. Оба хоста должны включать радары; это же проверяет тест
   «мир без камер».
3. **`WorldValidation` не знает радаров.** `CheckEndpoints` проверяет только камеры, а
   `CheckStreams` — только пути камер. Порты радара, `bindAddress` и его RTSP-путь нужно проверять и
   на пересечения с камерами.
4. **Analytics-сервиса в проекте нет вовсе.** `Wsdl/onvifsim.wsdl` импортирует десять сервисов, но
   не `ver20/analytics/wsdl/analytics.wsdl`. `GetSupportedMetadata` — обязательная операция Profile M
   и входит в MVP. Нужно добавить WSDL, перегенерировать контракты и реализовать сервис.
5. **Media2-профиль только с метаданными не гарантирован спецификацией.** По Media2
   `MetadataConfiguration` зависит от `VideoSourceConfiguration` и/или `AudioSourceConfiguration`;
   в Profile M client test spec сценарий настройки metadata-профиля условный и требует, чтобы
   устройство поддерживало Media2 VideoSource или Video, а процедура добавляет VideoSource
   configuration. Поэтому «совсем без видеоисточника» — риск, а не данность. Основной вариант
   теперь — синтетический 2D-видеопоток (вид сверху) в одном профиле с metadata-треком: он даёт
   настоящие `VideoSource`/`VideoEncoder` и обычную для VMS форму профиля. Спайк M0 проверяет
   его; запасные metadata-only варианты A/B/C заранее не реализуются.
6. **`ObjectId` — целое, а ID мира — строка.** См. решение 4: ID мира идёт в `UUID`.
7. **`UpdateRate` и положение на сцене — лишние поля.** Аналитика камер фиксирована на 5 Гц, у
   метаданных есть heartbeat раз в секунду; отдельная настройка частоты не нужна. У «всевидящего»
   радара нет осмысленного места; маркер в 3D — спекуляция, в MVP его нет.
8. **`SetSynchronizationPoint` (Media2) сейчас не реализован ни у камер, ни у радара.** Спецификация
   Media2 требует его при включённом `RTSPStreaming`; для радара операция обязательна, для камер —
   существующий пробел, который стоит закрыть тем же обработчиком (камера: форсировать ключевой
   кадр/повторить PTZ; радар: отправить полный документ).

## Соответствие Profile M

По device conformance spec ONVIF обязательный набор Profile M заметно шире потока метаданных.
Ниже — что входит в MVP, что отложено до M8 и что решается спайком. Пока таблица не закрыта
полностью, устройство **не** называется Profile M-соответствующим.

| Обязательная группа Profile M | MVP | Где |
|---|---|---|
| HTTP Digest и RTSP Digest | да, при заданных `users`; открытый режим — послабление симулятора | M3 |
| `GetServices`, `GetServiceCapabilities` Device/Media2/Analytics | да | M3 |
| `GetServiceCapabilities` Event | нет | M8 |
| WS-Discovery, `GetScopes` | да | M3 |
| `GetDiscoveryMode`/`SetDiscoveryMode`, `SetScopes`/`AddScopes`/`RemoveScopes` | нет | M8 |
| Scope `onvif://www.onvif.org/Profile/M` | нет | M8, вместе с полным набором |
| `GetDeviceInformation`, `GetSystemDateAndTime` | да | M3 |
| `SystemReboot` | нет | M8: контролируемый перезапуск виртуального устройства, не no-op |
| Готовый профиль «Radar View» (видео + metadata), `GetProfiles`, `GetStreamUri` | да (D) | M3–M4 |
| RTP/UDP и RTP/RTSP/TCP (interleaved) | да | M4 |
| RTP/RTSP/HTTP/TCP и RTP/RTSP/HTTPS/TCP | нет | M8 |
| `SetSynchronizationPoint` | да | M3–M4 |
| `GetSupportedMetadata` | да | M3 |
| `GetVideoSources`, `GetVideoSourceConfigurations`, `GetVideoEncoderConfigurations` | да (синтетический видеоисточник D) | M3 |
| `AddConfiguration`/`RemoveConfiguration` VideoSource, Metadata, Analytics | нет | M8 |
| `GetMetadataConfigurations/Options/Set` | да | M3 |
| `GetAnalyticsConfigurations` | да, одна фиксированная | M3 |
| CRUD аналитических модулей и их опций | нет | M8 |
| События `ProfileChanged`/`ConfigurationChanged` | нет | M8 |

M0 записывает, какие из отложенных операций реально требует целевая VMS. Если без какой-то из них
устройство не регистрируется или не показывает объекты, операция переезжает из M8 в MVP; иначе
остаётся документированным пробелом. `SystemReboot` в M8 — не no-op: контролируемый перезапуск
виртуального устройства (закрыть сессии, пересоздать хосты, восстановить состояние из модели
мира). Возврат успешного SOAP-ответа без перезапуска обязательную операцию не реализует.

Версия conformance spec, по которой сверяется таблица, зафиксирована в «Нормативных ссылках»;
при обновлении спецификации таблица пересматривается, а не подразумевается «актуальная».

## Модель

```csharp
public sealed class RadarModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "Virtual radar";

    // 0 — автоматически: после камер, чтобы добавление радара не сдвигало камеры.
    public int OnvifPort { get; set; }
    public string? BindAddress { get; set; }

    // 0 — общий --rtsp-port; конкретный адрес требует явного порта, как у камеры.
    public int RtspPort { get; set; }

    public List<UserModel> Users { get; set; } = [];
}
```

`WorldModel` получает `List<RadarModel> Radars { get; set; } = [];`. Старые файлы мира без поля
читаются как мир без радаров; новые файлы содержат `radars: []`.

Валидация: `Id` — URL-безопасный токен, уникальный среди камер и радаров; `OnvifPort`/`RtspPort` в
0..65535; `BindAddress` — конкретный IP, не `0.0.0.0`; при `BindAddress` обязателен `RtspPort`;
пользователи уникальны; ONVIF- и RTSP-эндпоинты радара не пересекаются с камерными (с учётом
wildcard), а также ONVIF- и RTSP-эндпоинты не пересекаются между собой; RTSP-путь радара
занимается в том же словаре, что пути камер и replay.

Видео радара фиксированное: синтетический вид мира сверху, ортогональная проекция, север сверху,
весь мир в кадре; разрешение, частота и кодек — по решению M0 (ориентир 1280×720,
10–15 кадров/с; схематичному кадру 1080p не нужен). Мелкие объекты обводятся маркером
минимального видимого размера с сохранением точного центра; `BoundingBox` соответствует
нарисованному маркеру. Собственного зума/области обзора нет — масштаб фиксирован, приближение
средствами VMS/плеера. Настройки видео в `RadarModel` не добавляются, пока целевая VMS не
потребует иного; профиль Media2 называется «Radar View».

Автоназначенный порт позиционный: он зависит от порядка устройств, поэтому удаление или перестановка
устройства может сдвинуть авто-порты последующих. Явно заданный порт стабилен; редактор всегда
показывает фактически занятый порт, а не только запрошенный. Это поведение тестируется и
документируется, чтобы смена порта не выглядела ошибкой.

## Подробный план реализации

Это рабочий план по коду и единственное описание этапов M0–M6; ниже остаются нормативные
разделы проверок, критериев и ограничений. Всё, кроме этого файла, меняется в соседнем
репозитории `../OnvifSim`; пути ниже — относительно него.

### Репозиторий, ветки и проверки

- Основная ветка OnvifSim — `main`. Ветка на каждый этап от `main`:
  `virtual-radar/m0-spike` (одноразовая, не вливается), `virtual-radar/m1-model`,
  `virtual-radar/m2-ground-truth`, `virtual-radar/m3-onvif-device`,
  `virtual-radar/m4-metadata-stream`, `virtual-radar/m5-editor`,
  `virtual-radar/m6-client-docs`.
- Порядок слияния: M1 и M2 независимы и могут идти параллельно; M3 режется от `main` после
  того, как M1 и M2 влиты; M4 — после M3; M5 — после M4; M6 — после M4/M5. Общая feature-ветка
  не заводится: ветка на этап вливается в `main` до начала зависящего от неё этапа.
- План переехал из `docs/future_plans/30-onvifsim-virtual-radar.md` в
  `docs/plans/30-onvifsim-virtual-radar.md`; файл в `docs/future_plans/` удаляется. Итоги M0
  записываются прямо в план, чтобы M3–M4 стартовали с зафиксированного решения, а не с пересказа.
- Проверки после каждого этапа:
  - `dotnet build OnvifSim.slnx`
  - `dotnet test tests/OnvifSim.Tests --no-build`
  - в `src/OnvifSim.Web`: `npm run build` и `npm run e2e` (когда меняется веб).
- Коммиты — по завершённым кускам этапа, с атрибуцией `Co-Authored-By: treealarm
  <info@treealarm.dev>`; push/PR/merge — только по запросу пользователя.

### Опора в существующем коде

Что уже есть и что предстоит расширить (проверено по `main` на 2026-12-19):

- **Мир и валидация.** `World/WorldModel.cs` (`WorldModel`, `CameraModel`, `WalkerModel`,
  `VehicleModel`, `Vec3`, `GroundPoint`), `World/WorldStore.cs` (`Changed`, `Switched` с
  `WorldSwitch.Version`, `Update`/`Replace`), `World/SceneState.cs` (`FindCamera`,
  `Snapshot(World, RenderScene)`), `World/WalkerMotion.cs` (`RouteMotion.PoseAt`,
  `WalkerMotion.PoseAt`, `VehicleMotion.PoseAt`), `World/WorldGeo.cs` (`ToGeo`,
  `TrueHeading`), `Geometry/PersonMesh.cs` (пропорции человека зашиты в `Build`),
  `Rendering/CameraPose.cs` (`Orientation.FromAngles`/`Compose`, `CameraPose.From`).
  `Editor/WorldValidation.cs`: `CheckCamera`, `CheckStreams`, `CheckEndpoints`
  (wildcard-правило и порты), `RequireUnique`. `Editor/EditorApi.cs`: `Change`, `Upsert`,
  `Remove`, `PUT/DELETE /api/cameras/{id}`, SSE `/api/events` (`status`: `onvifPorts`,
  `rtspPorts`).
- **ONVIF.** `Onvif/OnvifHost.cs` (`RequestedPort`/`RequestedAddress`, `ReconcileAsync`,
  `PortOf`/`AddressOf`, `HandleAsync`, snapshot); `Onvif/OnvifDispatcher.cs`
  (`[OnvifService]`, `[PreAuth]`, словарь `Dictionary<XName, Binding>`, `Services`,
  `ServiceCapabilities`, авторизация по `context.Camera.Users`);
  `Onvif/OnvifRequestContext.cs` (типизирован камерой, `CurrentCamera`, `StreamUriOf`,
  `XAddr`, `Services`); `Onvif/CameraIdentity.cs`; `Onvif/WsDiscoveryResponder.cs`
  (`AnswerProbe`, `AsksForCameras`, `Announce`, `Description`, `Types`/scopes). Сервисы —
  `Onvif/Services/*`: `DeviceHandlers`, `MediaHandlers`, `Media2Handlers`
  (`CameraMedia` — общие хелперы Media2), `DeviceIoHandlers`, `PtzHandlers`, `EventHandlers`,
  `Recording/Search/ReplayHandlers`. Список обработчиков — в `Program.cs:86`.
  `Onvif/Wsdl/onvifsim.wsdl` + `generate.sh` (тэг `26.06`) и сгенерированный
  `OnvifContracts.cs`; Analytics WSDL сейчас не импортирован.
- **RTSP и метаданные.** `Streaming/CameraStreams.cs` (`IRtspMediaSource`, `Resolve` по
  `endpoints.PortOf`, `MetadataTrack` с `track2` и `MetadataPacketizer`;
  `MetadataHeartbeat = 1s`), `Streaming/RtspHost.cs` (эндпоинты только камер,
  `CloseSessionsAsync`), `Streaming/RtspEndpoints.cs`, `Onvif/MetadataDocument.cs`
  (`Write`, `WriteObject`, сейчас без `UUID`, без extension и без `ObjectTree`),
  `Analytics/CameraAnalytics.cs` (5 Гц, запуск по первому подписчику, `_cts` и канал с
  `DropOldest`), `Analytics/AnalyticsManager.cs`, `Analytics/ObjectTracker.cs`
  (`TrackedObject.ObjectId` целый, `ObjectKey` — мировой id).
  `OnvifSim.Rtsp/Rtp/MetadataPacketizer.cs` (PT 107, `vnd.onvif.metadata`, фрагментация,
  маркер на последнем пакете); `RtspConnection` уже выводит `m=application`.
- **Редактор и тесты.** `src/OnvifSim.Web/src/{model.ts,api.ts,store.ts,App.tsx}`,
  `panels/{ObjectTree.tsx,CameraInspector.tsx,UsersDialog…}`, `fields.tsx`;
  `e2e/editor.spec.ts` (Playwright, `start-server.mjs`). Тесты xUnit в
  `tests/OnvifSim.Tests`: `SimFactory` (`WebApplicationFactory<Program>`, порты 0,
  `ffmpeg=none`), `RtspTestClient`, `OnvifServerTests` (SOAP через `HttpClient` +
  `OnvifLib`), `CameraStreamsTests`, `WorldSwitchTests`, `EditorApiTests` (с
  `WorldValidationTests`).

### M0. Спайк: синтетический вид сверху + metadata на целевой VMS

Спайк проверяет один вариант — **D**: синтетическое 2D-видео (вид сверху) и metadata в одном
Media2-профиле, два трека в одном RTSP-потоке. Запасные варианты заранее не реализуются и не
планируются: A — metadata-only без `VideoSourceConfiguration` (нестандартно по Media2),
B — номинальный `VideoSourceConfiguration` без видеотрека, C — `AudioSourceConfiguration`.
Если D не принимается целевой VMS, проводится отдельный эксперимент с одним выбранным запасным
вариантом, а M3–M4 уточняются отдельно под его форму.

- [x] Согласовать целевую VMS и записать её название и версию в план до начала спайка.
  **Решение оператора (2026-12-19):** целевой потребитель M0 — наша `ta_vms` (текущий `master`,
  commit `52e4b257`), а не сторонняя VMS: радар делается для неё. Стенд — локальный dev-стек
  `ta_vms` на этой машине (`scripts/dev-up.sh`: Postgres/RabbitMQ/MediaMTX в Docker, сервисы
  локально), клиент ONVIF — `OnvifLib` 1.3.2 в `VmsOnvif`, видео и metadata читает `video_srv`,
  просмотр — `web_srv`. Сторонняя независимая VMS остаётся опциональной проверкой M6, а не
  условием M0.
- [x] Ветка `virtual-radar/m0-spike`: минимальное временное устройство (без переноса в MVP),
  поднимающее Media2-профиль D: синтетический 2D-видеопоток (ортогональная проекция, север
  сверху, например 1280×720, 10–15 кадров/с) плюс metadata-трек.
- [x] Прогнать D целевой VMS (главный результат), а `OnvifLib.Probe` и `ffprobe`/`ffplay` —
  как вспомогательные инструменты. Проверить RTP/UDP и RTP/RTSP/TCP, а также
  `SetSynchronizationPoint` (устройство принимает запрос и отдаёт полное состояние в
  следующем документе).
- [x] Проверить по D: тип устройства (`tds:Device` или `dn:NetworkVideoTransmitter`) и фильтры
  WS-Discovery целевой VMS; принимает ли VMS два трека `track1` видео и `track2` метаданные;
  `GetSnapshotUri`/`/onvif/snapshot.jpg`; кодек (JPEG/MJPEG через существующий `JpegEncoder`
  или H.264 через существующий ffmpeg-путь); разрешение, частоту и минимальный размер маркера;
  принимает ли VMS `Shape/BoundingBox`; совпадает ли нарисованный маркер с `BoundingBox` и
  мировыми координатами; достаточно ли VMS разрешения 1280×720 и штатного цифрового зума
  плеера; сохраняются ли видео и метаданные после переподключения VMS.
- [x] Зафиксировать: нормативный статус D по Media2/Profile M; какой тип устройства принимает
  VMS; какие сервисы/capabilities она запрашивает; ищет ли scope `Profile/M` (если да — это
  довод за M8, scope не добавлять); принимает ли объекты с `Shape/BoundingBox`; сохраняет ли
  координаты/классификацию.
- [x] Составить список операций обязательного набора Profile M, которые VMS реально вызывает
  (`GetVideoSources`, `AddConfiguration/RemoveConfiguration`, `GetAnalyticsConfigurations`,
  CRUD модулей, `SystemReboot`, discovery setters, события, RTP/RTSP/HTTP(S)/TCP) и нужен ли
  ей RTP/RTSP/HTTP/TCP; перенести нужное из M8 в MVP, остальное оставить пробелом.
- [x] Проверить XML `SampleFrame` и потока по официальной схеме (`xmllint --schema`), а не
  только на глаз.
- [x] Записать решение M0 в план: параметры D (тип устройства, кодек/разрешение/частота),
  требования целевой VMS, какие операции переехали из M8, и что именно реализуется в M3–M4.
  Ветку спайка не вливать; полезные куски перенести в M3/M4 отдельными коммитами.

**Итоги M0 (2026-12-19).** Спайк выполнен на ветке `virtual-radar/m0-spike` в `../OnvifSim`
(не вливается; полезные куски ниже перечислены для переноса в M3–M4).

- **Целевая VMS.** Наша `ta_vms`, `master` commit `52e4b257`, локальный dev-стенд (`scripts/dev-up.sh`,
  Postgres/RabbitMQ/MediaMTX в Docker, сервисы локально). ONVIF-клиент — `OnvifLib` 1.3.2 в
  `VmsOnvif`; видео и metadata читает `video_srv` (libavformat/ffmpeg, `rtsp_transport=tcp`);
  просмотр и настройки — `web_srv`. `OnvifLib.Probe` и `ffprobe`/`ffmpeg` — вспомогательные
  клиенты. Сторонняя VMS в M0 не проверялась (остаётся опциональной в M6).
- **Вариант D принят.** Временное устройство — `CameraModel` с флагом `SpikeRadar` (ид `radar`,
  ONVIF-порт 8204, RTSP-путь `radar` на общем `--rtsp-port`), профиль Media2 `Profile_1`
  с именем **Radar View**: `VideoSource_1`, `VideoSourceConfig_1`, `VideoEncoder_1` (JPEG) и
  `Metadata_1` (`Analytics=true`, без PTZStatus) плюс `VideoAnalytics_1`; один RTSP-поток с
  `track1` (видео) и `track2` (`application`, `vnd.onvif.metadata/90000`).
  **Нормативный статус D:** композиция Media2-профиля с `VideoSourceConfiguration`,
  `VideoEncoderConfiguration`, `MetadataConfiguration` и `VideoAnalyticsConfiguration` —
  стандартная (metadata зависит от VideoSourceConfiguration, а не требует metadata-only
  профиля); `SetSynchronizationPoint` при `RTSPStreaming=true` реализован. Запасные A/B/C не
  понадобились.
- **Кодек, разрешение, частота.** MJPEG (baseline JPEG, существующий `JpegEncoder`, RTP PT 26,
  RFC 2435), **1280×720, 10 кадров/с**; метаданные формируются на том же тике 10 Гц, документ
  одного тика и видео-кадр имеют общий capture timestamp и `UtcTime`. `ta_vms` принял MJPEG:
  `video_srv` распознал `track2`, а видео перекодировал MJPEG→H.264 (`h264_vaapi`, 1280×720) для
  WebRTC/MediaMTX; отдельный H.264-вариант устройства для целевой VMS не требуется. Минимальный
  размер маркера — **12 px**; человек рисуется кружком, машина — ориентированным прямоугольником;
  `BoundingBox` и `CenterOfGravity` считаются по фактически нарисованным пикселям, поэтому рамка
  совпадает с маркером (центр маркера расходится с проекцией мировой позиции не более чем на
  0,4 px). `Detectable=false` и объекты вне видимости камер включаются; `Direction/yaw` по
  скорости проверен на контрольной таблице (север 90°, восток 0°, юг −90°, запад 180°; у
  стоящего `Direction` отсутствует), `Position`/`Velocity`/`Dimensions`/`Orientation`/`GeoLocation`
  соответствуют `WalkerMotion`/`VehicleMotion` и `WorldGeo.ToGeo` в тот же `UtcTime`.
- **Тип устройства и WS-Discovery.** Baseline (как в решении 8): `Types=tds:Device`, scopes
  `type/analytics`, hardware, name, location, без `Profile/M` и без `Network_Video_Transmitter`.
  `POST /api/onvif/discover` `ta_vms` (OnvifLib 1.3.2) радар **не нашёл**: `OnvifLib.WsDiscovery`
  всегда шлёт Probe с `Types=dn:NetworkVideoTransmitter`, а строгий responder на такой Probe
  Device-only радар не отвечает. С `--spike-radar-nvt` (`Types=dn:NetworkVideoTransmitter tds:Device`
  в `ProbeMatch`) discovery нашёл радар (`OnvifSim-Radar`, «Virtual radar», порт 8204), при этом
  scopes остались без `Profile/M` и без `Network_Video_Transmitter`. **Решение M0:** в M3 radar
  публикует в WS-Discovery `ProbeMatch/Types` `dn:NetworkVideoTransmitter tds:Device` (иначе
  текущая `ta_vms` его не обнаружит), scopes — по решению 8, без `Profile/M`; `OnvifLib`/`ta_vms`
  для этого менять не нужно. Scope `Profile/M` `ta_vms` не ищет; scope не добавлять.
- **Операции, которые `ta_vms` реально вызывает у радара.** Поток и запись (нормальный путь):
  Device — `GetSystemDateAndTime`, `GetServices`; Media2 — `GetProfiles` (`Type=All`),
  `GetStreamUri` (`Protocol=RtspUnicast`); RTSP DESCRIBE/SETUP/PLAY по `track1`/`track2` поверх
  RTP/RTSP/TCP. При просмотре свойств/настроек в админке (`/api/onvif/cameras/{id}/...`):
  Device — `GetDeviceInformation`, `GetServiceCapabilities`, `GetHostname`, `GetRelayOutputs`;
  Media2 — `GetProfiles`, `GetVideoEncoderConfigurations`, `GetVideoEncoderConfigurationOptions`,
  `GetAudioEncoderConfigurations`, `GetMetadataConfigurations`,
  `GetMetadataConfigurationOptions`, `GetAnalyticsConfigurations`. Сервис Analytics `ta_vms`
  не вызывает (он не анонсирован; `GetSupportedMetadata` в `OnvifLib` 1.3.2 отсутствует вообще),
  поэтому в спайке Analytics-сервис не реализован; M3 всё равно добавляет его с
  `GetSupportedMetadata` по плану. `AddConfiguration`/`RemoveConfiguration`, CRUD
  аналитических модулей/правил, `SystemReboot`, discovery setters, события
  `ProfileChanged`/`ConfigurationChanged`, RTP/RTSP/HTTP(S)/TCP `ta_vms` не вызывает — из M8 в
  MVP ничего не переехало. RTP/RTSP/TCP обязателен для `video_srv`; RTP/UDP тоже проверен
  (`ffprobe`/`ffmpeg` принимают видео и XML по обоим транспортам).
- **Shape/BoundingBox в `ta_vms`.** `OnvifSceneParser` принял `BoundingBox` в нормализованных
  координатах и `Class`: `Human`→`person`, `ClassCandidate Vehical` (и `tt:Type Vehicle`)→`vehicle`;
  `/api/analytics/live` отдаёт детекции радара с типами `person`/`vehicle`, `confidence=1` и
  рамками около 0,009×0,0165 нормированной рамки (12×12 px), позиции обновляются с частотой
  тиков. VMS сохраняет классификацию и bbox; `UUID`, `tt:Appearance/Extension/ons:GroundTruth`,
  `GeoLocation` и `Behaviour` `ta_vms` не читает (они в документе для тестов/инструментов).
  `Shape/BoundingBox` совпадает с нарисованным маркером и мировой позицией (проверено
  геометрическим тестом на кадре 1280×720, letterbox 400×400 мира: 1,8 px/м, север сверху).
- **XSD.** `xmllint` (libxml2 2.9.14) по официальной `ver10/schema/metadatastream.xsd` (с
  локально разрешёнными импортами `common`/`onvif`/`humanface`/`humanbody`/wsn `b-2`/`bf-2`/`t-1`/
  `xml.xsd`): `SampleFrame` валиден, все 30 пойманных документов потока по TCP (включая
  `ObjectTree/Delete` и повторное появление `UUID` с новым `ObjectId`) валидны; заведомо
  невалидный документ отклонён (контроль). Находка для M4: `tt:Class/ClassCandidate/Type` в
  XSD — перечисление `Human`/`Vehical` (с опечаткой ONVIF), а не `Vehicle`; существующий камерный
  `MetadataDocument` пишет `Vehicle` в `ClassCandidate` и строгий XSD не проходит. В документе
  радара писать `ClassCandidate Type=Vehical` и `tt:Type` (StringLikelihood) = `Vehicle`.
- **`SetSynchronizationPoint`.** Media2 `SetSynchronizationPoint(Profile_1)` принят (200);
  следующий документ (в пределах тика) отправляется всем подписчикам метаданных сессии полным
  состоянием (4 объекта), `ObjectId` не меняются; Media2 `GetServiceCapabilities` сообщает
  `RTSPStreaming=true`, `RTP_RTSP_TCP=true`.
- **Snapshot.** `GetSnapshotUri` → `http://<host>:<port>/onvif/snapshot.jpg`; GET с Digest/Basic
  возвращает `image/jpeg` 1280×720 (синтетический верхний кадр), `OnvifLib.Probe.GetImage`
  получил 29657 байт; `GetSnapshotUri`/snapshot совпадают с видеокадром по размеру и виду.
- **Переподключение.** Перезапуск симулятора: `video_srv` watchdog переподключился к
  `rtsp://127.0.0.1:18554/radar`, `track2` определён заново, детекции возобновились. Перезапуск
  `video_srv`: камера перенастроена, детекции снова приходят (person×3, vehicle×1). Сессия
  производителя запускается первым подписчиком любого трека и останавливается последним; id
  сбрасываются с новой сессией.
- **Разрешение и зум.** 1280×720 `ta_vms` принял без изменений (`video_srv` перекодирует в H.264
  для WebRTC). Собственного цифрового зума в live-мониторе `ta_vms` нет (доступен зум браузера/
  плеера); отдельного требования к масштабу радара VMS не предъявила.
- **Что переносится в M3–M4.** Форма профиля «Radar View» (`Profile_1`, `VideoSource_1`/
  `VideoSourceConfig_1`/`VideoEncoder_1`/`Metadata_1`/`VideoAnalytics_1`, JPEG 1280×720 10 fps),
  `SetSynchronizationPoint` с флагом сессии, писатель `MetadataDocument` с `UUID`/`BoundingBox`/
  `Extension`/`GeoLocation`/`Behaviour`/`ObjectTree/Delete` (с `ClassCandidate Vehical`), рендер
  вида сверху с маркером ≥12 px и точным центром, общий тик видео/метаданных, ответ на
  WS-Discovery с `dn:NetworkVideoTransmitter tds:Device`. Ветка спайка не вливается; код
  спайка — `Spike/SpikeRadar.cs`, `Spike/SpikeRadarFeed.cs` и временные ветки по флагу
  `SpikeRadar` в `CameraIdentity`, `WsDiscoveryResponder`, `OnvifRequestContext`,
  `DeviceHandlers`, `Media2Handlers`, `CameraStreams`, `FeedManager`, `Program`/`SimOptions`.


**Выход M0:** зафиксированное решение по D; M3–M4 начинаются без догадок о форме профиля.
Пока решения нет, M1–M2 можно вести параллельно: они от формы Media2-профиля не зависят.
Если D не принимается целевой VMS, фиксируется причина и отдельно выбирается один запасной
эксперимент; полноценная реализация A/B/C заранее не планируется.

### M1. Модель, валидация, API радара

- [x] `World/WorldModel.cs`: `RadarModel` (`Id`, `Name = "Virtual radar"`, `OnvifPort`,
  `[JsonIgnore(WhenWritingNull)] BindAddress`, `RtspPort`, `Users`) и
  `WorldModel.Radars = []`. Старые файлы без поля читаются через инициализатор; новые при
  сохранении содержат `radars: []`.
- [x] `World/SceneState.cs`: `FindRadar(string id)` рядом с `FindCamera`.
- [x] Вынести общие правила эндпоинтов наружу, чтобы камера и радар пользовались одним:
  `OnvifHost.RequestedPort`/`RequestedAddress` получают вариант для устройства (или общий
  хелпер в `World/`), а `CameraStreamsModel.EffectiveRtspPort` — перегрузку для `RadarModel`.
  Автопорт ONVIF радара: `basePort + world.Cameras.Count + world.Radars.IndexOf(radar)`
  (после камер); `0` при `basePort == 0`. RTSP-путь радара: `{radar.Id}` (одна сегментная
  строка, как у камеры по умолчанию); он занимает общий словарь путей вместе с потоками и
  replay камер.
- [x] `Editor/WorldValidation.cs`: `CheckRadar` — `Id` по `TokenPattern` и уникальный среди
  камер и радаров вместе; `Name` (как у камеры, не длиннее 64); порты 0..65535;
  `BindAddress` — конкретный IP, не `0.0.0.0`/`::`, при нём обязателен `RtspPort != 0`;
  пользователи непустые и уникальные. `CheckStreams`/`ClaimPath` регистрирует путь радара;
  `CheckEndpoints` строит единый список TCP-эндпоинтов камер и радаров (ONVIF и RTSP) и
  сравнивает именно **эффективные** порты: ONVIF — `RequestedPort`, RTSP —
  `EffectiveRtspPort(device, defaultRtspPort)` (при `RtspPort = 0` это общий `defaultRtspPort`;
  `0` означает эфемерный порт и в проверке конфликтов не участвует). ONVIF `(адрес, порт)` не
  повторяется, wildcard и конкретный адрес на одном порту несовместимы для обоих протоколов,
  ONVIF-порт не пересекается с RTSP-портом (в обе стороны; RTSP-порт могут делить несколько
  устройств по путям), эффективный автоматический ONVIF-порт не выходит за 65535.
- [x] `WorldValidation.Check`: общая уникальность ID отслеживаемых сущностей — `Walkers` и
  `Vehicles` вместе; человек и машина с одним `id` недопустимы, потому что мировой `id` идёт в
  `UUID`. Тест на конфликт Walker↔Vehicle.
- [x] `Editor/EditorApi.cs`: `PUT /api/radars/{id}` и `DELETE /api/radars/{id}` через существующие
  `Change`/`Upsert`/`Remove`; при DELETE отсутствующего — 404. В SSE `status` добавить
  `radarPorts` и `radarRtspPorts` (по аналогии с `onvifPorts`/`rtspPorts`).
- [x] Тесты (`EditorApiTests`/`WorldValidationTests` + новый `RadarModelTests.cs`):
  сериализация старого мира без `radars` и чтение нового с `radars: []`; уникальность id
  камера↔радар; уникальность id человек↔машина; автопорт после камер и стабильность явно
  заданных портов при удалении; конфликт ONVIF-порта с камерой и с другим радаром; конфликт
  ONVIF↔RTSP (радар↔камера, камера↔камера и радар↔радар) и выход авто-порта за 65535;
  `BindAddress` без `RtspPort`; wildcard+конкретный адрес; захват RTSP-пути радара и конфликт
  с камерным/replay; два радара на разных портах и два устройства с общим RTSP-портом дают
  разные URI; создание/удаление через API; `status` отдаёт порты радаров.

### M2. GroundTruthProvider

```
src/OnvifSim.Server/GroundTruth/
  GroundTruthProvider.cs
  GroundTruthFrame.cs
  GroundTruthObject.cs
```

```csharp
public sealed record GroundTruthObject(
    string Id,
    GroundTruthClass Class,
    Vec3 Position,          // X восток, Y вверх, Z юг; у наземных Y — высота поверхности, у БПЛА (M7) — абсолютная
    Vec3 Velocity,          // у наземных Y = 0; у БПЛА (M7) — полная 3D-скорость
    Orientation3D Orientation, // MVP: только yaw; M7: yaw/pitch/roll
    Vec3 Dimensions,        // ширина, высота, длина/глубина, метры
    GeoPosition Geo);       // WGS84 через WorldGeo.ToGeo

// Углы в градусах; yaw — по часовой от мирового -Z, pitch — вверх, roll — по часовой
// относительно продольной оси. В MVP pitch и roll — ноль.
public readonly record struct Orientation3D(float Yaw, float Pitch, float Roll);
```

Правила:

- один `TimeProvider.GetUtcNow()` на весь кадр; все объекты считаются в один момент. В OnvifSim это
  одновременно время симуляции и `UtcTime` кадра; отдельного `SimulationTime` нет, пока нет
  паузы/ускорения/перемотки;
- `Position` — центр основания объекта; у наземных `Position.Y = scene.Terrain.HeightAt(x, z)`, у
  БПЛА (M7) — абсолютная высота из маршрута;
- `Velocity` — вектор скорости движения: у наземных `(sin(h)·speed, 0, −cos(h)·speed)`, где `h` —
  истинный курс движения, а не `Orientation.Yaw` корпуса; у стоящего объекта — ноль. Поле
  трёхмерное, чтобы принять БПЛА, у которых скорость по Y не ноль и направление движения не
  совпадает с ориентацией корпуса;
- `Dimensions` — ширина, высота, длина/глубина; для машины — `VehicleModel.Width/Height/Length`;
  для человека — статический габарит тела из тех же пропорций, что рисует
  `Geometry/PersonMesh.cs` (вынести общий помощник, не дублировать числа; размах рук и фаза
  шага его не меняют);
- **Конвенция ориентации одна для радара, рендера и камеры.** `Orientation3D` — те же углы и тот же
  порядок, что у `Rendering.Orientation.FromAngles`: yaw — по часовой от севера (мировой −Z), pitch —
  вверх, roll — по часовой, если смотреть сзади. Повороты внутренние (intrinsic), в порядке
  yaw → pitch → roll: yaw вокруг вертикали, pitch вокруг получившейся поперечной оси (right), roll
  вокруг получившейся продольной (forward). Эквивалентно внешним поворотам в обратном порядке:
  roll, pitch, yaw вокруг исходных осей. Отдельной реализации в радаре нет: `Orientation3D`
  переводится в `Orientation` и обратно одним помощником, а `CameraPose.From` для камеры на
  носителе (M7) пользуется тем же `Orientation.FromAngles`/`Compose`. Тест M7 обязан проверить, что
  `Orientation.FromAngles(...)` даёт тот же forward/right/up, что и `AircraftMotion.PoseAt`, а
  ориентация бортовой камеры совпадает с той, что ушла в метаданные;
- классы пока `Person` и `Vehicle`; перечисление расширяемо;
- `GroundTruthObject` не содержит целого `ObjectId`: провайдер — чистая функция. Целый `ObjectId`
  выдаёт `RadarSession` при первом появлении UUID в сессии и не переиспользует, пока сессия жива
  (по Analytics spec удалённый `ObjectId` нельзя повторно использовать до переполнения счётчика);
  `UUID` — авторитетный ключ, `ObjectId` — целое, живущее в пределах сессии. Исчезнувший объект
  удаляется из карты, его `ObjectId` уходит в «выданные», а повторное появление того же `UUID` в
  той же сессии получает новый номер. Сессия заканчивается, когда уходит последний подписчик или
  меняется мир — тогда счётчик начинается заново;
- провайдер — чистая функция от `SceneState.Snapshot` и времени, без подписок и кэшей; регистрируется
  синглтоном, чтобы несколько радаров могли делить один расчёт (кэш на тик — только если
  профилирование покажет необходимость).

Контрольные направления для `Direction/yaw` берутся от **вектора движения** (вперёд радара —
истинный север, вправо — восток):

| Направление движения | X | Z | True heading | yaw |
|---|---|---|---|---|
| Север | 0 | −1 | 0° | 90° |
| Восток | +1 | 0 | 90° | 0° |
| Юг | 0 | +1 | 180° | −90° |
| Запад | −1 | 0 | 270° | 180° |

`Orientation.Yaw` в расширении остаётся авторитетным для ориентации корпуса; `Direction` —
стандартное представление направления движения для клиентов, которые его читают (у наземных только
yaw, у БПЛА ещё pitch). Для наземных объектов ориентация корпуса совпадает с направлением
движения, но численно углы разные: `Orientation.Yaw` — от севера, `Direction/@yaw` — от «вправо».
Для БПЛА (M7) направления могут и не совпадать, и тест обязан это поймать. В M7 к `Orientation`
добавляются pitch и roll, поэтому контракт `GroundTruthObject` не меняется.

- [x] `GroundTruthFrame`: `UtcTime`, список `GroundTruthObject`, список удалений (`Deleted`
  с `UUID`/`ObjectId` — выдаёт их `RadarSession`, провайдер только отдаёт текущий набор).
- [x] В `World/WalkerMotion.cs` добавить в `RouteMotion` явный признак движения (или
  `HasMotion(route, speed, returnMode)`), чтобы провайдер не выводил «стоит/идёт» из
  `Walked`; `Heading` стоящего объекта оставить прежним (`Standing`).
- [x] `GroundTruthProvider` — чистая функция `Capture(WorldModel world, DateTimeOffset
  now)` (или от `SceneState.Snapshot`): один `now` на кадр; обходит `world.Walkers` и
  `world.Vehicles` без фильтров `Detectable`/фрустума/укрытий; `Position.Y =
  new Terrain(world.Terrain).HeightAt(x, z)`; `Velocity` — `(sin h·speed, 0, −cos h·speed)`
  при движении и ноль у стоящего; `Orientation.Yaw` — курс корпуса (`WalkerPose.Heading` /
  `RoutePose.Heading`), pitch/roll в MVP нули; `Dimensions`: машина
  `VehicleModel.Width/Height/Length`, человек — из общего с `PersonMesh` помощника; `Geo` —
  `WorldGeo.ToGeo(world, Position)`. Зарегистрировать в DI (`Program.cs`) синглтоном без
  кэша.
- [x] `Geometry/PersonMesh.cs`: вынести пропорции человека в общий публичный помощник
  (`PersonDimensions(height)` или константы долей), который используют и `PersonMesh.Build`,
  и провайдер — числа не дублировать. Помощник отдаёт статический габарит тела (ширина плеч,
  глубина, высота) по пропорциям `Build`, не зависящий от фазы шага и размаха рук; тест
  фиксирует, что `stridePhase` не меняет `Dimensions`. `Position.Y` наземных — высота
  рельефа в точке, а не абсолютная высота.
- [x] Производные для документа (используются в M4, можно иметь готовый помощник уже здесь):
  `Direction` по вектору скорости — `yaw = normalize(90° − headingOf(vx, vz))` с
  `heading = atan2(vx, −vz)` (таблица контрольных направлений выше), `Speed = |v|`
  (горизонтальная у наземных), `Direction` отсутствует при нулевой скорости.
- [x] Тесты `GroundTruthTests.cs`: позиция и `Orientation` совпадают с
  `WalkerMotion`/`VehicleMotion` в тот же момент; `Orientation.FromAngles(Yaw, Pitch, Roll)`
  даёт тот же базис; `Detectable=false` не исключает; одноточечный маршрут — нулевая
  скорость, отсутствующий `Direction`; габариты машины точные; габариты человека — статический
  габарит тела и не зависят от `stridePhase`/размаха рук; склон даёт правильную `Y` и
  `GeoLocation`; контрольная таблица направлений; `Direction` строится по скорости; одинаковое
  время даёт одинаковый кадр; два радара получают одинаковый набор.
- [x] Тесты на `ObjectId` (непереиспользование, повторное появление) перенесены в M4 и выполнены
  там (`RadarSessionTests`, `RadarStreamsTests`): выдаёт его `RadarSession`, а не провайдер.

### M3. ONVIF-устройство радара

- [x] Абстракция устройства: `Onvif/OnvifDevice.cs` (`OnvifDevice`: `Id`, `Name`, `Users`,
  `Kind`) и `OnvifDeviceKind { Camera, Radar }`. `OnvifRequestContext` получает `Device` и
  типизированные `Camera`/`Radar` (бросок при неверном виде), `CurrentCamera` /
  `CurrentRadar`; `HasPtz` остаётся камерным свойством; `Uri`-хелперы (`StreamUriOf`,
  `XAddr`) работают для обоих видов, камерные `SnapshotUri`/`ReplayUri` — с проверкой вида.
- [x] `Onvif/CameraIdentity.cs` обобщить до `DeviceIdentity`: `Model` («Simulated virtual
  radar»), `HardwareId` (`OnvifSim-Radar`), `Hostname`, `EndpointReference`,
  `HardwareAddress`, `Scopes`. Scopes радара: `type/analytics`, hardware, name, location;
  **без** `Profile/M` и без `Network_Video_Transmitter`. Адрес endpoint reference остаётся
  производным от id.
- [x] `Onvif/OnvifDispatcher.cs`: `[OnvifService]` получает набор видов устройства (по
  умолчанию `Camera`; флаги/массив), привязки хранятся по `(request XName, kind)`, `Services`
  фильтруются по виду контекста, `ServiceCapabilities` ищется по
  `(namespace, kind)`. Одинаковый SOAP-элемент для камеры и радара больше не конфликтует.
  Логи и `IsAuthorized` переходят на `context.Device.Id`/`context.Device.Users`.
- [x] `Onvif/Services/DeviceHandlers.cs`: зафиксировать матрицу операций Device для камеры и
  радара: общие (`GetDeviceInformation`, `GetSystemDateAndTime`, `GetServices`,
  `GetServiceCapabilities`, `GetCapabilities`, `GetScopes`, `GetEndpointReference`, hostname,
  users, network, DNS/NTP, storage) обслуживают оба вида; камерные (`GetGeoLocation`/
  `SetGeoLocation`, `GetRelayOutputs`, `SetRelayOutputState`/`Settings`, `DeviceIoHandlers`)
  вынести в отдельный камерный обработчик. Для радара: `GetServiceCapabilities` —
  `GeoLocationEntries = 0`, счётчики IO = 0, без network-возможностей камеры; `GetCapabilities`
  не заявляет Media1, Events, Imaging, PTZ, DeviceIO, Recording/Search/Replay;
  `GetServices` отдаёт только сервисы этого вида; `GetNetworkProtocols` использует RTSP-порт
  радара. Тест фиксирует неизменность ответов камер после переноса.
- [x] `Onvif/Services/RadarMedia2Handlers.cs` (`[OnvifService(typeof(Media2),
  "media2_service", …, Kinds = Radar)]`): один фиксированный профиль «Radar View» с
  токенами `Profile_1`/`VideoSource_1`/`VideoSourceConfig_1`/`VideoEncoder_1`/`Metadata_1`/
  `VideoAnalytics_1`. Реализовать `GetProfiles`/`GetProfile`, `GetVideoSources`,
  `GetVideoSourceConfigurations`, `GetVideoEncoderConfigurations`/`Options` (значения
  фиксированы по M0), `GetStreamUri` (протоколы `RtspUnicast`/`RTSP`, URI
  `rtsp://host:<effectiveRtspPort>/{id}`), `GetSnapshotUri`, `GetMetadataConfigurations/
  Options/Set` (значения фиксированы, `PTZStatus` нет), `GetAnalyticsConfigurations` (одна
  фиксированная), `GetServiceCapabilities`, `SetSynchronizationPoint`. Форма профиля и
  тип устройства — строго по решению M0; запасной вариант (если D не прошёл) уточняется
  отдельно, универсальный fallback заранее не проектируется.
- [x] `Media2Handlers` камеры тоже получает `SetSynchronizationPoint` (закрыть общий пробел):
  общий хелпер запроса синхронизации, камера просит ключевой кадр/повтор текущего состояния,
  радар — полный документ. Оба обработчика вызывают один хелпер.
- [x] Analytics-сервис: добавить `ver20/analytics/wsdl/analytics.wsdl` в
  `Wsdl/onvifsim.wsdl`, namespace-маппинг `http://www.onvif.org/ver20/analytics/wsdl` в
  `generate.sh`, перегенерировать `OnvifContracts.cs` (нужна сеть, тэг `26.06`). Новый
  `Services/AnalyticsHandlers.cs` (`[OnvifService(typeof(Analytics), …)]` для радара):
  `GetServiceCapabilities` (`SupportedMetadata = true`) и `GetSupportedMetadata` — один
  `MetadataInfo` с vendor-типом (`urn:onvifsim`), детерминированный `SampleFrame` с одним
  `Human` и одним `Vehicle`; неизвестный `Type` — пустой ответ. `SampleFrame` строится тем же
  писателем, что и поток (общий `MetadataDocument`, см. M4), не отдельной копией XML.
  Зарегистрировать обработчик в списке `Program.cs`.
- [x] `Onvif/OnvifHost.cs`: единый словарь листенеров по id камер и радаров;
  `RequestedPort`/`RequestedAddress` для обоих; `HandleAsync` находит устройство, для
  радара не проверяет `CameraNetwork` и отдаёт `snapshot.jpg` из синтетического 2D-вида;
  `PortOf`/`AddressOf` работают для радаров (нужны редактору и discovery). Мир без камер
  поднимает ONVIF-листенер радара.
- [x] `Onvif/WsDiscoveryResponder.cs`: перебирает камеры и радаров; `Description` для
  радара с типом из решения M0 (базово `Types = tds:Device` без
  `dn:NetworkVideoTransmitter`; если M0 выберет NVT — с ним), XAddr device_service;
  Probe с пустым `Types` или `Device` отвечает обоим видам, Probe только с
  `NetworkVideoTransmitter` — камерам и, если M0 выбрал NVT, радарам; фильтр scopes общий;
  Hello/Bye на каждое устройство; `network.IsOnline` только для камер.
- [x] Аутентификация: `context.Device.Users` в диспетчере и snapshot; RTSP начнёт
  использовать `RadarModel.Users` в M4. Тест с заданными пользователями: Digest и на ONVIF,
  и на RTSP; пустые `users` — открытый режим симулятора.
- [x] Тесты `RadarOnvifTests.cs`: `GetServices` (Device, Media2, Analytics; нет камерных);
  `GetDeviceInformation`; `GetCapabilities`/`GetServiceCapabilities`; scopes (есть
  `type/analytics`, нет `Profile/M`); WS-Discovery по `Types` (и выбранный в M0 тип
  устройства); мир без камер; порты; `GetSupportedMetadata` и совпадение структуры с потоком;
  `SetSynchronizationPoint`; Digest на ONVIF при `users`; открытый режим; `GetVideoSources`/
  `GetVideoSourceConfigurations`/`GetVideoEncoderConfigurations` и `GetSnapshotUri` для
  «Radar View»; один и тот же SOAP-запрос к камере и радару даёт разные корректные ответы;
  камера после рефакторинга сохраняет прежние
  `GetCapabilities`/`GetServices`; согласованность `GetProfiles`/`GetStreamUri` (URI
  открывается после M4). Существующие `OnvifServerTests`/`OnvifOperationTests` должны
  остаться зелёными после рефакторинга.

### M4. RadarSession: видео, метаданные и RTSP

- [x] `Analytics/RadarSession.cs` и `Analytics/RadarSessionManager.cs`: **один производитель
  кадров** на радар. Менеджер хранит сессию по id радара и только управляет её жизненным
  циклом; отдельные `RadarAnalytics`/`RadarViewFeed` не создаются. Сессия запускается первым
  подписчиком (любого трека), останавливается последним; все подписчики получают одни и те же
  кадры одного тика. Внутри сессии: карта `UUID → ObjectId`, монотонный счётчик, множество
  активных, флаг `SetSynchronizationPoint`. Флаг сессионный: обработчик
  `SetSynchronizationPoint` вызывает `RadarSessionManager.RequestSynchronizationPoint(radarId)`;
  запрос любого клиента выставляет флаг для сессии, и следующий полный тик получают все
  подписчики; если активной сессии нет, операция успешна, а первый кадр нового подключения и
  так полный. `ObjectId` при этом не меняются. При остановке карта, счётчик и флаг очищаются,
  повторный запуск создаёт новую
  сессию. Гонка «последний отписался / новый подписался» не должна запускать два цикла одного
  радара. При правке мира (`Changed`, но не `Switched`) сессия живёт: исчезнувший объект
  получает `Delete`, вернувшийся `UUID` — новый `ObjectId`.
- [x] Тик `RadarSession`: один `SceneState.Snapshot` и одно `TimeProvider.GetUtcNow()`;
  `GroundTruthProvider.Capture(world, now)`; выдача/удаление `ObjectId`; один
  `RadarViewRenderer.Render`; кодирование видео (JPEG через `JpegEncoder`, при требовании
  VMS — H.264 существующим ffmpeg-путём и RTP-пакетизацией, без собственного видеокодека);
  сборка XML через `MetadataDocument`; публикация одного `RadarFrame` (`UtcTime`, общий
  `CaptureTimestamp`, видео, XML) всем подписчикам. Первый кадр отдаётся сразу при подписке.
  Видео рендерится/кодируется, только если есть подписчик видео; метаданные — если есть
  подписчик метаданных (снимок мира всё равно один).
- [x] `GroundTruth/RadarViewRenderer.cs`: чистая функция
  `Render(WorldModel world, GroundTruthFrame frame, int width, int height)` → `Frame` (RGBA).
  Минимальная схема: нейтральный фон, координатная сетка и маркеры объектов; дороги, контуры
  зданий и рельеф в MVP не рисуются (при необходимости добавляются позже). Ортогональная
  проекция сверху, север сверху (мировой −Z — вверх экрана), весь мир вписан в кадр с
  сохранением пропорций и letterbox. Люди — кружки/простые силуэты, машины — ориентированные
  прямоугольники; мелкие объекты обводятся маркером минимального видимого размера с
  сохранением точного центра; подпись/ID по возможности. **Ориентация прямоугольника задаётся
  `Orientation.Yaw` (ориентация корпуса), а не вектором скорости:** указатель направления
  движения, если рисуется, берётся из `Velocity`/`Direction`. У наземных они обычно совпадают,
  но контракт разный, и смешивать их нельзя. Масштаб фиксирован, собственного зума нет.
  Разрешение/частота/кодек — из M0 (ориентир 1280×720, 10–15 кадров/с; 1080p не нужен). Это
  визуализация: в метаданные пиксели не возвращаются.
- [x] `Onvif/MetadataDocument.cs`: вынести общие XML-помощники и второй писатель для
  `GroundTruthFrame` (`WriteRadar`/перегрузка `Write`): `tt:MetadataStream/tt:VideoAnalytics/
  tt:Frame/tt:Object` с `ObjectId` и `UUID` (UUID = мировой id, например `walker-1`);
  `Appearance/Class` (`Human`/`Vehicle`, как у камеры); `Appearance/Shape/BoundingBox` в
  координатах синтетического кадра, но **по тем же правилам и через тот же помощник, что
  камерный `BoundingBox`** (общий `FrameBox`/преобразование координат, без отдельной
  трактовки для радара); `Appearance/Extension/ons:GroundTruth` (`urn:onvifsim`) с `Position`,
  `Velocity`, `Orientation(yaw,pitch,roll)`, `Dimensions`; `Appearance/GeoLocation`
  (`WorldGeo.ToGeo`); `Behaviour/Speed` и `Behaviour/Direction` (`yaw` по вектору движения;
  `pitch` у БПЛА в M7; при нулевой скорости `Direction` отсутствует, при нулевой
  горизонтальной — только pitch); удаления — `tt:ObjectTree/tt:Delete` с `ObjectId` (форма по
  XSD/спецификации Analytics). Один писатель используется и для потока, и для `SampleFrame`.
  В камерном `WriteObject` добавить `UUID` = `TrackedObject.ObjectKey` (мировой id); целые
  `ObjectId` камер не менять.
- [x] RTSP: не переименовывать `CameraStreams` ради переименования и не переписывать
  видеотранспорт. Минимально расширить существующее разрешение путей/источник (или добавить
  рядом `RadarStreams` и делегировать ему радарные пути, если так диф меньше): путь радара
  `{id}` на его RTSP-порту; `RtspMedia` с `track1` — синтетическое видео (JPEG/H.264 по M0) и
  `track2` — metadata (`application`, `MetadataPacketizer`, PT 107,
  `vnd.onvif.metadata/90000`); авторизация по `RadarModel.Users`; `Exists`/`DeviceIdOf`
  знают радаров. Отправка: каждый тик, пока есть объекты или удаления; пустой кадр при
  исчезновении последнего, затем heartbeat раз в секунду; флаг `SetSynchronizationPoint`
  заставляет немедленно отправить полный документ всем подписчикам сессии.
- [x] `Streaming/RtspHost.cs` и `RtspEndpoints.cs`: в `wanted` входят и радары (радарный
  путь `{id}`, порт `EffectiveRtspPort(radar, options.RtspPort)`); мир без камер всё равно
  поднимает RTSP-листенер; `CloseSessionsAsync` закрывает сессии исчезнувшего радара.
  **Порядок смены мира:** `WorldStore.Switched` вызывается раньше `Changed`, а
  `SceneState.Current` обновляется только по `Changed`; на `Switched` `RadarSessionManager`
  завершает все сессии и отцепляет подписчиков, а RTSP-сессии радаров закрываются (даже если
  id/путь совпали в новом мире); затем `Changed` поднимает новые листенеры и сцену. `Program.cs`:
  регистрация `GroundTruthProvider`, `RadarSessionManager`; подписка на `Switched` — в
  менеджере/`RtspHost` или в `Program.cs` рядом с replay-очисткой.
- [x] Тесты `RadarStreamsTests.cs` (и расширение `CameraStreamsTests`/`AnalyticsTests`):
  DESCRIBE — два трека `track1` видео и `track2` metadata (`m=application`,
  `vnd.onvif.metadata/90000`); PLAY по RTP/UDP и RTP/RTSP/TCP отдаёт видео и XML; склейка RTP
  по маркеру; кадр видео и метаданные одного тика имеют один capture timestamp и `UtcTime`;
  все подписчики получают один и тот же кадр, параллельного второго цикла нет; проекция
  сверху ортогональна и север сверху, маркер объекта совпадает с `BoundingBox` и `Position`
  в допуске; прямоугольник машины ориентирован по `Orientation.Yaw`, а указатель движения —
  по `Velocity` (тест с разными углами корпуса и скорости); `UUID` = мировой id;
  координаты/скорость/курс/габариты/`GeoLocation` совпадают с `GroundTruthProvider`; XML
  валиден по официальной XSD (файлы схемы положить в тестовые ресурсы с версией и проверять
  `XmlSchemaSet`/`xmllint`, не в горячем пути); `SampleFrame` и поток одной структуры;
  `SetSynchronizationPoint` от одного клиента даёт полный документ всем подписчикам сессии и
  не меняет `ObjectId`;
  `snapshot.jpg`/`GetSnapshotUri` отдаёт синтетический кадр; объект за домом и
  `Detectable=false` присутствуют и нарисованы; удалённый объект даёт `Delete`, `ObjectId`
  не переиспользуется, вернувшийся `UUID` получает новый `ObjectId`; смена мира закрывает
  RTSP-сессии радара, старых кадров и `UUID` нет, счётчик сброшен, клиент переподключается к
  новой сцене; несколько одновременно подключённых клиентов видят одну сессию и согласованные
  видео/метаданные; радар без камер работает; пустой мир даёт heartbeat; интеграционный тест
  «камера ↔ радар»: один человек имеет один `UUID` в analytics камеры и в потоке радара,
  координаты согласованы в допуске. Тест Digest на RTSP при `users`, открытый режим без
  пользователей.

### M5. Редактор

- [x] `src/OnvifSim.Web/src/model.ts`: интерфейс `Radar`, поле `World.radars`,
  `ServerStatus.radarPorts`/`radarRtspPorts`; `api.ts`: `putRadar`, `deleteRadar`.
- [x] `store.ts`: `Selection` с `kind: 'radar'`, создание радара (id `radarN`, имя «Virtual
  radar N», порты 0, пользователи как у камеры или открытый режим — зафиксировать в UI),
  `updateRadar` через `edit`/`PUT /api/radars/{id}`, удаление в `removeSelected`; правка
  порта/имени/пользователей не ломает оптимистичный undo/redo.
- [x] `Toolbar.tsx`/`App.tsx`: пункт добавления «Virtual radar» в палитре Add (создаёт
  радар сразу, без клика по земле — у радара нет позиции в 3D и маркера).
- [x] `panels/ObjectTree.tsx`: группа «Radars» рядом с «Cameras» (имя/id, выбор
  `{kind:'radar', id}`); пустая группа показывает «None».
- [x] `panels/RadarInspector.tsx`: id, имя, ONVIF-порт (0 — авто), bind address, RTSP-порт
  (0 — общий), пользователи (общий компонент с `CameraInspector`/`UsersDialog`); блок
  адресов: ONVIF URL `http://host:<radarPort>/onvif/device_service` и RTSP URI
  `rtsp://host:<radarRtspPort>/<id>` (без логина/пароля в URI — авторизация через Digest,
  учётные данные вводятся отдельно); описание фиксированного профиля «Radar View»
  (разрешение/частота/кодек из M0, только для чтения); без 3D-маркера и без управления зумом.
- [x] E2E (`e2e/editor.spec.ts`): создать радар через палитру, переименовать, сменить
  ONVIF-порт и пользователя, увидеть endpoint/RTSP URI, удалить; отдельный сценарий
  undo/redo: создать радар, изменить настройки, удалить, Undo, изменить снова, Redo;
  проверить `/api/world` (`radars`) и `status.radarPorts`.

### M6. Клиенты, документация, живой стенд

- [x] `OnvifLib.Probe --discovery`: убедиться, что радар виден отдельно от камер (если
  Probe фильтрует `NetworkVideoTransmitter` и радар не показывает — поправить Probe в
  `../OnvifLib` и выпустить/обновить пакет отдельной задачей, не подменяя фильтр в
  симуляторе).
- [x] `ffprobe`/`ffplay` на видеопотоке и metadata-потоке; целевая независимая VMS видит
  «Radar View» как обычное видео и читает объекты радара (полный цикл регистрации из M0).
- [x] Мультиклиентская проверка: несколько одновременно подключённых клиентов получают одну
  сессию радара и согласованные видео/метаданные; повторное подключение VMS сохраняет
  конфигурацию радара и восстанавливает поток.
- [x] README (`Features`, `RTSP`/`Metadata`, `ONVIF`, `Ports`): радар, его профиль
  «Radar View», синтетическое 2D-видео как визуализация, extension `urn:onvifsim`,
  ограничения и честная формулировка «подмножество интерфейсов Profile M, не
  Profile M-устройство», какие операции остались на M8; CHANGELOG (`## Unreleased`).
- [x] Живой стенд: мир без камер (только радар) и смена мира — проверить вручную/через
  e2e: листенеры поднимаются, старые сессии закрываются, новые объекты с новым временем,
  видео и метаданные приходят вместе.
- [x] Обновить этот план: отметить M0–M6, записать итоги M0 и решение по целевому VMS;
  при закрытии перенести в архив по правилам ta_vms.

**Итоги M6 (2026-12-19).** Проверки выполнены на живом стенде `../OnvifSim` (Debug-сборка,
отдельные порты 18380/18560/8210+, `--data /tmp/m6-onvifsim`).

- **`OnvifLib.Probe --discovery` (OnvifLib 1.3.2 из `../OnvifLib`, `main`).** Радар виден
  отдельно от камер: в таблице рядом с `Village fixed` (`OnvifSim-Fixed`, 8210),
  `Tower PTZ` (`OnvifSim-PTZ`, 8211) и `Chase camera` (`OnvifSim-Fixed`, 8212) стоит
  `Virtual radar`, `OnvifSim-Radar`, 8213; `ProbeMatch/Types` — `dn:NetworkVideoTransmitter
  tds:Device`, scopes `type/analytics`, hardware, name, location без `Profile/M` и
  `Network_Video_Transmitter`. Правка Probe/OnvifLib не потребовалась (видимость даёт решение
  M0 о типе устройства), фильтр в симуляторе не подменялся. Подключение Probe к радару:
  `Camera.Create`/`GetServices` (Device, Media2, Analytics), `GetDeviceInformation`
  (`Simulated virtual radar`, `OnvifSim-Radar`), `GetProfiles` (`Profile_1`, «Radar View»,
  1280×720 JPEG), `GetStreamUri`, `GetImage` (27321 байт), `GetVideoEncoderConfigs`,
  `GetMetadataConfigs`, `GetAnalyticsConfigs`, `GetVideoSources`/`GetVideoSourceConfigurations`
  отвечают; `GetSupportedMetadata` в Probe 1.3.2 не вызывается; камерные шаги Probe (OSD,
  analytics modules/rules, `GetRelayOutputs`) получают `ActionNotSupported` — это
  документированные пробелы MVP.
- **`ffprobe`/`ffplay`/`ffmpeg`.** На `rtsp://127.0.0.1:18560/radar1` (TCP и UDP) ffprobe
  показывает `video mjpeg 1280×720 10/1` и `data`-трек; `ffmpeg -map 0:v` декодирует кадры,
  `-map 0:d -c copy -f data` отдаёт XML `tt:MetadataStream` с `UUID`/`ObjectId`/`GroundTruth`;
  `ffplay` (SDL dummy в headless) запускает и полный поток, и URL `/track2` без ошибок.
  `snapshot.jpg` — JPEG 1280×720.
- **Целевая VMS — наша `ta_vms`** (`master`, стенд `scripts/dev-up.sh --no-demo`, инфраструктура
  Docker): радар добавлен как камера через `POST /api/live/cameras` (`Profile_1`,
  `http://127.0.0.1:8210/onvif/device_service`); `video_srv` нашёл ONVIF metadata track
  (`stream_index=1`), подключился к `rtsp://127.0.0.1:18560/radar-only`, опубликовал H.264
  1280×720 в MediaMTX (поток читается через `vms_read`); `/api/analytics/live` отдаёт детекции
  радара (`person`, `confidence=1`, bbox 0,009×0,0165 ≈ 12×12 px, ~10 Гц). Сторонняя
  независимая VMS не проверялась (в M0 оставлена опциональной).
- **Мультиклиентская проверка и переподключение VMS.** Три одновременных RTSP-клиента
  (два metadata + один video) дали в логе одну строку `Radar radar1: session started`; все
  получили одни и те же тики `UtcTime` и одинаковое соответствие `ObjectId↔UUID` (29 общих
  тиков, совпадение полное). Перезапуск `video_srv` (`dev_stack.py restart vms`) сохранил
  конфигурацию радара в ta_vms и восстановил поток и детекции; перезапуск OnvifSim на том же
  каталоге данных поднял активный мир с радаром, watchdog `video_srv` переподключился, поток и
  H.264 в MediaMTX восстановились.
- **README и CHANGELOG.** README дополнен в `Features` (виртуальный радар и редактор),
  `Editor`, `RTSP`/`Metadata`, `ONVIF` и `Ports`: профиль «Radar View», синтетическое 2D-видео
  как визуализация, extension `urn:onvifsim`, честная формулировка «publishes metadata in the
  shape of ONVIF Profile M … subset of its interfaces … not a Profile M device», перечень
  операций на M8 и позиционность авто-портов. В CHANGELOG добавлены записи `## Unreleased`.
- **Живой стенд: мир без камер и смена мира.** Создан мир `radar-only` без камер, проводов,
  ламп и объектов — только радар `radar-only` и `walker-a`/`car-a`: SSE `status` отдаёт
  `onvifPorts={}`, `radarPorts={radar-only: 8210}`, `radarRtspPorts={radar-only: 18560}`;
  ONVIF-листенер на 8210 отвечает (`snapshot.jpg` 200, JPEG 1280×720); RTSP-поток в одной
  сессии отдаёт видео (декодируется) и metadata (`walker-a`, `car-a`). После переключения на
  `radar-next` (тот же id радара, в мире только `walker-b`): старая RTSP-сессия закрыта в момент
  смены (в логе `session stopped`/`closed`, клиент новых кадров не получил; в старом документе
  только `walker-a`/`car-a` со временем до 15:57:49.012Z при смене в 15:57:49.930Z); листенеры
  поднялись снова на тех же портах; новый поток отдаёт только `walker-b` с `ObjectId=1` и
  временем после смены (15:57:52.224Z+), видео снова декодируется. То же покрыто тестами
  `RadarOnlyStreamsTests` и `RadarWorldSwitchTests`; живая проверка подтвердила поведение
  бинарника.
- **Проверки репозитория.** `dotnet build OnvifSim.slnx` — 0 ошибок; `dotnet test
  tests/OnvifSim.Tests --no-build` — 446 тестов пройдено; веб-часть в M6 не менялась.

### Открытые вопросы до старта кода

1. **Целевая VMS для M0 и M6:** решено 2026-12-19 — эталон M0 — наша `ta_vms` (текущий `master`
   на локальном dev-стенде, клиент `OnvifLib` 1.3.2 в `VmsOnvif`). Сторонняя VMS в M0 не
   обязательна; если появится — проверяется в M6. `OnvifLib.Probe` и `ffprobe` — дополнительные
   клиенты.
2. **Форма RTSP-пути и треков радара:** решено в M0 — путь `{radar.Id}` (в спайке `radar`),
   `track1` видео и `track2` metadata; `ta_vms` принял эту форму через `video_srv`/libavformat.
3. **Vendor-тип `GetSupportedMetadata`:** тест и начало M3 начинаются с `urn:onvifsim` /
   `ons:GroundTruth`; если целевая VMS ожидает иной QName или перечисление — решение M0
   фиксирует его.

## M7. БПЛА: самолётного типа и квадрокоптер (после MVP)

Это отдельный этап, а не часть первого радара: он меняет модель мира, рендер, детектор камер и
редактор, а не только источник эталона. Радар к нему уже готов: `GroundTruthObject` трёхмерный,
`Velocity.Y` не зашит в ноль, `Orientation3D` уже содержит yaw/pitch/roll (в MVP заполнен только
yaw), классы расширяемы.

**Модель.** `AircraftModel` с видом `FixedWing` или `Quadcopter`, 3D-маршрутом (точки X/Y/Z, а не
`GroundPoint`), скоростью, габаритами, цветом и `Detectable`. Y — абсолютная высота в мировых
метрах, а не высота над рельефом; маршрут задаёт высоту явно, поэтому полёт над холмом и снижение
описываются точками. Для квадрокоптера одна точка — зависание. `Return` — как у наземных маршрутов.

**Движение.** `AircraftMotion.PoseAt` по тому же принципу, что `RouteMotion`: та же точка в то же
время, детерминированно. Курс — по сегменту; для самолётного типа дополнительно тангаж и крен по
сегментам, для квадрокоптера — курс и, при необходимости, наклон.

**GroundTruthProvider.** Обходит `world.Aircraft` в том же проходе, что людей и машины, вызывает
`AircraftMotion.PoseAt` в тот же `UtcTime`, передаёт абсолютную высоту, полный 3D-вектор скорости,
`Orientation` с yaw/pitch/roll и габариты. `UUID` — тот же, что у камерной аналитики; классы `Aircraft`/`Drone`
согласованы с камерой. `Direction` считается по вектору скорости, поэтому квадрокоптер, летящий
боком, даёт `Orientation.Yaw` и `Direction` в разных направлениях — это отдельный тест.

**Рендер.** `Geometry/AircraftMesh.cs` (фюзеляж, крылья, пропеллеры/роторы), `SceneBuilder`,
`CachingFrameRenderer` и `RenderScene` учитывают воздушные объекты; камера видит их в кадре, если
они в поле зрения и не закрыты рельефом/домом.

**Камера на БПЛА.** Оба вида могут нести камеру — так же, как машина. `CameraModel` получает
`MountedOnAircraftId` рядом с существующим `MountedOnVehicleId`; заполнен ровно один из двух, поле
`MountedOnVehicleId` не переименовывается (оно уже лежит в файлах миров). `CameraPose.From`
получает общий `HostPose` от машины или БПЛА: для машины — курс, для БПЛА — полная ориентация
(курс, тангаж, крен), поэтому смещение и ориентация крепления камеры считаются в системе координат
носителя, а не только по курсу. `CameraMarkers`, `ObjectDetector` и `CachingFrameRenderer`
исключают носитель из собственной картины и аналитики, как сейчас исключают машину.
`DeviceHandlers.GetGeoLocation` отвечает положением и ориентацией носителя, `SetGeoLocation` для
такой камеры отказывает. `WorldValidation` проверяет, что носитель существует и что заполнен только
один из двух ID.

PTZ-камера на БПЛА: математика крепления уже жёсткая и должна скомпоноваться с полной ориентацией
носителя; это проверяется тестом. Если поведение окажется неоднозначным (например, «вверх» для
оператора на кренящемся самолёте), в M7 допускается ограничить БПЛА фиксированными камерами и
вынести PTZ в отдельный этап.

**Детектор камер.** `DetectionKind` получает `Aircraft`; `ObjectDetector` обходит
`world.Aircraft`, класс в метаданных — `Aircraft` (или `Drone` для квадрокоптера и `Aircraft` для
самолётного типа — решается тестом с VMS). `MinBoxHeight` применяется как к наземным; укрытие
проверяется по фактическому 3D-положению объекта, а не по точке на земле под ним. Важно: класс
должен совпадать у камеры и радара, иначе сопоставление сломается.

**Редактор.** Создание/редактирование БПЛА, 3D-маршрут, вид, высота, габариты, `Detectable`;
отображение в 3D и в дереве. В панели камеры выбор носителя — машина или БПЛА; при выборе БПЛА
смещение и ориентация крепления трактуются в его системе координат.

**Тесты:** детерминированное 3D-положение; высота не берётся из рельефа; камера видит БПЛА в
кадре; радар отдаёт тот же `UUID`, 3D-позицию, скорость и габариты; объект за домом не виден камере,
но виден радару; класс совпадает у камеры и радара; редактор создаёт/удаляет БПЛА; камера на
квадрокоптере и на самолётном типе следует за носителем (положение и ориентация, включая тангаж и
крен), носитель не попадает в собственную картину и аналитику; ориентация бортовой камеры,
посчитанная `CameraPose.From`, совпадает с базисом `Orientation.FromAngles(Yaw, Pitch, Roll)` из
метаданных радара для того же момента; `SetGeoLocation` для такой камеры отказывает; камера без
существующего носителя не теряет картину; квадрокоптер, летящий боком, даёт `Orientation.Yaw` и
`Direction` в разных направлениях, `Orientation` заполняет pitch/roll, а вертикальная скорость
отражается в `Direction/pitch`.

**Почему после MVP.** Первый радар должен доказать транспорт, Profile M и эталон на двух простых
классах. БПЛА добавляют новую геометрию, 3D-маршруты, рендер и детекцию — это отдельный риск,
который не должен блокировать проверку самого радара.

## Матрица проверок

| Проверка | Ожидание |
|---|---|
| Мир без камер | ONVIF- и RTSP-листенеры радара поднимаются |
| WS-Discovery, `Types=tds:Device` | радар найден (базовый тип; NVT — по решению M0) |
| WS-Discovery, `Types=dn:NetworkVideoTransmitter` | радар не отвечает, если M0 не выбрал NVT |
| Scopes MVP | есть `type/analytics`; нет `Profile/M` до M8 |
| `GetServices` | Device, Media2, Analytics; камерных сервисов нет |
| `GetSupportedMetadata` | детерминированный `SampleFrame`, 구조 совпадает с потоком |
| Media2 `GetProfiles`/`GetStreamUri` | один профиль «Radar View», URI радара |
| `SetSynchronizationPoint` | принят; следующий полный документ получают все подписчики сессии, `ObjectId` не меняются |
| RTSP DESCRIBE | `track1` видео и `track2` `m=application`, `vnd.onvif.metadata/90000` |
| RTSP PLAY | видео и XML приходят; кадр и метаданные одного тика имеют одно время; `UUID` = ID мира |
| RTP/UDP и RTP/RTSP/TCP | оба транспорта отдают видео и XML |
| Синтетический вид | ортогональная проекция сверху, север сверху, весь мир в кадре; мелкий объект обведён маркером минимального размера, маркер совпадает с `BoundingBox` и `Position` |
| Зум | собственного зума нет; масштаб фиксирован, приближение — в VMS/плеере |
| `snapshot.jpg`/`GetSnapshotUri` | отдаёт синтетический 2D-кадр (для D) |
| XSD | `SampleFrame` и поток валидны по официальной схеме |
| Камера ↔ радар | один `UUID` у человека в analytics камеры и в потоке радара |
| Координаты | Position из `WalkerMotion`/`VehicleMotion` в тот же `UtcTime` |
| `GeoLocation` | `WorldGeo.ToGeo` |
| `Behaviour` | `Speed` = модуль скорости; `Direction` — по вектору движения, не по ориентации |
| Система координат `Direction` | yaw 0° — вправо (восток), 90° — вперёд (север); диапазон [−180°, 180°] |
| `Orientation` и `Direction` | у наземных направление движения и корпус совпадают; у стоящего `Direction` отсутствует |
| `Orientation.Yaw` vs `Direction` | у БПЛА, летящего боком, различаются; pitch — по вертикальной скорости |
| Габариты | машина W/H/L; человек — статический габарит из пропорций `PersonMesh` |
| `Detectable=false` | объект всё равно в потоке и нарисован |
| Укрытие камерой/домом | радар не зависит от камер и укрытий |
| Удаление объекта | `ObjectTree/Delete`; `ObjectId` не переиспользуется |
| Повторное появление | тот же `UUID`; новый `ObjectId`, старый не возвращается |
| Смена мира | старые `UUID` и кадры не остаются; новые объекты с новым временем; RTSP-сессии закрыты |
| Аутентификация | UsernameToken и Digest/Basic; пустые `users` — без пароля |
| Порты | конфликт ONVIF↔камера/радар и ONVIF↔RTSP, выход авто-порта отклонены валидацией |
| Два радара | оба на своих портах, оба видны |
| Несколько клиентов | одна сессия, согласованные видео/метаданные |
| Детерминизм | при фиксированном `TimeProvider` кадр и метаданные воспроизводимы |
| Редактор | создать/изменить/удалить, undo/redo, endpoint показан |
| Реальный клиент | `OnvifLib.Probe`, `ffprobe`/`ffplay`, одна VMS видит видео и объекты |

## Что сознательно не входит в первую версию

- Отдельный HTTP API для Ground Truth.
- События объектов (`tns1:RuleEngine/ObjectDetection/Object`) — следующий этап после MVP.
- БПЛА (самолётного типа и квадрокоптер), включая опциональные камеры на них, — отдельный этап M7
  после MVP: модель мира, рендер, детектор камер, крепление камеры и редактор.
- Статические объекты мира, включая припаркованные автомобили: камерный `ObjectDetector` их не
  обнаруживает, поэтому в эталоне радара они появятся только вместе с детектором камер.
- Зоны, физические ограничения радара, настройка классификации.
- Экспорт датасетов и метрики (Precision/Recall/mAP).
- Маркер радара в 3D и его положение в мире.
- `UpdateRate`, настройка разрешения/частоты/качества видео радара и другие настройки без
  текущего требования: видео радара фиксированное, параметры выбираются в M0.
- Собственный зум/область обзора радара (PTZ-сервис или настройка редактора): масштаб фиксирован
  на весь мир, приближение — средствами VMS/плеера; если понадобится, отдельная настройка.
- Полный обязательный набор Profile M: `AddConfiguration`/`RemoveConfiguration`, CRUD
  аналитических модулей, `SystemReboot`, `GetDiscoveryMode`/`SetDiscoveryMode`,
  `SetScopes`/`AddScopes`/`RemoveScopes`, `GetServiceCapabilities` Event, события
  `ProfileChanged`/`ConfigurationChanged` — M8, если понадобится.
- RTP/RTSP/HTTP/TCP и RTP/RTSP/HTTPS/TCP: существующий RTSP-сервер их не поддерживает; это
  обязательный транспорт Profile M, поэтому его отсутствие — ещё одна причина не называть MVP
  Profile M-устройством. Нужен отдельный этап (M8), если целевая VMS его требует.

## Критерии готовности MVP

1. В редакторе OnvifSim можно создать радар.
2. Радар находится через WS-Discovery с типом из решения M0 (базово `tds:Device`) и не заявляет
   scope `Profile/M`.
3. К нему подключается обычный ONVIF-клиент (`OnvifLib.Probe`, VMS).
4. Клиент получает Media2-профиль «Radar View» с синтетическим 2D-видеопотоком (вид сверху),
   `snapshot.jpg`/`GetSnapshotUri` и metadata-поток с `tt:Object` для всех людей и машин.
5. `UUID`, координаты, скорость, курс и габариты совпадают с состоянием мира в тот же момент;
   видео-кадр и метаданные относятся к одному снимку мира.
6. Всё работает в мире без камер; объекты за укрытиями и с `Detectable=false` присутствуют
   и нарисованы.
7. `Direction` — по вектору движения, `ObjectId` не переиспользуется, удаление объекта сообщается
   через `ObjectTree/Delete`.
8. README честно перечисляет, что реализовано подмножество интерфейсов Profile M, и какие
   обязательные операции остались на M8.
9. Тот же мир и то же время дают воспроизводимый результат (видео и метаданные).

## Риски и открытые вопросы

- **Главный риск — форма Media2-профиля и тип устройства** (M0): синтетическое 2D-видео +
  metadata (D) проверяется на целевой VMS до начала M3. В M0 проверяется полный цикл
  регистрации; успешный `ffprobe` не считается доказательством. Если D не принимается,
  фиксируется причина и отдельно выбирается один запасной эксперимент (A/B/C), без заранее
  спроектированной универсальной реализации.
- **Совместимость синтетического видео.** Целевая VMS может требовать конкретный кодек (H.264/
  MJPEG), тип `NetworkVideoTransmitter`, определённое разрешение/частоту или `Shape/BoundingBox`;
  это проверяется в M0, а форма профиля и тип устройства фиксируются по итогам. Оптическая
  имитация камеры не делается: вид сверху ортогонален и не зависит от 3D-позы.
- **`GetSupportedMetadata`.** Нужен корректный `SampleFrame` по Analytics-спеке; неизвестно, какой
  `Type` ожидают конкретные VMS. Начинаем с vendor QName, валидируем XSD и проверяем поток.
- **`ObjectId` vs `UUID`.** Клиенты, которые ключуются только на целый `ObjectId`, увидят не ID
  мира; это осознанно, ID мира — `UUID`. `ObjectId` выдаётся при первом появлении в сессии и не
  переиспользуется, пока сессия жива; вернувшийся объект получает новый `ObjectId` при том же
  `UUID`, а после смены мира это новая сцена с новым счётчиком. Тесты и VMS-сопоставление идут по
  `UUID`.
- **Неполный обязательный набор Profile M.** MVP — подмножество; Add/RemoveConfiguration, CRUD
  аналитических модулей, SystemReboot, discovery-scope setters, Event-сервис, события
  ProfileChanged/ConfigurationChanged и RTSP over HTTP/HTTPS остаются на M8. В README и панели
  радара это сказано явно; устройство не называется Profile M-соответствующим, пока таблица
  соответствия не закрыта.
- **`UUID` и несколько миров/экземпляров.** В пределах мира `UUID` уникален; при сравнении
  нескольких миров или экземпляров симулятора нужен префикс пространства имён мира, иначе
  `walker-1` в двух мирах — один и тот же UUID.
- **Время.** Сейчас `TimeProvider` — и время симуляции, и `UtcTime`. Если появится пауза/перемотка,
  `GroundTruthFrame` получит отдельное время; до этого контракт не усложняется.
- **Производительность.** Один проход по всем людям и машинам на тик; для больших миров —
  профилировать и при необходимости кэшировать общий кадр на тик между радарами. Синтетический
  2D-рендер и кодирование 1280×720 на 10–15 кадров/с выполняются только при подписчике;
  статичный фон можно кэшировать, сообщения — батчить; при нескольких радарах замерить CPU и при
  необходимости снизить частоту/разрешение по решению M0. БПЛА (M7) добавляют объекты в тот же
  проход и рисуются тем же `RadarViewRenderer`.

## Нормативные ссылки

- ONVIF Profile M Specification v1.0 и ONVIF Profiles Conformance Device Test Specification
  **Version 21.12 (December 2021)**, сверено по `onvif/testspecs` main
  `c7b7b65b292a86e0a403334f41ec5fc8c5466dd8` — обязательный набор операций и scope
  `onvif://www.onvif.org/Profile/M`. Версия и ревизия зафиксированы намеренно: при обновлении
  спецификации таблица соответствия пересматривается, а не считается «актуальной» по умолчанию.
- ONVIF Media 2 Service Specification 26.06, раздел 5.7 — `SetSynchronizationPoint`.
- ONVIF Analytics Service Specification 26.06 — `Object Identifier` (`ObjectId` и `UUID`),
  `Removed`/`Idle`, `ObjectTree/Delete` и запрет повторного использования удалённого `ObjectId`.
- ONVIF Metadata Stream schema (`metadatastream.xsd`) — `tt:Behaviour/Direction`:
  yaw 0° — вправо от устройства, 90° — вперёд, pitch 90° — вверх; `tt:GeoOrientation` — углы
  поворота вокруг осей устройства.
- ONVIF Streaming Specification — RTP payload `vnd.onvif.metadata` и транспорты RTP/UDP,
  RTP/RTSP/TCP, RTP/RTSP/HTTP/TCP, RTP/RTSP/HTTPS/TCP.
- ONVIF Core Specification — WS-Discovery, scopes и аутентификация Digest.
