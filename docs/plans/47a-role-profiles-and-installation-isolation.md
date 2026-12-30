# 47a — Ролевые профили и изоляция установок

[Контракт 47](47-autonomous-nodes.md) · **Зависимости:** нет. Результат — один установщик с
описанием экземпляров и проверяемой изоляцией. Не реализовывать здесь членство, автономную
запись или глобальный Core. Состав магазина уточняет [47b](47b-site-standalone-store.md).

## Откуда начать

В `../ta_install` сопоставить `scripts/distributed.sh` (`write_machine_env`, `ensure_node_env`,
`write_components`), `docker-compose.distributed.yml` (`network_mode: host` и фиксированные порты),
`windows/config/services.json`, `TaVmsHost/{Role,StackConfig,Manifest,SiteEnv,ControlPipe}.cs`
и регистрацию служб в инсталляторе. Сейчас `TaVmsHost.control` и SCM-имя фиксированы;
второй `.env` или `COMPOSE_PROJECT_NAME` сам по себе ничего этого не изолирует. Сверить с
[NodePackage.Pair](../../dotnet/core/VmsCfg/Grpc/NodePackage.cs) и
[cfg_client](../../video_srv/grpc_layer/cfg_client.cpp): `APP_ID` — также `server_id` видеоузла.

## Прогресс реализации (2026-12-28)

Ветка `autonomous-nodes/47a-installation-isolation` в `ta_vms`, `ta_install` и
`multitenant_admin`. Часть 1 и 2 реализованы как фундамент; часть 3 добавлена рендерерами и
слотовым режимом установщиков (Linux Compose/systemd и Windows), но сквозная приёмка на Windows и
полноценный запуск systemd под выделенными пользователями (нужен root) ещё не выполнены.
Существующий рабочий standalone не переключён на новый путь (до 47i).

Сделано и проверено:

- общий проект `../ta_install/tools/TaVms.Install` (JSON-манифест v1 со строгим разбором,
  `installation_id`/slug, экземпляры и пары, слоты `ta<N>`, детерминированная раскладка портов
  TCP/UDP, путей, БД, vhost, секретов и env без значений секретов, dry-run `plan`, явный
  `import-legacy` старого standalone/core как Site + Node без запуска как Core);
- реестр хоста с межпроцессной блокировкой, атомарной записью, резервированием имён/портов/путей
  и журналом операций; `apply` через staging, атомарную замену активного манифеста и
  `recover`, откатывающий только собственную незавершённую бронь; повторный `apply` сохраняет
  секреты, пароли и манифест байт-в-байт;
- материализация каталогов/ACL (0700/0600 на Linux), секретов, per-service env (только своя БД и
  свои токены), компонентов Dapr (`statestore`, `orderpubsub`) и конфигурации sqlite resolver;
  провижининг PostgreSQL (роли без CREATEDB/CREATEROLE/SUPERUSER, свои БД, запрет PUBLIC) и
  RabbitMQ (свой vhost и пользователь на контур);
- Dapr API/app-токены: middleware `DaprAppToken` в `VmsLog` (обязателен при заданном
  `APP_API_TOKEN`, no-op в старом dev/legacy) и проверка на gRPC/HTTP-входах сервисов; C++
  helper `shared/cpp/dapr_auth.h` для `video_srv` и `roitrc` (метаданные `dapr-api-token` в
  исходящих вызовах и проверка на входящих);
- `Instances.cs`, `scripts/instances.sh`, `scripts/dev-instances.py` бронируют блоки через общий
  реестр (`ta-install reserve-instance-ports`); `dev_stack.py`/`dev-instances.py` поддерживают
  PID-каталог по слоту (`TAVMS_DEV_SLOT`);
- добавлены платформенные рендереры `ta-install render --platform compose|systemd|kubernetes|windows`
  (детерминированные golden-фикстуры standalone/named-nodes): Compose — отдельный проект, сеть,
  bind-тома и env на слот плюс отдельный проект PostgreSQL/RabbitMQ установки; systemd — юниты на
  процесс и слот под отдельными системными пользователями, guarded import realm Keycloak,
  nftables-правило на loopback-порты по UID; Kubernetes — namespace, Secrets, PVC, Service,
  Deployments с Dapr-аннотациями, NetworkPolicy default-deny и структурная валидация без
  кластера; Windows — `instance.json` с именами служб/pipe/каталогов/портов и отдельными
  параметрами Erlang/PostgreSQL/RabbitMQ установки; материализация admin-секретов и компонентов;
  ключи портов приложений и shareable-настройки в per-service env; `placement.healthz/metrics`
  в плане;
