# 47c — Локальная инфраструктура и вход Node в контур Site

[Контракт 47](47-autonomous-nodes.md) · **Зависимости:** 47a. Три последовательные проверки:
локальный контур без сети, два контура с тестовым членством, сквозной поток с отменой. Не ждать
пустого Site из 47b: использовать тестовые процессы и существующие RPC. Снимки — 47d, доставка
и перевод клиентов — 47g, продуктовые ключи и членство — 47h.

## 1. Контур на машине

- [ ] Продолжить 48 в `../ta_install`: `node-db-init`, `distributed.sh`, `TaVmsHost`
  (`Infrastructure.DatabaseNames/ResolveServer`,
  `StackConfig`, `DaprComponents`, `Supervisor`), `windows/config/services.json`. Снять ограничение
  на один блок `POSTGRES_FS_*` **заменой на список из манифеста экземпляра**, не выдачей всего env.
  Сохранить `node.env`/`site.env` и том `ta_fs`. Создавать БД штатно по полным `POSTGRES_<NAME>_*`
  без fallback на Site; миграции выполняет владелец. На нативном Linux запускать тот же `prepare-databases.sh`
  с окружением слота до сервисов, не вводить третий список имён. Сначала state, конфигурация с 47d, журнал
  адаптеров с 47e и аналитика с 47f. Учесть не только создание БД, но и DSN сервисов и компонента.
- [ ] Взять однокомпьютерный вариант `DaprComponents.Configuration`: SQLite `connectionString`
  на локальном диске **свой на контур**, `DAPR_HOST_IP=127.0.0.1`, разные порты, включая internal,
  API и metrics. Убрать для этих профилей требование LAN IP в `StackConfig`. В Compose — один
  изолированный netns на контур (общий `network_mode: service:…` внутри него, стабильный владелец
  netns на время жизни группы), общий локальный volume resolver только для его sidecar. Не разносить
  loopback по разным контейнерным сетям. Утрата владельца netns — пересоздать группу, не данные.
  Не публиковать внутренние порты; защита и проверка соседнего процесса — 47a. Нет LAN mDNS,
  Consul, Sentry и зависимости от DHCP. Проверить SQLite-блокировки, старую запись после kill,
  перезапуск с новым PID и изоляцию имён. Не использовать сетевую ФС для SQLite.
- [ ] Сохранить [state.postgresql v1](../../init_files/dapr_components/statestore.yaml) с JSONB,
  `keyPrefix: name` и для акторов `actorStateStore: true`;
  [orderpubsub](../../init_files/dapr_components/orderpubsub.yaml)
  с durable, `deletedWhenUnused=false`, `maxLen=10000`, TTL 3600 с. Это сигнал, не журнал 47g.
  В одном `installation_id` на одном хосте по умолчанию **один** локальный PostgreSQL и RabbitMQ
  как инфраструктура хоста: разные БД, роли без чужих CONNECT/DDL и vhost с отдельными credentials
  на контур, явные лимиты, независимый запуск и владение вне lifecycle Site. На разных хостах
  и у независимых установок — свои процессы. Не объединять существующие кластеры при join.
  Общее падение/дисковая блокировка брокера или БД — отказ локальной инфраструктуры, не Site.
- [ ] Placement только в контуре с ONVIF-акторами; сохранить `CameraActorType.For(OWN_SERVER_ID)`,
  `ActorProxy` у `VmsOnvif`, HTTP у `VmsOnvifActors`. Не переносить actor proxy, тип или reminder
  в Site. Если включены акторы, протестировать их реальные требования к placement/state и запуск
  без внешнего scheduler на поставляемом runtime. В `VmsOnvifActors` — только акторы.
- [ ] В Kubernetes автономная группа на машине — локальные образы, конфигурация и секреты,
  локальный постоянный диск, собственный supervisor либо static pod с локальными файлами
  (не API-ссылками на Secret/PVC); альтернатива — автономный кластер с доступным control plane.
  Для обычного управляемого pod с PVC гарантировать работу при потере Site, но не пересоздание
  без control plane или перенос на хост без тома. Проверить именно заявленный режим.
- [ ] Не включать MediaMTX и доступ к его Control API в обязательные зависимости Node.
  Проверить запуск локального контура без процесса, без назначения и с недоступным внешним
  сервером. В последнем случае не ждать его DNS или сетевого ответа для готовности к записи.
  Здесь проверяется запуск служб, в 47d — файлы, в 47f — аналитика, в 47i — общий отказ.
- [ ] Порядок: ресурсы → БД/брокер и подготовка БД → placement при необходимости и sidecar →
  владельцы и миграции → локальный `VmsCfg` (47d) → парные службы, адаптеры и workers. Канал
  связи доступен и в `unprovisioned`, не ждёт первой камеры. Нет Keycloak, `shared.env`, `core.env`
  или сетевого логина в критическом пути. Ошибка обязательной настройки — отказ с именем параметра,
  временная недоступность — ограниченный повтор с причиной. Готовность проверять операцией.

## 2. Представительство, а не второй Dapr

