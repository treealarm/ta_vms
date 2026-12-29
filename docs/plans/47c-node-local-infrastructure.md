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
- [ ] На фикстуре выполнить `GetFsActivity` и [ReadArchiveTs](../../proto/vms_fs.proto) через всю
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