- Windows `TaVmsHost` получил слотовый режим (`--root/--installation/--slot`): порты/пути/служба/
  pipe из манифеста, per-service env и токены, отдельные PostgreSQL/RabbitMQ установки по
  `names`, проверка БД владельцами, guarded import realm Keycloak, WFP-изоляция loopback-портов
  по service SID с отказом второму набору без подтверждённой изоляции; установщик Windows
  (`TaVmsSlots.ps1`, `Install/Stop/Uninstall-TaVms.ps1`, `Package.wxs`, `Bundle.wxs`,
  `BAFunctions`, `Build-Stage.ps1`) получил слотовый режим со staging/переключением версии и
  откатом, по-слотовыми SCM/pipe/каталогами/registry/firewall-группой, отдельными службами
  PostgreSQL/RabbitMQ и запретом удаления общего пакета при живых слотах; `Package.wxs` больше не
  использует общий `MajorUpgrade` и не снимает слоты в слотовом режиме;
- `K8sService` в `multitenant_admin`: идемпотентный суффикс `-<ns>` для app id, namespace не
  ставится cluster-scoped `Namespace`, пустой namespace отклоняется;
- исправления независимого ревью (ta_install): безусловные контейнерные пути и полный набор
  `TAVMS_*`/`ROI_ALLOWED_ROOTS` (только roitrc), `DAPR_STATE_STORE_NAME` и `DAPR_*_APP_ID*` в
  общих env-настройках, `OWN_SERVER_ID` узловым сервисам, `MEDIA_SERVER_PAIRS` site-плану, БД
  `analytics` в Node-плане, `VMS_EXPORT_BASE_PATH` для vms, два раздельных Dapr-секрета токенов
  (`api-token`/`app-token`, ключ `token`) в Kubernetes, корректные отступы NetworkPolicy,
  egress к `dapr-system` и строгая проверка ключей документов, `KC_DB`/heap Keycloak, каталог
  data Keycloak для systemd, firewall слота закрывает только app-порт web-vms; Windows-установщик
  защищает ACL admin-секреты инфраструктуры, выдаёт чтение конфигурации службам PG/RabbitMQ,
  переключает firewall/registry только после успешного старта службы, откатывает WFP при
  неудачной первой установке, добавляет ONVIF discovery вместо широкого LocalSubnet-правила,
  обновляет `RemoveExistingProducts` для слотового обновления и запрещает удаление общего пакета
  при живых слотах (удаление одного слота — `Uninstall-TaVms.ps1 -Slot ... -RemoveSlotOnly`);
- проверки: `TaVmsHost.Tests` 141/141; `installation-plan-test.sh`, `instances-render-test.sh`,
  `installation-isolation-test.sh`, `installation-dapr-isolation-test.sh`,
  `installation-systemd-test.sh` (golden, `systemd-analyze verify`, `nft -c`, проба вторым UID);
  `installation-compose-test.sh` (живые два комплекта на Compose: отдельные PostgreSQL/RabbitMQ
  установки, provisioning, два изолированных Keycloak с разными realm/hostname, два изолированных
  MediaMTX, отключение MediaMTX, остановка слота не трогает инфраструктуру и соседа, проба вторым
  UID); `installation-node-slots-dapr-test.sh` (три Node-слота одной установки с реальными
  PostgreSQL/RabbitMQ и daprd: state/topic/tokens/остановка одного слота);
  `installation-windows-test.sh` (структура WiX/скриптов/рендерера, без Windows-хоста);
  `VmsCfg.Tests`; `scripts/tests/cpp-dapr-auth-live-test.sh` (реальные `video_srv/grpc_layer`
  state/pub-sub/invocation и `roitrc` publisher через настоящий daprd, gRPC callbacks с/без app
  token); `scripts/tests/installation-actor-callback-test.sh` (actor host HTTP callback с
  daprd+placement); сборка `video_srv` и `roitrc`.

