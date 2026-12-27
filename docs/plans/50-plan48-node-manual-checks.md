# 50 — Ручные проверки узла с локальной БД: Linux и Windows

**Подготовлен 2026-12-25.** Вынесено из закрытого плана
[48](archive/48-autonomous-node-local-fs-db.md): код и автоматические проверки выполнены и
влиты в `master`, но критерии 4–6 плана 48 требуют прогона на реальных узлах. Пока они не
пройдены, узел с локальной БД `ta_fs` считается проверенным только на стенде и на локальном
процессе `VmsFs`.

## Что уже проверено (планом 48)

- Юнит- и PostgreSQL-тесты `VmsFs.Tests`, `VmsCfg.Tests`, `web_srv.Tests` (веер
  `FsFanOutMerge`, пагинация `RetentionEventsPager`), `TaVmsHost.Tests`.
- Автоматический стенд [tests/distributed/plan48_e2e.py](../../tests/distributed/plan48_e2e.py)
  (`ALL CHECKS PASSED`): core PostgreSQL, два узловых PostgreSQL с `ta_fs`, два `VmsFs` (A —
  локальный процесс, B — Docker), два `video_srv`, OnvifSim; запись клипов только в свою БД и
  свой корень архива, адресные запросы `web_srv`, общий список активности, составной курсор
  `retention-events`, продолжение записи при остановленном core PostgreSQL.
- Проверка A1/A2 на локальном процессе `VmsFs` с узловым PostgreSQL без Core (Linux, не через
  установку и не на Windows): старт, миграции, `GetRecordings`, `IngestClip`, `RetainEvent`,
  `GetFsActivity`, перезапуск при остановленном core PostgreSQL.

## Что проверить вручную

### 1. Linux-узел: `distributed.sh join` и `up` (критерий 5 плана 48)

На реальном Linux-узле (отдельная машина или VM, не dev-стенд) с чекаутами `ta_vms` и
`../ta_install`:

- [ ] `docker compose ... config` с окружением узла (`distributed.env`, куда дописан `node.env`)
      даёт правильные порт и переменные `node-postgres`, `node-db-init`, `node-vmsfs`;
      `node-postgres` слушает только `127.0.0.1`, данные — в каталоге узла.
- [ ] `distributed.sh join` генерирует узловой блок `POSTGRES_FS_*` в `node.env` (пароль,
      `POSTGRES_FS_HOST=127.0.0.1`, `POSTGRES_FS_PORT=5432`, `POSTGRES_FS_USER=postgres`,
      `POSTGRES_FS_DB=ta_fs`) и дописывает `node.env` в `distributed.env` при `role=node`;
      `VMS_FS_POSTGRES_DSN` не записывается.
- [ ] `distributed.sh up`: поднимаются `node-postgres` и `node-db-init`, на пустой БД
      применяются `0000_init.sql` и `0001_retain_event_deliveries.sql`; повторный `up`
      идемпотентен; `node-vmsfs` работает с `ta_fs` на локальном PostgreSQL.
- [ ] Запись клипа через `IngestClip` и `RetainEvent` видны в локальной БД узла и отсутствуют
      в `ta_fs` ядра; общий `ta_fs` ядра не пополняется строками узла.
- [ ] Два узла не видят и не удаляют строки друг друга (каждый — своя БД и свой корень
      архива); `StorageSpaceCleaner`/`ClipCleaner` чистят локальные клипы, включая клипы
      камеры, уже переехавшей на другой узел.
- [ ] При остановленном core PostgreSQL локальный PostgreSQL узла не ждёт core-инфраструктуру
      и `node-vmsfs` стартует (проверка A на установленном Linux-узле); запись `IngestClip`
      проходит, `RetainEvent` пишет в локальную БД, ошибки `VmsCfg`/Dapr в логе — ожидаемые.
- [ ] Узел без любой из переменных `POSTGRES_FS_HOST/PORT/USER/PASSWORD/DB` не стартует и
      называет переменную; общий `POSTGRES_DSN` не используется как fallback.

### 2. Windows-узел: установка `Role=node` и перезагрузка (критерий 6 плана 48)

На тестовой Windows-машине:

- [ ] Установка `Role=node` ставит локальный PostgreSQL (служба `TaVms.Postgres`, только
      loopback, свободный порт начиная с 5432), служба `TaVmsHost` зависит от
      `TaVms.Postgres`; `TaVmsHost` ждёт локальный PostgreSQL и создаёт `ta_fs` по узловому
      блоку `POSTGRES_FS_*`; базы ядра на узле не создаются и не проверяются.
- [ ] `vmsfs-<node>` стартует и пишет в локальную БД; миграции с нуля применяются.
- [ ] Перезагрузка машины сохраняет локальную БД и работу узла в этой части: `vmsfs-<node>`
      поднимается и продолжает писать в свою БД.
- [ ] При остановленном Core локальный PostgreSQL не ожидает core-инфраструктуру и
      `vmsfs` стартует (проверка A на Windows); в логе — повторные попытки Dapr/`VmsCfg`,
      но не ошибка подключения к БД ядра.
- [ ] `site.env`/`core.env` узла не содержат `POSTGRES_FS_DB` ядра, установщик не записывает
      `VMS_FS_POSTGRES_DSN`; в логе старта есть хост/имя БД, но нет пароля и DSN.

## Когда проверки пройдены

Отметить пункты здесь с датой и результатом (машина, коммит, что не сошлось и где), затем
перенести файл в [`archive/`](archive/) и дописать его в закрытые планы в
[README](README.md) и в историю [docs/README.md](../README.md). Если проверка вскрыла
дефект — заводить отдельный план или чинить на месте; открытые вопросы, не входящие в этот
шаг, записывать только по решению оператора.

Связанные документы: [47](47-autonomous-nodes.md), [49](archive/49-clip-cleanup-without-camera-policy.md),
[docs/architecture/distributed.md](../architecture/distributed.md),
[tests/distributed/README.md](../../tests/distributed/README.md).