- [ ] Начать с [VmsSingleton/Program.cs](../../dotnet/core/VmsSingleton/Program.cs) и его csproj.
  `SiteLink` и `NodeLink` далее — **модули**, не новые приложения. В каждом независимом контуре
  один `vmssingleton`: Site уже координирует узлы, Node с 47e исполняет локальные таймеры.
  Развести наборы DI до чтения env; на Node не создавать `MapGateway`, площадочный роутер и purge.
  У связи отдельные отмена, очереди, лимиты и обработка ошибок: недоступный peer не завершает host
  и не блокирует таймер. Нет БД транспорта: членство и сессия у `VmsCfg` через API (здесь фикстура, в 47d
  — запись тестовой связи),
  outbox — у авторов. Вызов из самого singleton — через тот же локальный интерфейс без вызова себя.
- [ ] Разделить локальный Dapr gRPC и межуровневый gRPC: отдельный loopback listener HTTP/2
  с mTLS за L4-пробросом установки без TLS-терминации (не путать с `ports:`
  Docker: простой DNAT не достигает loopback, нужен TCP-forwarder в том же netns), раздельные наборы
  маршрутов и авторизация
  **по входу**, не по присланному Host. Публиковать только защищённый вход связи. Внутренние API,
  reflection, произвольные адреса и прокси к sidecar снаружи недоступны. Bootstrap добавит 47h.
- [ ] Node открывает к Site управляющий duplex RPC (сессия 47). История и части снимка — отдельные
  ограниченные RPC к тому же входу с привязкой к сессии, не конкурируют с heartbeat за окно HTTP/2.
  Для адресных вызовов **в LAN магазина** нужен обратный доступ Site к одному защищённому входу
  Node, напрямую или по VPN. Проверить при подключении, адрес закрепить в членстве, не брать из
  запроса. Для совместного запуска — тот же путь. При одностороннем обрыве показывать доступные
  направления раздельно, не менять владельца. За WAN (47k) обратного доступа к Site не требовать.
- [ ] Путь в LAN: клиент Site → свой daprd → `vmssingleton` Site → gRPC/mTLS → `vmssingleton`
  Node → свой daprd → локальная пара. После join `server_id` адресуется в Dapr Site через этот
  app id, **не** как самостоятельный app id соседнего контура. Один типизированный маршрут на
  `(служба, метод)` с проверкой обеих сторон: область, назначение или исторический владелец,
  фильтр объектов в запросе **и ответе**, сессия, deadline, лимит. При detach снять маршрут,
  отменить активные вызовы и закрыть каналы. Состояние сокета не доказательство членства.
- [ ] Вынести создание `CallInvoker` из [ServerPairRegistry](../../dotnet/web/web_srv.Server/Grpc/ServerPairRegistry.cs).
  Оставить generated clients и protobuf сообщений. Для межконтурного метода использовать те же
  gRPC-описания и типизированные handlers на обоих концах (подключить server stubs для выбранных
  proto); локальный interceptor добавляет целевой ID в отдельное поле metadata. На Site разрешить
  ID через реестр, собрать новые metadata из разрешённых полей, на Node определить app id только
  из местной пары. Не передавать `dapr-app-id`, API tokens и bearer пользователя между контурами.
  Метод вне списка запрещён. Не делать произвольный tunnel, опрос подписок или свой мультиплексор
  RPC в одном duplex: HTTP/2 уже разделяет вызовы, поток данных, отмену и статусы. Единый Consul
  и Sentry магазина вместо этой границы лишили бы Node холодного старта и изоляции имён.

## 3. Проверка транспорта до переноса клиентов