Осталось до закрытия 47a:

- живые проверки на Windows-боксах (слотовый MSI/Burn, `TaVmsHost` slots, WFP, отдельные
  PostgreSQL/RabbitMQ, update/repair/rollback/uninstall одного слота, вторая учётная запись ОС):
  оператор ответил «Нет, пропустить» — проверено только статически/рендером на Linux
  (`installation-windows-test.sh`, `TaVmsHost.Tests`), реальная сборка WiX и запуск на Windows
  остаются невыполненными;
- живой запуск systemd-юнитов под выделенными пользователями: оператор выбрал вариант с
  предоставлением root/sudo, но доступ (пароль/способ) не передан, `sudo -n` недоступен;
  проверены рендер, `systemd-analyze verify`, `nft -c` и файловая граница без root;
- сквозной legacy-smoke существующего standalone (компиляция/тесты legacy не изменены, живой
  интерактивный запуск не выполнялся);
- перенос существующих установок и переключение поставки — только в 47i; пункты приёмки ниже не
  отмечены, кроме golden-тестов.

## 1. Манифест и детерминированный dry run

Первый проверяемый результат — только разбор манифеста, выделение имён и dry run. Сначала
сравнить вывод для старого standalone с нынешним запуском, затем добавить два экземпляра,
затем подключать платформы. Манифест v1 — JSON UTF-8, версия и ID установки, массив экземпляров
и их ссылок на ресурсы/секреты; неизвестная версия и дубли ключей — отказ. Проверять один
эталонный JSON и одинаковые ошибки в `TaVmsHost.Tests` (`DistributedTests`, `InfrastructureTests`,
`SupervisorTests`, `InstancesTests`) и Linux CLI. До 47c использовать для отрицательных проб
изолированные контуры фикстуры, не зависеть от реализации модулей связи.
Не переносить службы или данные при первом чтении старого конфига. Обычная установка —
предвыбранный standalone, имя и ресурсы автоматически, один экран подтверждения пары. Мастер
внешнего join, HA и кластерные параметры для этого не нужны.

- [x] Зафиксировать один формат входа и одинаковые эталонные примеры для рендереров Linux и
  Windows. В защищённом каталоге установки хранить версию формата, `installation_id`, перечень
  экземпляров (профиль, локальное имя, `server_id` и пары для Node), выделенные ресурсы и ссылки
  на секреты. `standalone` разворачивать в две записи `site` и `node`; `core` — отдельный профиль,
  до 47j запуск отклонять. Старый `core` распознавать **только** при явном импорте старой
  раскладки как Site + Node, никогда не запускать как центр сети по совпадению строки.
- [x] Slug от 2 до 20 знаков, `^[a-z][a-z0-9-]{0,18}[a-z0-9]$`. Ручной ввод проверять как есть.
  Пустой — короткий hostname в нижнем регистре, группы недопустимых символов заменить на `-`,
  обрезать края, при отсутствии начальной буквы добавить `pc-`, освободить место под `-N`,
  первый свободный номер с 1. Резервировать под межпроцессной блокировкой реестра хоста вместе
  с каталогом и портами; на другом хосте той же установки импортировать её манифест явно.
  Имя машины больше не участвует. Переезд/restore сохраняет slug, клон — новая установка без
  доверий. В [34](34-remote-alarm-archive-byos.md) проверять право на префикс при подключении
  хранилища: резервировать у администратора бакета, при занятом/неподтверждённом префиксе
  запретить запись до выбора отдельного base/bucket. Не менять локальный slug ради бакета.
  Работа с бакетом — в 34, не критерий 47a.
