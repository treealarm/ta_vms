# 39 — Windows: службы ядра стартуют раньше сети

**Начат 2026-12-21. Закрыт 2026-12-21.** Ветки `windows-boot-race`: здесь (план и его отметки) и в `../ta_install`
(код установщика и документация). Задача из
[`future_plans/18-windows-service-boot-race.md`](../future_plans/18-windows-service-boot-race.md)
(файл удалён при открытии плана).

## Что происходит

Найдено 2026-11-09 на стенде 192.168.1.82 (Windows 10, Wi-Fi) при включении машины:
`TaVms.RabbitMQ` не поднялся — в его логе

```
Failed to start Ranch listener {acceptor,{192,168,1,82},5672} ... for reason eaddrnotavail
(can't assign requested address)
```

Wi-Fi-адаптер ещё не получил адрес по DHCP, а `rabbitmq.conf` ядра слушает AMQP на адресе
машины (`192.168.1.82`), не только на loopback. Служба с типом Automatic запустилась раньше
адреса, RabbitMQ не смог забиндиться, служба завершилась и осталась остановленной: действий
восстановления у неё нет. `TaVmsHost` при этом ждёт RabbitMQ без ограничения времени, поэтому
стек стоит до ручного `Start-Service TaVms.RabbitMQ`.

## Что установлено 2026-12-21 на 192.168.1.100 (ядро, Ethernet, адрес по DHCP)

Стенд: `leet`, Windows 10, `TAVMS_ROLE=core`, `DAPR_HOST_IP=192.168.1.100`, установка v0.1.7
(октябрь 2026), `TaVms.Postgres`, `TaVms.RabbitMQ`, `TaVmsHost` запущены.

- **RabbitMQ при отсутствии адреса.** `listeners.tcp.2` временно указывал на неприсвоенный
  `192.168.1.250:5672`. `TaVms.RabbitMQ` перешёл в Running, затем через ~15 с — в Stopped:
  erlsrv перезапустил Erlang несколько раз, в логе 14 ошибок `eaddrnotavail`, в системном
  журнале 7031/7023 «terminated unexpectedly». Без recovery-действий служба так и осталась
  Stopped — воспроизведение бага из плана 18.
- **С recovery-действиями SCM.** После
  `sc failure TaVms.RabbitMQ reset= 86400 actions= restart/5000/restart/15000/restart/30000` и
  `sc failureflag TaVms.RabbitMQ 1` события 7031/7023 повторялись, SCM перезапускал службу по
  расписанию (последнее действие повторяется). Когда адрес снова появлялся (конфиг возвращался
  на `192.168.1.100`), очередной перезапуск поднимал RabbitMQ; `TaVmsHost` (он всё это время
  был Running и ждал RabbitMQ) продолжал старт стека и web отвечал. Ручного вмешательства не
  требуется.
- **PostgreSQL на ядре — та же гонка, только тихая.** В `tavms.conf` ядра
  `listen_addresses = 'localhost, 192.168.1.100'`. Проверено на временном экземпляре PostgreSQL
  (тот же `listen_addresses`, адрес `192.0.2.250` отсутствует): сервер стартует, пишет
  `WARNING: could not create listen socket for "192.0.2.250"` и слушает только loopback;
  появившийся позже адрес он не подхватывает. Служба при этом Running, поэтому recovery-действия
  SCM не сработают: на ядре узлы не смогут подключиться к PostgreSQL до ручного перезапуска
  службы. На standalone/node адрес не нужен — там только loopback.
- **Остальные процессы не страдают.** `TaVmsHost` запускает Consul, Sentry, MediaMTX, Keycloak,
  daprd и приложения только после того, как ответил RabbitMQ, то есть когда адрес уже есть.
  На узле адрес нужен Consul и другим дочерним процессам, но `SupervisedProcess` перезапускает
  упавшие процессы с растущей паузой до 30 с, и они поднимаются вместе с адресом.
- **Проверка изменённого скрипта на том же ядре.** `Install-TaVms.ps1` разбирается парсером
  PowerShell 5.1 без ошибок; `sc qfailure TaVms.RabbitMQ` и `TaVmsHost` показывают
  5/10/30 с и `failureflag`; `listen_addresses = '*'` даёт PostgreSQL слушать `0.0.0.0` и `::`
  по порту 5434 (LAN открыт), RabbitMQ — loopback и адрес машины. После перезагрузки машины
  (SSH снова доступен через 80 с, загрузка Windows 15:57:28) все три службы Running,
  `All 28 processes started` в 15:58:58, web отвечает 200 по LAN.
- **Найдено при этой проверке:** `Install-Postgres` перезапускал изменённый PostgreSQL через
  `Restart-Service` без `-Force`, а на работающем ядре `TaVmsHost` зависит от этой службы —
  `Restart-Service` падал с «has dependent services». Теперь перед перезапуском PostgreSQL
  `TaVmsHost` останавливается, а в конце установки его снова запускает `Install-HostService`.

## Решения

1. **RabbitMQ перезапускается системой.** В `Install-TaVms.ps1` появляется общий помощник
   `Set-RestartOnFailure` (те же `sc.exe failure`/`failureflag`, что уже стоят у `TaVmsHost`:
   `restart/5000/restart/10000/restart/30000`, reset 86400, failureflag 1); его получают
   `TaVmsHost` (как и раньше, при создании службы) и `TaVms.RabbitMQ` (каждый установ, потому
   что служба RabbitMQ перерегистрируется на каждом установе). Задержка 5–10–30 с, затем
   последнее действие повторяется: адрес DHCP появляется через секунды или десятки секунд, а
   пока он не появился, RabbitMQ всё равно не поднимется. `TaVmsHost` уже ждёт RabbitMQ
   бесконечно, поэтому больше ничего менять не нужно.
2. **PostgreSQL на ядре слушает все интерфейсы** (`listen_addresses = '*'`): так его TCP-сокет
   существует независимо от того, присвоен ли адрес машине, а трафик и без того ограничен
   правилом брандмауэра `LocalSubnet` и `pg_hba.conf` (`samenet` + `scram-sha-256`). На
   standalone и node — по-прежнему `'localhost'`. Если конфигурация изменилась на работающей
   установке, скрипт останавливает `TaVmsHost` перед `Restart-Service TaVms.Postgres` (иначе
   SCM отказывает: от PostgreSQL зависит `TaVmsHost`).
3. **Документация.** `windows/README.md` — почему у RabbitMQ есть восстановление и почему
   PostgreSQL ядра слушает все интерфейсы; `windows/FINDINGS.md` — запись о проверке
   2026-12-21.

## Задачи

- [x] Воспроизвести остановку RabbitMQ при отсутствующем адресе и проверить восстановление
      через SCM на 192.168.1.100 (2026-12-21, см. выше).
- [x] Проверить поведение PostgreSQL с отсутствующим адресом в `listen_addresses`.
- [x] `../ta_install`: `Set-RestartOnFailure` в `Install-TaVms.ps1`, recovery для RabbitMQ,
      `listen_addresses = '*'` на ядре, остановка `TaVmsHost` перед перезапуском PostgreSQL.
- [x] `../ta_install`: `windows/README.md`, `windows/FINDINGS.md`.
- [x] Проверить на 192.168.1.100 изменённый скрипт: `sc qfailure` и `listen_addresses = '*'` на
      рабочей установке; перезагрузка машины — стек поднимается сам.
- [x] Закрыть план: архив, `docs/plans/README.md`, `docs/README.md`.