- [ ] Зафиксировать версии в отчёте: Windows `versions.json` и .NET Dapr SDK сейчас 1.18.7,
  Compose — `latest` (записать digest и фактическую версию), не считать локальный daprd эквивалентом.
  По [документации Dapr 1.18](https://v1-18.docs.dapr.io/developing-applications/building-blocks/service-invocation/howto-invoke-services-grpc/#proxying-of-streaming-rpcs)
  на **каждом** потоковом Dapr-хопе обеспечить `dapr-stream: true` вместе с `dapr-app-id`;
  проверить metadata на проводе, не полагаться на `CreateInvocationInvoker` и не дублировать заголовки.
  Внешний gRPC не Dapr. Переносить оставшийся deadline, статус и разрешённые trailers; связать
  `ServerCallContext.CancellationToken`, отмену сессии и downstream call, ждать каждый `WriteAsync`,
  освобождать reader и слот в `finally`. Подписка после обрыва создаётся клиентом заново, не Dapr.
- [x] На фикстуре выполнить `GetFsActivity` и [ReadArchiveTs](../../proto/vms_fs.proto) через всю
  цепочку: первый chunk до окончания RPC, медленный читатель и параллельный heartbeat, побайтовое
  сравнение, отмена с обеих сторон, deadline, разрыв посередине, ошибка после первой порции.
  Нет буферизации файла, утечки слотов и скрытого повтора. Проверить подмену цели, повтор старой
  сессии и второй управляющий поток. Это критерий закрытия 47c. Если конкретная сборка
  прокси не передаёт поток или отмену, остановить переход и устранить несовместимость, а не
  подменять проверку unary-запросом.
- [ ] На Linux и Windows без Site после перезагрузки проверить invocation, межсервисное чтение
  state, доставку двум app id, локальный PTZ через тестового актора и повтор миграций. Истёкший
  внешний сертификат, остановка Site и две одинаковые пары не ломают контур. Снять трассу старта
  и измерить число процессов, RAM, CPU и диск относительно старого standalone при одинаковом наборе
  функций. Контроль состава: для co-hosted Site + двух Node не более одного локального кластера
  PostgreSQL и брокера на установку, ноль Consul/Sentry, отдельные resolver и только необходимые
  placement. Не включать workers и ROI при отсутствии назначения и соответствующего профиля. Это ещё не запись.

## Прогресс реализации (2026-12-29)

Ветка `autonomous-nodes/47c-node-local-infrastructure` в `ta_vms` (от `master`) и `ta_install`
(от `main`). Пункты раздела 2 (SiteLink/NodeLink, отдельный mTLS-вход, исходящая сессия,
типизированный прокси до Node) и сквозная фикстура раздела 3 ещё не сделаны; выполнено ниже.

Сделано и проверено:

- **CI `ta_install`** — сначала починена краснота на Windows-раннере: рендеримые YAML/JSON
  переводятся в LF на любой ОС, golden-фикстуры сравниваются после нормализации переводов строк,
  пути в слотах строятся с разделителем платформы; статический тест утечки секретов пропускает
  материализованный `keycloak-realm.json` (он секретный по замыслу 47b); исправлена коллизия
  имени `$root` с типизированным параметром `[string] $Root` в `Stop-TaVms.ps1` (PowerShell
  приводил PathInfo к строке, и legacy-деинсталляция падала с 1603). `TaVmsHost.Tests` 149/149
  на Linux; проверено на Windows-раннере ветки: job `installer` (Test TaVmsHost, Install,
  Smoke test, Uninstall) прошёл полностью; job'ы core/upgrade ещё шли на момент записи.
- **Один изолированный netns на контур в Compose** — `ComposeRenderer` рендерит стабильный
  сервис `netns-<slot>` (`alpine:latest`, `networks: [contour, infra]`), а все приложения,
  sidecar'ы, placement, Keycloak и MediaMTX контура работают через
  `network_mode: "service:netns-<slot>"`. Только владелец netns публикует наружу порты web,
  Keycloak и MediaMTX на `127.0.0.1`; внутренние порты не публикуются. Dapr internal gRPC и
  placement слушают только `127.0.0.1`. SQLite-resolver смонтирован только в sidecar'ы своего
  слота (`instances/<slot>/dapr:/dapr-state:rw`), `config.yaml` и `nameresolution.db` общие для
  sidecar'ов контура и не разделяются между слотами. Внутри контура убраны ссылки на
  `keycloak-<slot>`/`placement-<slot>`/`mediamtx-<slot>` как DNS-имена, Keycloak слушает
  плановый порт в netns; `KEYCLOAK_URL=http://127.0.0.1:<port>`. Проверено: `TaVmsHost.Tests`
  149/149 (включая структурный тест netns и удалённого placement у Site), живой
  `installation-compose-test.sh` — два контура, Keycloak, MediaMTX, изоляция второго UID,
  освобождение слота без остановки инфраструктуры, удаление контейнера-владельца netns и
  пересоздание группы (`up -d --force-recreate`) без потери данных. Для живого прогона локальный
  `treealarm/postgres:latest` не содержал pgvector, поэтому тест запускался с временным тегом на
  локальный `ta_vms-postgres:latest`, после прогона тег восстановлен.
- **Placement только для ONVIF-акторов** — `vmssingleton` и `vmsptztrackingsingleton` больше не
  запрашивают placement в `ServiceCatalog` и `windows/config/services.json`; Site-контур
  placement не получает, Node — получает из-за `vmsonvif`/`vmsonvif-actors`. Golden-фикстуры
  планов и рендеров обновлены. Живой `installation-actor-callback-test.sh` (реальные `daprd` и
  placement, без внешнего scheduler) прошёл; реальный процесс `VmsOnvifActors` не поднимался.
- **Подготовка БД на нативном Linux** — `SystemdRenderer` рендерит per-slot oneshot
  `tavms-<slot>-db-prepare.service`, запускающий тот же `scripts/prepare-databases.sh` с env-файлом
  `instances/<slot>/config/db-prepare.env` из полного набора `POSTGRES_<NAME>_*` манифеста
  (свой role/password на каждую БД, без общего fallback); приложения и Keycloak требуют эту
  unit. В `prepare-databases.sh` добавлены `TAVMS_DATABASE_STRICT=1` (полный блок обязателен) и
  `TAVMS_DATABASE_SKIP_COMPONENT_CHECK=1` (компоненты слота имеют свои credentials). Проверено:
  `installation-systemd-test.sh` (golden, `systemd-analyze verify`, `nft -c`, второй UID),
  `bash -n`. Живой запуск systemd под root не выполнялся (как и в 47a).
- **`dapr-stream: true` на потоковых Dapr-хопах (раздел 3, частично)** — добавлен
  `VmsLog.DaprInvocation.CreateInvoker`/`DaprStreamCallInvoker`: оборачивает
  `DaprClient.CreateInvocationInvoker` и добавляет ровно один `dapr-stream: true` к client-,
  server- и двунаправленным потоковым вызовам, сохраняя прочие metadata и не добавляя
  `dapr-app-id` (его добавляет SDK-интерцептор). Все production-точки создания invoker'ов
  переведены на него. Проверено: `DaprInvocationTests` (метаданные и отсутствие дублей),
  `web_srv.Tests` 152/152, `VmsSingleton.Tests` 57/57, сборка `dotnet/ta_vms.sln` 0 ошибок.
  Зафиксированные версии: Windows `windows/versions.json` (daprd/placement/sentry) и .NET Dapr
  SDK — 1.18.7; Compose использует `daprio/daprd:latest`, который на этой машине даёт версию
  1.18.12 (digest `sha256:af48a870dbcdf59948b9583cd0c2d8da3461dd63317eb82a7f1b7fd8e9235d5f`);
  локальный `~/.dapr/bin/daprd` — 1.18.3; это разные сборки, не считать их эквивалентными.
- **Документация** — `docs/architecture/distributed.md` (в ta_vms) и
  `tools/TaVms.Install/README.md` (в ta_install) описывают netns контура, db-prepare и
  требование `dapr-stream`.

Проблемы и невыполненное:

- Раздел 2 целиком: модули `SiteLink`/`NodeLink` в `VmsSingleton`, разведение DI до чтения env
  (Node без `MapGateway`/роутера/purge), отдельный от локального Dapr loopback HTTP/2-listener с
  mTLS за L4-пробросом, исходящий duplex-канал/сессия, обратный вход в LAN и адрес в членстве,
  типизированные handlers с разрешёнными metadata и проверками (область/назначение/фильтр
  запроса и ответа/сессия/deadline/лимит), detach, `Node`-профиль `vmssingleton` в каталоге
  услуг и плане. Сейчас `VmsSingleton` по-прежнему один Site/standalone-набор DI.
- Раздел 3: live-проверка metadata на проводе через реальный `daprd` и фикстура
  `GetFsActivity`/`ReadArchiveTs` через всю цепочку (первый chunk до конца RPC, медленный
  читатель, отмена с обеих сторон, deadline, обрыв, ошибка после порции, подмена цели, старая
  сессия, второй поток) не выполнялись; проверки перезапуска Linux/Windows без Site, истёкшего
  сертификата, одинаковых пар, трасса старта и сравнение ресурсов со старым standalone — не
  выполнялись.

### Раздел 2 — SiteLink/NodeLink и mTLS-транспорт (2026-12-29)

Сделано и проверено:

- **Найден и исправлен рекурсивный вызов `DaprInvocation.CreateInvoker`** — предыдущий коммит
  вызывал сам себя вместо `DaprClient.CreateInvocationInvoker`, что давало stack overflow на первом
  реальном вызове. Добавлен регрессионный тест `Create_invoker_builds_the_dapr_wrapper_once`.
- **Общий слой вызова** — `VmsLog.LinkInvocation` (`x-vms-target-app-id`, `x-vms-target-server-id`,
  `x-vms-link-session`, `CreateForwardedInvoker`, сборка metadata по allowlist) и
  `DaprServiceInvokerFactory` (кэш одного `CallInvoker` на app id, перенаправление заданных
  `VMS_LINK_REMOTE_APP_IDS` через `VMS_LINK_FORWARD_APP_ID` с целевым ID в отдельном поле).
  `ServerPairRegistry` больше не создаёт и не кэширует `CallInvoker` сам — получает фабрику из DI.
  Проверено: `web_srv.Tests` 159/159, включая метаданные unary/streaming, отсутствие
  `dapr-app-id`/`dapr-stream`/токенов/bearer в межконтурной metadata, дубли и половинчатую
  конфигурацию forwarding.
- **Протокол и модули `SiteLink`/`NodeLink`** — `proto/vms_link.proto` (`LinkControl.OpenSession`,
  hello/welcome/heartbeat, версия `[1,1]`, authority/member/membership/link id, capabilities,
  applied generation/hash, cursors), `LinkOptions` (полный набор `VMS_LINK_*` обязателен; частичная
  настройка отказывает с именем переменной; forwarding-переменные не включают link в
  `VmsSingleton`), `FileLinkMembership` (тестовая JSON-фикстура, без БД транспорта), `LinkSession`
  (lease вызова, отмена/закрытие сессии, освобождение каналов), `SiteLinkControlService` и
  `NodeLinkSessionWorker` (исходящий duplex-поток, heartbeat, jittered backoff 1–60 с, сессия с
  монотонным номером в рамках членства, замена соединения отменяет старый поток и активные
  вызовы). `SiteLinkService`/`NodeLinkService` + typed gRPC handlers на `vms_fs.proto`
  (`GrpcServices=Both`): allowlist `GetFsActivity`/`ReadArchiveTs`, фильтр camera/clip/limit в
  запросе и ответе, deadline/таймаут вызова, отмена, лимит байт архива, ожидание каждого
  `WriteAsync`, освобождение reader/lease в `finally`, перенос статуса и разрешённых trailers;
  Site пересобирает metadata с нуля и не передаёт `dapr-app-id`, `dapr-stream`, API-токены и
  bearer, Node берёт локальный app id только из собственной пары `MEDIA_SERVER_PAIRS` и вызывает
  локальный Dapr с чистой metadata. `ISiteLinkFsClient` — локальный интерфейс для кода внутри
  `VmsSingleton` без вызова собственного Dapr app id; обратная доступность фиксируется в
  `SiteLinkState` отдельно от активной управляющей сессии.
- **Раздельные входы и DI по роли** — `VmsSingleton` читает `TAVMS_ROLE` до регистрации
  Site-модулей: `node` не создаёт `MapGateway`, площадочный роутер, расписания, backup и purge,
  не читает `DAPR_CFG_APP_ID`/`DAPR_MAP_APP_ID`/`DAPR_STATE_STORE_NAME`; связной контур
  поднимает отдельный loopback HTTP/2-listener с mTLS (`Kestrel` server cert + обязательный
  клиентский сертификат), локальный Dapr-listener и link-listener имеют разные наборы путей,
  выбираемые по порту входа (не по `Host`), app-token проверяется только на локальном входе,
  reflection/произвольные прокси не зарегистрированы. Сертификат peer'а проверяется по цепочке
  собственного CA, сроку, SHA-256 отпечатку и CN из членства; состояние сокета не считается
  доказательством членства.
- **Проверки транспорта** — `VmsSingleton.Tests` 70/70, из них 13 новых с реальными Kestrel
  Site/Node-хостами, сгенерированными CA/сертификатами и подменённой локальной парой: handshake и
  `incompatible` при несовместимой версии, отказ чужого/просроченного сертификата и неверного
  отпечатка, `GetFsActivity` через Site gateway с фильтром ответа, отсутствием Dapr/пользовательских
  учётных данных на Node и отказом по limit/scope/inactive membership/неизвестной цели,
  `ReadArchiveTs` с первым chunk до завершения RPC, побайтовым сравнением, отменой с доставкой до
  локальной пары, deadline, ошибкой после первой порции с сохранением статуса и только
  разрешённого trailer, разделением маршрутов входов и `Unimplemented` вне allowlist, заменой
  второго управляющего потока (отмена активного вызова, отказ старой сессии), локальным
  интерфейсом `ISiteLinkFsClient` и раздельной фиксацией отказа обратного направления при живой
  управляющей сессии. `dotnet build dotnet/ta_vms.sln` — 0 ошибок.

Проблемы и невыполненное по разделу 2:

- Связной вход ещё не разворачивается `../ta_install`: планировщик/рендереры не выделяют
  `VMS_LINK_PORT`, не кладут сертификаты/фикстуру членства и не поднимают L4 TCP-forwarder в том же
  netns (обычный `ports:` DNAT до loopback не доходит). По умолчанию link выключен, поэтому
  существующий запуск не ломается; bootstrap/сертификаты делает 47h. Команды и конфигурация для
  живого запуска ещё не оформлены.
- Проверки используют хосты Kestrel и подменённый локальный invoker, а не реальный `daprd` и
  процесс `VmsFs`: metadata на проводе, полная цепочка через Dapr, медленный читатель и сравнение
  ресурсов остаются разделом 3.
- В allowlist только `GetFsActivity`/`ReadArchiveTs`: внутренние вызовы singleton'а к узлам
  (`NodeActions.RetainEvent`, `VmsOnvif` relay, `AnalyticsDeviceHistoryOwner` purge) пока идут
  прежним `DaprInvocation.CreateInvoker`; для них нужны отдельные typed handlers/маршруты.
- `FileLinkMembership` — временная фикстура: счётчики сессий в памяти не переживают рестарт Site,
  API членства/сессий `VmsCfg` и продуктовый detach не реализованы (47d/47h). Detach сейчас
  выражается снятием `active` в фикстуре (новые вызовы отклоняются) и заменой/закрытием сессии
  (активные вызовы отменяются).
- Раздел 1: legacy-путь (`node.env`, `distributed.sh`, `node-db-init`, ограничение
  `POSTGRES_FS_*` в `Infrastructure.DatabaseNames/ResolveServer`) сознательно не менялся до 47i;
  manifest-слоты уже используют список БД из плана. Явные лимиты PostgreSQL/RabbitMQ не
  добавлялись. Живые проверки SQLite-блокировок, старой записи после kill, перезапуска с новым
  PID в Compose-контуре не оформлялись отдельным тестом (проверены структура resolver-тома,
  общий netns и пересоздание группы после потери владельца). Автономный режим Kubernetes не
  реализован; MediaMTX при недоступном внешнем сервере вживую не проверялся; готовность/повтор
  ошибок обязательной настройки в порядке запуска частично уже есть в Supervisor/provisioner, но
  отдельной проверки «готовности операцией» и «канала в unprovisioned» нет.

### Раздел 3 — живой прогон через реальные daprd и проводка ta_install (2026-12-29)

Сделано и проверено:

- **Живая фикстура через реальные `daprd`** — `VmsSingleton.Tests/LinkDaprLiveTests` (+ поддержка
  `LinkDaprLiveTestSupport.cs`) поднимает два контура настоящими процессами `VmsSingleton` в ролях
  site/node, четырьмя `daprd` (SQLite name resolver, отдельные API/app-токены, in-memory
  state/pubsub), L4 TCP-прокси перед обоими link-входами (сырой TCP, без TLS-терминации) и
  VmsFs-фикстуру за Node-сайдкаром: Site-клиент → Site daprd → Site vmssingleton → mTLS → Node
  vmssingleton → Node daprd → локальная пара (`vmsfs-east`). 12 сценариев: фильтр scope и
  отсутствие пользовательских/сайтовых секретов и Dapr-заголовков на Node-приложении; первый chunk
  до окончания RPC; медленный читатель с подтверждённой обратной связью (фикстура не успевает
  записать все 12 MiB) при живых heartbeat (>12 интервалов, сессия не истекает); побайтовое
  сравнение; отмена клиентом с доставкой до локальной пары и освобождением слота; deadline с
  передачей уменьшенного срока и отменой downstream; отмена сервером после порции; ошибка после
  порции с сохранением статуса/detail и только разрешённого trailer; обрыв обратного TCP-плеча
  посередине потока с отменой downstream и восстановлением следующего вызова; обрыв управляющего
  плеча и переподключение новым сеансом; второй управляющий поток (отмена активного вызова,
  закрытие старой сессии, отказ стойкого `x-vms-link-session` с `Aborted`, отказ без сессии);
  подмена цели/поддельные server/session заголовки (пересобираются по membership), обход через
  прямой app id в Site Dapr (отказ, фикстура не вызвана), неактивное членство. Отдельный
  `LiveMetadataWorld` (caller-сайдкар + inspector-приложение за своим сайдкаром) фиксирует
  metadata на проводе: `DaprInvocation`/`LinkInvocation`/`DaprServiceInvokerFactory` дают ровно один
  `dapr-stream=true` (дубль от вызывающего удаляется), один `x-vms-target-app-id`, `dapr-callee-app-id`
  = forward app id, `dapr-caller-app-id` = app id вызывающего сайдкара, `dapr-app-id` до приложения
  не доходит; голый `DaprClient.CreateInvocationInvoker` на потоковом вызове `dapr-stream` не
  добавляет; unary — без `dapr-stream`. Тесты помечены `DaprFact` и пропускаются, если `daprd`
  недоступен (проверено: 12 skipped).
- **Прогон на версиях**: локальный `~/.dapr/bin/daprd` 1.18.3 и бинарник Compose-образа
  `daprio/daprd:latest` 1.18.12 (digest
  `sha256:af48a870dbcdf59948b9583cd0c2d8da3461dd63317eb82a7f1b7fd8e9235d5f`, извлечён из образа):
  по 12/12 в нескольких прогонах подряд. `.NET Dapr SDK` 1.18.7 и Windows `versions.json` 1.18.7
  вживую на Windows не запускались. Наблюдения по проводу: Dapr 1.18.3/1.18.12 доставляет
  `dapr-stream=true` приложению и сам выставляет `dapr-caller/callee-app-id`; голый SDK без
  `dapr-stream` на этих сборках серверный поток всё же пропускает, но заголовок на проводе не
  ставит; повторённые значения gRPC-metadata Dapr склеивает через запятую (поэтому дубль
  `x-vms-target-app-id` приходит одним значением и отклоняется как неизвестная цель; отказ по
  настоящим дублям проверен in-process тестом). Статус, detail и разрешённые trailers после
  частичного потока доходят через оба сайдкара и mTLS-мост. Параллельная миграция SQLite-resolver
  при одновременном старте сайдкаров падает `SQLITE_BUSY` даже с `busyTimeout` — в фикстуре
  сайдкары каждого контура стартуют поочерёдно.
- **Провода 47c в `ta_install`**: `Node`-профиль каталога услуг и плана получил `vmssingleton`
  (один singleton на контур, на Node он несёт `NodeLink`/локальные таймеры 47e). Планировщик
  резервирует `vmssingleton.link` (loopback mTLS-listener) и `vmssingleton.link-forward`
  (публикуемый L4-вход) каждому site/node-экземпляру. Добавлен тестовый флаг
  `ta-install render --platform compose --link-fixture <dir>`: `link-fixture.json` описывает CA,
  membership и identity/cert/key по `role/localName`; `--apply` копирует их в
  `instances/<slot>/secrets/link/` (каталог 0700, файлы 0600), Compose получает `VMS_LINK_*`,
  read-only mount `/run/secrets/link`, `link-forward-<slot>` (`alpine/socat:latest`) в том же
  netns, публикующий `0.0.0.0:<link-forward>:<link-forward>` и пробрасывающий сырой TCP на
  `127.0.0.1:<vmssingleton.link>` без TLS-терминации. Без фикстуры link остаётся выключенным;
  systemd/kubernetes/windows renderer'ы отклоняют фикстуру. Golden-фикстуры планов и рендеров
  обновлены. Проверено: `TaVmsHost.Tests` 151/151 (включая новые тесты рендера/материализации
  link-фикстуры), `installation-plan-test.sh`, `installation-systemd-test.sh`,
  `installation-windows-test.sh`, `instances-render-test.sh`; новый живой
  `installation-link-compose-test.sh` поднимает отрендеренные netns и forwarder, гоняет сырые
  байты (включая префикс TLS record) через опубликованный порт в echo-слушатель на loopback
  внутри netns, подтверждает неизменность байт и недоступность loopback-listener'а с хоста.
  `installation-isolation-test.sh` на этой машине по-прежнему упирается в отсутствие pgvector в
  локальном `treealarm/postgres:latest` (как отмечено выше).
- **Документация**: `docs/architecture/distributed.md` (SiteLink/NodeLink, роли node/site
  `vmssingleton`, link-фикстура Compose и forwarder, живые тесты), `tools/TaVms.Install/README.md`
  (флаг `--link-fixture`, формат дескриптора, порты, поведение по платформам).
- **Проверки**: `VmsSingleton.Tests` 82/82 (70 прежних + 12 живых), `web_srv.Tests` 159/159,
  `dotnet build` VmsSingleton/VmsSingleton.Tests; живые тесты стабильны в серии прогонов на обеих
  версиях `daprd`.

Проблемы и невыполненное:

- Раздел 3 (вне критерия закрытия): проверки на Linux и Windows без Site после перезагрузки
  (invocation, чтение state, доставка двум app id, локальный PTZ через тестового актора, повтор
  миграций), истёкший внешний сертификат/остановка Site/две одинаковые пары на живом контуре
  сверх in-process-тестов, трасса старта и сравнение числа процессов/RAM/CPU/диска со старым
  standalone, контроль состава co-hosted Site + 2 Node — не выполнялись.
- Живая фикстура использует VmsFs-фикстуру за реальным Node-сайдкаром, а не отдельный процесс
  настоящего `VmsFs` (ему нужны БД и VmsCfg); локальная пара адресуется реальным app id через
  SQLite-resolver и токены. Проводка `--link-fixture` реализована только для Compose; сертификаты
  и membership в 47c — внешняя тестовая фикстура, продуктовый bootstrap/detach и API членства
  остаются на 47d/47h (счётчики сессий `FileLinkMembership` в памяти).
- Остальные typed-маршруты и перевод внутренних клиентов singleton'а (`NodeActions.RetainEvent`,
  ONVIF relay, `AnalyticsDeviceHistoryOwner` purge) не добавлялись: по контракту 47 «доставка и
  перевод клиентов — 47g», в 47c в allowlist остаётся `GetFsActivity`/`ReadArchiveTs` (плюс
  внутренний lookup `GetRecordingByUid` для `ReadArchiveTs`, см. ниже); локальный
  интерфейс `ISiteLinkFsClient` для вызовов внутри singleton'а уже есть.