- [x] Ключ экземпляра на хосте — `(installation_id, role, local_name)`; `local_name` — такой же
  slug, уникальный в роли. Для внешних имён использовать сохранённый короткий слот `ta<N>` из
  реестра хоста, без неоднозначной конкатенации/усечения. Пример: `pc-1/site/main → ta1`,
  `pc-1/node/east → ta2`, `pc-2/node/east → ta3`. Слот — только размещение, не ID в протоколе.
  Сохранить исходные имена и порты основного экземпляра при импорте. В новых локальных контурах
  допустимы одинаковые app id и `ta_fs` в **разных** resolver/кластерах. Внутри общего пространства
  — имена со слотом, включая БД при общем PostgreSQL. Имена БД и каталогов не пересчитывать
  при смене слота на новом хосте: при коллизии остановить restore до выбора изолированного размещения.
  Стандартные пары `vms`/`vmsfs` для первого,
  `vms-east`/`vmsfs-east` для именованного Node и остальные по `Pair`; `OWN_SERVER_ID` согласован
  с `APP_ID` видео. Проверить длины, допустимые символы и уникальность всей развёрнутой пары.

**Рубеж:** сравнить одинаковый вход и реальные итоговые имена, env без секретов, mounts, порты
и диагностику на обеих ОС. `NodePackage.Pair` возвращает пять ID (включая logger и analytics),
не ROI; отдельные `roi_id`, workers и динамические app id интеграций тоже включить в проверку.
Не строить app id из `installation_id`. Один и тот же slug независимых хостов не склеивает их.

## 2. Граница доступа на хосте

- [ ] Выделить для каждого экземпляра отдельные корни данных, секретов, экспорта и логов,
  пользователей ОС/ACL, credentials БД и брокера, Dapr components, trust, resolver, при необходимости placement,
  очереди и state. Устанавливаемый MediaMTX получает собственные аккаунты. Для Site и Core — свои Keycloak, realm,
  клиент, issuer, ключи web и origin (разные hostname, не только порты для cookies). На общем
  хосте loopback не граница безопасности: изолировать сеть либо ограничить доступ по процессу/
  учётной записи, включить проверку токенов app↔sidecar и защитить прямые локальные RPC и
  служебные каналы. Проверить обе стороны Dapr API token/app token и запретить прямой доступ
  соседнего процесса к порту приложения, не полагаться на один токен sidecar.
  Проверить токены на реальных C++ клиентах (`video_srv/grpc_layer` — invocation, pub/sub и
  state; `roitrc`, worker) и callbacks HTTP/gRPC, включая actor host. Сейчас `AddMetadata` с
  `dapr-app-id` — маршрутизация, не аутентификация. Там, где runtime не проверяет app token,
  обязательна изоляция самого входа, включая internal gRPC. Не выдавать приложениям весь env,
  `/data` и `/dist`; проверить наборы mounts/ACL, спецсимволы URI/YAML и регенерацию компонентов
  при ротации. `FsDatabaseConnection` — пример строгого выбора: сверить блок БД от init до
  фактического подключения каждого владельца и sidecar, не передавать им права создателя БД. На Windows
  использовать отдельные service SID и правила фильтрации локальных соединений по субъекту;
  если изоляцию не удалось применить, отказать в запуске второго комплекта. Администратор ОС
  остаётся доверенным. Разные установки не доверяют CA друг друга. Не использовать LAN mDNS.
  Проверить `../multitenant_admin/mt_admin/KuberAdmin/K8sService.cs`: при шаблонизации не
  добавлять повторно суффикс app id, держать каталог, ключи и права внутри tenant. Реестр
  членства туда не переносить.
- [ ] В манифесте явно указать, разворачивать ли локальный MediaMTX. Переиспользовать
  `TAVMS_MEDIAMTX`, `--no-mediamtx` и выбор в установщике. По умолчанию в новом standalone —
  один экземпляр возле Node; дополнительный Node не требует ещё одного. В Windows, нативном
  Linux и Compose при отключении не резервировать его порты, не запускать процесс и не ждать
  его readiness. Не менять внешний сервер при repair, обновлении или удалении слота. Это выбор
  состава установки, **не** назначение камер (47d). Проверить оба варианта в dry run и smoke.