### Исправления 47abc-01, C1–C2 (2026-12-29)

Ветка `autonomous-nodes/47abc-01-link-scope`, `ta_vms` `5bd647d1`.

- **Scope пересечён по осям.** `FsFileEvent` фильтруется по камере **и** клипу на обеих границах;
  сырой ответ `GetFsActivity` больше фактического лимита запроса отклоняется (`ResourceExhausted`);
  GUID сравниваются в канонической форме.
- **Владелец записи доказывается до первого байта.** В allowlist связи добавлен типизированный
  `GetRecordingByUid` (только для внутреннего вызова из `ReadArchiveTs`, на локальном
  Dapr-listener Site не открыт). Site проверяет цель, UID и `Recording.camera_id` через lookup на
  Node; Node независимо проверяет локальный индекс FS до чтения. Отсутствие записи/владельца —
  отказ; проверка и чтение идут по одному member/session/invoker; исторический владелец берётся
  из индекса записи, не из текущих назначений.
- **Цель привязана к виду службы.** Разрешение — ровно один активный маршрут по паре
  `(service kind из LinkRoute, target app id)`; отсутствие, неоднозначность, чужой вид и
  несовпадение с локальной парой отклоняются до вызова FS. Node требует запись вида в членстве и
  сверяет её со своим `MEDIA_SERVER_PAIRS` (старт и каждый запрос). `ISiteLinkFsClient` проходит
  тот же путь.
- Проверено: `VmsSingleton.Tests` 106/106, `Link` 49/49 (34 in-process + 15 живых через `daprd`
  1.18.3 и 1.18.12, 0 пропущено); полный `dotnet build dotnet/ta_vms.sln` — 0 ошибок. Детали и
  матрица тестов — в [47abc 01](archive/47abc-review-and-remediation.md#итоги-01).

### Исправления 47abc-02, C3–C6 (2026-12-29)

Ветка `autonomous-nodes/47abc-02-link-session`, `ta_vms` `7eb6a2b2`.

- **Сессии и очерёдность (C3).** Номера сравниваются в пределах эпохи членства; максимум
  сохраняется после Remove/Clear, retired-эпохи отклоняются, старый handshake/welcome не отменяет
  новую сессию; победитель один закрывает предшественника.
- **Допуск и время жизни (C4).** Граница по сертификатам обеих сторон и цепочке, UTC плюс
  монотонный остаток через `TimeProvider`; истечение, откат часов, `active=false`, смена привязки
  и ошибка членства закрывают сессию, отменяют вызовы и освобождают каналы; смена фикстуры идёт
  через один проверенный снимок с ревизией.
- **Бюджет вызовов (C5).** Ограниченный допуск на участника и хоп (8 одновременных вызовов
  данных, управляющий поток отдельно), общий связанный токен клиента/сессии/дедлайна на всех
  этапах и на каждой записи, освобождение слота в `finally`, различение отмены/дедлайна/лимита.
- **Готовность направлений и протокола (C6).** Возможности в hello/welcome и отдельное состояние
  `incompatible`; ограниченная типизированная проба обратного направления после welcome без
  блокировки duplex; транспорт и статусы приложения различаются (`NotFound`/отмена не красят сеть
  в offline); таймаут handshake с начала hello; контроль трёх пропусков отдельно от цикла записи;
  jitter в 1–60 с; неактивное членство не запускает обмен и не останавливает локальные службы;
  диагностика обоих направлений без секретов. Подробности и тесты — в
  [47abc 02](archive/47abc-review-and-remediation.md#итоги-02).
- Проверено: `VmsSingleton.Tests` 126/126; `Link` 69/69 (54 in-process + 15 живых через `daprd`
  1.18.3 и 1.18.12); полный `dotnet build dotnet/ta_vms.sln` — 0 ошибок. Открытым остаётся
  перенос максимума/транзакции выдачи в API владельца и проверка рестарта в 47d, а также
  Compose/Windows стенд и реальный `VmsFs` в 47i.

**Прогресс 47abc 08 (2026-12-30).** Ветка `autonomous-nodes/47abc-08-acceptance` (`ta_vms`
`b608dc79`, `../ta_install` `f0aa4c4`, `6d40b4c`); подробности — в
[итогах 08](archive/47abc-review-and-remediation.md#итоги-08).

- Локальный Site-контур без MediaMTX и без Site поднят на настоящем systemd (все сервисы,
  Dapr sidecars, PostgreSQL/RabbitMQ, nftables) и в minikube; холодный старт из пустой БД
  исправлен (`maintenance_state` проверяется без parse-error).
- В Kubernetes подтверждён управляемый pod-режим с API Secret/PVC (не автономный холодный
  старт); NetworkPolicy учитывает target-порты Dapr; RabbitMQ-администратор задаётся Secret-
  конфигом; образы не тянутся при наличии локальных.
- **Осталось по §7:** холодный старт после перезагрузки/Windows, реальный VmsOnvifActors/PTZ без
  scheduler, недоступный внешний MediaMTX, лимиты БД/брокера и метрики против legacy; оба RPC
  одним прогоном через отрендеренный Compose со штатным членством, SQLITE_BUSY/kill/PID.

**Прогресс 47abc 08-followup (2026-12-30).** Ветка
`autonomous-nodes/47abc-08-acceptance-followup` (`../ta_install` `f95e95a`, `2af0878`, `a8a9395`,
`3a68a5e`, `704445b`, `1899c61`, `b6c9a2d`; `ta_vms` — коммитом документации); подробности — в
[итогах 08-followup](archive/47abc-review-and-remediation.md#итоги-08-followup).

- **Локальная инфраструктура.** Явные лимиты PostgreSQL 200/роль 40 и RabbitMQ 40/100 +
  watermark/disk лимиты; distribution-listener закреплён в плановом порту (живой systemd:
  21771 вместо случайного порта 41769); упорядоченный старт SQLite-resolver на systemd и проверка
  одновременного старта/остановки sidecar, смены PID, потери владельца netns на Compose.
- **Живой systemd-VM:** холодный старт после перезагрузки (все три target и инфраструктура
  active, 0 failed, web 200, миграции повторяются, resolver-БД и `site_id` сохранены); локальные
  invocation/state/pub-sub между двумя app id; реальный `VmsOnvifActors` PTZ через placement без
  scheduler (несколько типов движения и stop, OnvifSim pose изменился); Node без процесса
  MediaMTX и с недоступным внешним `media_mtx_server` стартует за ~3.5 с без DNS/сетевых
  ожиданий (Dapr healthz 204); сняты процессы/PSS/CPU/диск Site+2Node против legacy (см.
  ограничение о неравных функциях legacy dev-стека).
- **Связь через отрендеренный Compose.** Исправлена маршрутизация FS-вызовов Site `web-vms`
  (`VMS_LINK_FORWARD_APP_ID`/`VMS_LINK_REMOTE_APP_IDS`). Новый
  `installation-link-rpcs-compose-test.sh` с минимальной фикстурой FS прогнал оба RPC через
  отрендеренные контуры со штатными токенами и тестовым членством: фильтр scope в
  `GetFsActivity`, побайтовый `ReadArchiveTs`, отказ `NotFound`/0 байт для чужого клипа,
  проверка app-token на фикстуре.
- **Linux-добор 08-followup:** на systemd-VM аудит двух установок одним прогоном подтвердил
  отдельные resolver/placement, порты и Dapr state/token/топик у двух установок; копия старого
  дерева `node.env`/`site.env` с томом `ta_fs` сверена dry-run импортом (файлы и том не
  изменены, блоки БД сохранены), исправлены импорт именованного Node и допуск сохранённых
  legacy-портов в dry-run плане. Подробности — в
  [Linux-доборе](archive/47abc-review-and-remediation.md#итоги-08-followup--linux-добор). Ветки влиты и
  запушены 2026-12-30, 47abc в архиве.
- **Отложено оператором (2026-12-30):** Windows cold start/процессы и Windows-runtime для связи
  вживую — не проверены и не засчитаны.
- **Остаётся:** автономный Kubernetes-режим не реализован (подтверждён только управляемый
  pod-режим); строго равные по функциям метрики legacy не получены (ограничение).