- [ ] Составить таблицу фактических привязок TCP/UDP: app, Dapr API/internal/metrics, инфраструктура,
  RTSP/WHEP/ICE, интеграции и служебные порты RabbitMQ/Erlang. Первую свободную раскладку
  выбирать из разрешённых портов вне динамических/исключённых диапазонов ОС; сохранять целиком.
  Проверять занятость, wildcard, уже зарезервированные выключенными экземплярами порты, пересечение
  путей, права записи, свободное место под заданные резервы, доступность обязательных бинарников
  и оборудования. Второй BACnet на том же UDP bind отвергать до изменения процессов. Нехватка
  ресурсов — диагностика с владельцем конфликта, без запуска неполного состава.
  Учесть UDP MediaMTX 8000/8001 и ICE 8189 по `init_files/config/mediamtx.yml`, а не только TCP
  из services.json. `Instances.cs`, `scripts/instances.sh` и `dev-instances.py` бронируют свои
  блоки через тот же реестр, а не независимую нумерацию от 5200. В `scripts/dev_stack.py` развести
  PID и завершение процессов по слоту. Рубеж: отрицательные пробы со второй учётной записи.

## 3. Установка и обслуживание

- [ ] Linux: отдельные compose project, сети, volumes и сгенерированный env на слот, не глобальный
  host networking с теми же портами. Общий локальный комплект БД и брокера по 47 — отдельный
  ресурс установки на хосте с учётом потребителей; один слот не может его остановить или обновить.
  Для Linux без Docker шаблон systemd по слоту запускает из того же описания локальные
  бинарники и sidecar под выделенными пользователями; не требовать compose для рендера,
  проверки или перезапуска. Для Linux с Docker управлять compose project по слоту. Windows:
  развести SCM, pipe, каталог установки/обновления и удаления, PostgreSQL, RabbitMQ (включая nodename,
  cookie, каталог данных и порты распределения Erlang), firewall и адреса всех процессов. Проверить
  общие `LocalService`/`LocalSystem`, cookie и фактический SID дочерних процессов.
- [ ] Windows: один машинный MSI/Burn для инструмента управления; данные, версии исполняемых
  файлов и службы — по слотам. В `windows/installer/{Package/Package.wxs,Bundle.wxs}` и
  `windows/scripts/{Install,Uninstall}-TaVms.ps1` отвязать слот от общего MajorUpgrade, HKLM,
  массовой остановки по пути и удаления группы firewall. Repair не сбрасывает реестр. Обновлять
  слот через staging и переключение версии; удалить общий пакет только после последнего слота.
  Kubernetes: те же входные параметры для namespace, Secrets, PVC, Service и NetworkPolicy,
  генерация без кластера; профиль автономного запуска уточняет 47c. Роль выбирать
  явно в установщике/CLI; до записи показать итоговый состав без секретов.
- [ ] Создание БД — только `POSTGRES_*_DB` и штатные механизмы. Повторный apply читает сохранённые
  значения, не меняет пароли. Запись через staging и атомарную замену манифеста; журнал резерваций
  позволяет после падения завершить либо снять только собственную незавершённую бронь. При
  uninstall не освобождать имена сохранённых данных без явного решения. Не удалять чужие процессы.

## Приёмка

- [x] Golden-тесты двух рендереров, конфликт ручного имени, два одновременных автоимени, длинный и
  не-ASCII hostname, переименование, повторная установка, восстановление и падение при выделении.
  (Golden-тесты всех четырёх рендереров: `PlatformRenderTests` и `tests/fixtures/render`; остальные
  сценарии — `InstallationManifestTests`/`InstallationApplyTests`.)
- [ ] Запустить на одном хосте два независимых комплекта и три слота Node одной установки на уровне
  готовых компонентов (фикстуры sidecar с локальным resolver, без связи Node ↔ Site).
  В каждом записать одинаковый тестовый ключ и отправить одинаковый топик;
  проверить отсутствие чужих ответов, чтения, вызовов и discovery, включая прямой доступ с соседней
  учётной записи. Остановка, repair, rollback, обновление и удаление одного не прерывают другой. Повторить рендер и
  smoke на Windows, нативном Linux и в Compose, проверить разнос по хостам и валидацию Kubernetes-манифеста.
- [ ] Существующий основной запуск и его runtime-имена не изменены. Регистрация и полноценный
  многомашинный сценарий — только [47h](47h-store-merge-join-and-detach.md) и 47i.

## Прогресс 47abc 03a (2026-12-29)

Ветки `autonomous-nodes/47abc-03a-slot-ownership` в `ta_vms` (`62d82300`) и `../ta_install`
(`27a0e6b`); подробности и прогоны — в
[47abc 03a](archive/47abc-review-and-remediation.md#итоги-03a), пункты A1 и A3–A5.

- **A1.** `TAVMS_DEV_SLOT` проверяется, входит в ключ владения портами, путь `ports.json`, PID-
  каталог и проверку принадлежности процессов (`dev_stack.py` включая `dapr run`, `dev-instances.py`
  включая `stop`/`down`); общий реестр или явный изолированный режим, без молчаливого fallback.
- **A3–A5.** Реестр/`recover`: операция привязана к каноническому root и удерживает operation lock
  до конца; живой `apply` не откатывается, `Aborted` не принимается за `Preparing`, commit
  перепроверяет владельца/root/состояние. `render` без активного манифеста — dry run, `--apply`
  создаёт через `Apply` или пишет по однозначному активному манифесту под блокировкой, проверяя
  владельца путей. Сохранённый манифест проверяется по объявлению и размещению (InstanceKey,
  запрет Core, политика портов ОС и реальный bind своих/чужих процессов); фиксированный UDP BACnet
  резервируется в реестре, блоки интеграций учитывают UDP-исключения.
- **Осталось из A5 п.2:** проверка свободного места, исполняемых файлов и оборудования в
  предварительную проверку — в манифесте нет модели требований; оставлено для 03b и живой
  приёмки. Docker/Windows живые стенды не прогонялись; детали — в [47abc 03a](archive/47abc-review-and-remediation.md#итоги-03a).

**Прогресс 47abc 03b (2026-12-29).** Ветки `autonomous-nodes/47abc-03b-linux-runtime`:
`../ta_install` (`ca332f2`), `../video_a` (`7434441`), `ta_vms` (`ae740f8f`);
подробности и прогоны — в
[47abc 03b](archive/47abc-review-and-remediation.md#итоги-03b), пункты A2, A6, A7.

- **A2.** Необязательные `roitrc`/`analytics-worker` включаются задачами узла `tasks`
  (`analytics`, `roi`) — фикстура до 47f; пустой узел не получает процессы, sidecar, юниты,
  порты, токены и цели в env/паре. Включённые берут из одного плана суффиксные app id, порты
  (включая RTSP worker), loopback bind/advertise и путь моделей; worker проверяет
  `APP_API_TOKEN` на callback и слушает loopback; задачи поддерживаются на compose/systemd и
  отклоняются на Windows/Kubernetes до побочных действий.
- **A6.** Параметры `--base-env` сохраняются в owner-only снимке
  `installations/<id>/base.env`, повторный `apply`/`render` без флага (включая `apply
  --provision`) сохраняет те же наборы ключей и значений; контракт обязательных параметров
  каждого процесса проверяется до записи env/рендера.
- **A7.** Проверено рендером, `systemd-analyze`, `nft -c`, юнит-тестами и исполнением
  сгенерированного bootstrap-скрипта брокера: минимальный execute-only ACL-проход по цепочке
  родительских каталогов, установленные копии init-скриптов `/etc/treealarm/`, загрузка
  подготовленных admin-секретов RabbitMQ в runtime-конфиг. **Не выполнено:** живой запуск
  systemd-юнитов под целевыми пользователями с provisioning, перезапуском и проверкой доступа
  ко своим БД/vhost (нужен root; `sudo -n` недоступен) — пункт остаётся открытым; проверка
  доступа задачи копирования по R4 относится к 07a.

**Дополнение 2026-12-29 (A5 п.2, `../ta_install` `f90ac8b`).** Предварительная проверка
дополнена объявляемыми в манифесте `requirements` (`freeDiskBytes`, `executables`, `hardware`) и
командой `ta-install preflight` / флагом `render --check-host`: права записи корня, свободное
место, бинарники (`PATH`/пути и весь systemd-префикс установки либо `docker` для compose),
оборудование (`dri`/`vaapi`/`qsv`, `nvidia`/`nvenc`, `gpu`, `media-foundation`, пути устройств).
Проверки объявленных требований работают в `plan`/`apply`/`render` до побочных действий;
подробности и прогоны — в [47abc 03b](archive/47abc-review-and-remediation.md#итоги-03b).


**Прогресс 47abc 03c (2026-12-29).** Ветки `autonomous-nodes/47abc-03c-windows-slots`:
`../ta_install` (`767b079`), `ta_vms` (документация — этим коммитом); подробности и прогоны —
в [47abc 03c](archive/47abc-review-and-remediation.md#итоги-03c), пункты A8–A10.

- **A8.** Первая установка Windows: резолв активного манифеста и путей до `render`, чтение
  `instance.json`/`infrastructure.json` после; `robocopy` отдельными аргументами с проверкой
  кодов возврата; staging во временный каталог с backup/rollback и повтором; README обновлён.
- **A9.** Слот-проверка RabbitMQ использует `plan.Broker["vhost"]`; ожидание инфраструктуры
  ограничено и диагностично; `TaVmsHost ready` проверяет реальную операцию слота и готовность
  supervisor, установщик ждёт её до переключения firewall/registry; неверный vhost откатывает
  только свой слот.
- **A10.** Общий C# guard и команды `ta-install slot verify|stop|uninstall|package-check|
  legacy-check` сверяют пару с активным манифестом, instance и `registry.json` до первого
  действия; удаление общего MSI блокируется всеми зарегистрированными слотами и службами хоста;
  legacy stop не трогает деревья процессов слот-сервисов; инфраструктура установки работает из
  `<root>/installations/<id>/infrastructure/bin`, отдельно от обновления MSI; `TaVmsStop`
  пропускается в slot-режиме. **Не выполнено:** живой Windows-стенд (MSI/Burn, SCM/WFP,
  обновление/rollback двух установок на одноразовой VM) — проверено статически и C#-тестами с
  подменёнными SCM/файловыми действиями.


**Прогресс 47abc 03d (2026-12-29).** Ветки `autonomous-nodes/47abc-03d-kubernetes`:
`../ta_install` (`fd9fb8b`), `ta_vms` (документация — этим коммитом); подробности и прогоны — в
[47abc 03d](archive/47abc-review-and-remediation.md#итоги-03d), пункт A11.

- **A11.** Deployment Keycloak монтирует realm из Secret `keycloak-realm` (`secret.secretName`,
  ключ `realm.json`) вместо ConfigMap; рендер проверяет весь граф ресурсов Kubernetes — тип,
  namespace, имя и ключ ссылок Secret/ConfigMap, PVC, томов и `subPath`, аннотаций Dapr, Service,
  DNS-ссылок и селекторов NetworkPolicy. Golden-фикстуры и README рендерера обновлены; добавлены
  `KubernetesRenderTests` и `installation-kubernetes-test.sh` (импорт realm и вход в Keycloak из
  отрендеренных Secret в изолированной Docker-сети). **Не выполнено:** старт в настоящем
  Kubernetes-кластере/чистом namespace (в окружении нет кластера и CLI) — проверка рендера,
  графа и контейнерного импорта realm пройдена, A11 остаётся открытым до прогона на кластере.

**Прогресс 47abc 08 (2026-12-30).** Ветка `autonomous-nodes/47abc-08-acceptance` (`ta_vms`
`b608dc79`, `../ta_install` `3800425`, `5dd1246`, `6d40b4c`, `e8ca341`); подробности и прогоны —
в [итогах 08](archive/47abc-review-and-remediation.md#итоги-08).

- **A7 закрыт живым systemd:** чистая установка Site на Ubuntu 24.04 VM под QEMU/KVM, реальные
  system-пользователи, PostgreSQL/RabbitMQ под своими юнитами, provisioning, перезапуск,
  собственные БД/vhost и отказ соседнему пользователю; исправлены повторный apply, сбрасывавший
  ACL mask/владельцев, и падение VmsCfg на пустой БД.
- **Kubernetes и Compose:** отрендеренные манифесты реально запущены в minikube + Calico (исправлены
  `imagePullPolicy`, пустые Secret-значения, NetworkPolicy Dapr и конфиг администратора RabbitMQ);
  Compose-стенд двух установок и трёх Node-слотов с изоляцией, остановкой слота и вторым UID
  проходит целиком.
- **Осталось по §7:** Windows MSI/Burn/SCM/WFP/SID вживую, реальные процессы/порты/монтирования на
  всех парах в одном прогоне и удаление/rollback слота Windows с сохранением данных.

**Прогресс 47abc 08-followup (2026-12-30).** Ветка
`autonomous-nodes/47abc-08-acceptance-followup` (`../ta_install` `f95e95a`, `2af0878`, `a8a9395`,
`794a69d`, `3a68a5e`, `c17a97f`, `7f60163`, `b6c9a2d`; `ta_vms` — коммитом документации);
подробности и живые прогоны — в
[итогах 08-followup](archive/47abc-review-and-remediation.md#итоги-08-followup).

- **Лимиты и порты инфраструктуры.** PostgreSQL `max_connections=200`, роли с
  `CONNECTION LIMIT 40` и без повышения прав; RabbitMQ user-limits 40/100,
  `vm_memory_high_watermark.relative=0.4`, `disk_free_limit.absolute=1GB`; distribution-listener
  RabbitMQ закреплён в плановом `erlang-distribution` порту (`distribution.listener.port_range.*`,
  `interface=127.0.0.1`) во всех рендерах — на живом systemd брокер перестал занимать случайный
  порт 41769 и слушает плановый 21771; EPMD установки — на плановом 21772.
- **Обслуживание слота на Linux.** `ta-install slot stop|uninstall --platform compose|systemd`
  проверяет активный манифест, реестр, резервации и наличие рендерного входа до первого действия;
  удаление Compose — `docker compose -p … -f … down --remove-orphans` (флаги до подкоманды),
  systemd — stop/disable цели и firewall-юнита, удаление только своих установленных unit/wants и
  backup-команды, `daemon-reload`. Данные, секреты, манифест, БД, vhost и резервации сохраняются,
  инфраструктура не останавливается; живой systemd- и Compose-прогоны подтвердили сохранность
  соседа и данных.
- **Runtime-аудит и отказы.** На systemd-VM один манифест сверен с фактическими портами (123/131
  привязаны, 8 ожидаемо не привязаны с причинами), процессами/пользователями, БД/ролями, vhost/
  правами/лимитами, владельцами каталогов — 14/14 проверок. Живые отказы до изменений: занятый
  wildcard TCP и UDP MediaMTX, исключённый порт, BACnet UDP 47809, место/бинарник/оборудование.
  Повторены `apply`, repair без смены PID соседа, прерванный `apply`→`recover`→повтор.
- **Legacy.** `LegacyImporter` сохраняет узловой `ta_fs`/`POSTGRES_FS_*` блок и файл секрета
  (node.env/site.env); граница legacy и полный список владельцев слота зафиксированы в
  `docs/architecture/distributed.md`; рабочая схема до 47i не менялась. **Linux-добор
  08-followup:** на копии реального старого дерева (`node.env` и `site.env` с настоящими
  PostgreSQL-томами `ta_fs`/`ta_cfg`) импорт не изменил файлы, сохранил блоки БД и том, старые
  маркеры читаются; исправлены потеря узловых приложений именованного Node и отказ dry-run плана
  на старом Linux-порту 50051 (см. итоги Linux-добра). **Отложено оператором (2026-12-30):**
  Windows вживую (MSI/Burn/SCM/WFP/SID, upgrade/rollback/uninstall, холодный старт) — не
  проверено и не засчитано.
- **Linux-добор 08-followup.** Две установки (`pc-1`: Site+2 Node, `pc-2`: Site) сверены одним
  прогоном на systemd-VM — 41 проверка пройдена (порты, пользователи, unit-владельцы, БД/роли/
  лимиты, RabbitMQ vhost/права/лимиты, resolver/placement, владельцы каталогов, перекрёстные
  отказы доступа, изоляция Dapr state/token/топика); см.
  [Linux-добор](archive/47abc-review-and-remediation.md#итоги-08-followup--linux-добор). Ветки влиты и
  запушены 2026-12-30 (`ta_vms` `35af210f`, `../ta_install` `433e265`); 47abc в архиве.
