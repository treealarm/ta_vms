# Порты Dapr вне эфемерного диапазона

> План по будущей задаче `26-dapr-ports-in-ephemeral-range.md` (файл удалён после выполнения) —
> дефект найден 2026-11-27 на живом стенде. Ветка: `fix/dapr-ports-ephemeral` от `master` в
> `ta_vms` и от `main` в `../ta_install`. Составлен и выполнен 2026-11-29.

## Что было

App-facing `-dapr-grpc-port` лежали внутри эфемерного диапазона хоста (32768–60999 в Linux):
51001–51018 в dev, 50001 в single-host compose, 410xx в distributed/Windows. Исходящий сокет,
которому ОС автоматически выбирает локальный порт, мог занять такой порт, и `daprd` умирал на
старте с `could not listen on any endpoint`; приложение при этом жило и отвечало 503.
Наблюдалось трижды на `vmsmap` (51018). В distributed compose `vmsmap` к тому же остался на
51018, тогда как соседи уже были на 410xx, а firewall открывал `19011-19027`, оставляя внутренний
порт `vmsmap` (19028) за правилом.

## Раскладка

| app | было (dev / Windows) | стало |
|---|---|---|
| web-vms | 51001 / 41001 | 19031 |
| vmscfg | 51002 / 41002 | 19032 |
| vmsonvif | 51003 / 41003 | 19033 |
| vmsonvif-actors | 51004 / 41004 | 19034 |
| vmsfs | 51005 / 41005 | 19035 |
| vmslogger | 51006 / 41006 | 19036 |
| vmsutils | 51007 / 41007 | 19037 |
| vms | 51008 / 41008 | 19038 |
| roitrc | 51009 / — | 19039 |
| vmsanalyticssingleton | 51011 / 41011 | 19040 |
| vmssingleton | 51014 / 41014 | 19041 |
| vmsptztrackingsingleton | 51017 / 41017 | 19042 |
| vmsmap | 51018 / 41018 (и 51018 в distributed) | 19043 |

Single-host compose (сайдкар в netns приложения): общий `DAPR_GRPC_PORT=19001`, internal gRPC
`19002`. Внутренние порты distributed/Windows остаются `19011–19028`. Все наборы ниже дефолтных
Linux-ephemeral (32768–60999) и Windows-dynamic (49152–65535); защита действует против
автоматического выделения порта, не против явного `bind()`.

## Что сделано

**ta_vms** (`c248fd5e`, `f821daf4`, этот коммит):

- `dotnet/dapr.yaml`, `.vscode/launch.json`, `.vscode/tasks.json` — таблица 19031–19043.
- `docker-compose.yml`, `.env` — 19001/19002, добавлен `DAPR_INTERNAL_GRPC_PORT` (default 50002
  тоже был в эфемерном диапазоне).
- `scripts/dev_stack.py` — `status()` выводит `daprd=<pid|->:<state>` (`up`/`down`/`dead`/`stray`),
  проверяя pid-файл, процесс и metrics-порт; итог `sidecars: N/M answering`.
- `docs/architecture/distributed.md` — политика портов; будущий план 26 удалён; найденное
  ограничение `start()` при мёртвом сайдкаре записано в
  [30-dev-stack-dead-sidecar-restart.md](../../future_plans/30-dev-stack-dead-sidecar-restart.md).

**ta_install** (`88ba889`, `39e2e85`):

- `docker-compose.yml`, `.env` — 19001/19002 во всех 14 sidecar-блоках.
- `docker-compose.distributed.yml` — 18 записей по таблице, `vmsmap` 51018 → 19043.
- `windows/config/services.json` — 12 приложений на 1903x; шапка объясняет таблицу.
- Тесты: точное значение `vmsonvif` 41003 → 19033; новый
  `Every_dapr_listener_port_is_below_the_default_dynamic_ranges` (<32768 только для Dapr-слушателей —
  общий порог теста не менялся, он собирает и app-порты 50051/50060); та же проверка в
  `DistributedTests`.
- `Install-TaVms.ps1` — firewall `19011-19028`; app-facing порты остаются loopback.
- README обоих уровней и комментарий `windows.env`.

## Как проверено

- `scripts/dev_stack.py up` — 13/13 сервисов, `status` показывает `13/13 answering` на портах
  19031–19043; старых 510xx на хосте нет; `wait-sidecars` — `sidecars ready: 13/13`, в логах нет
  `could not listen on any endpoint`.
- Состояния `status`: убитый `daprd` → `daprd=-:dead`; живой pid не-daprd → `:down`; удалённый
  pid-файл → `:stray`; код возврата 0.
- `docker compose --profile app config` в `ta_vms`: 13 sidecar, 13 × 19001, 13 × 19002, 0 старых
  литералов. `ta_install`: 14/14/14. Distributed: 18 записей, только 19031–19043.
- `dotnet test windows/TaVmsHost.Tests -c Release` — 70/70.

## Что осталось

- Живая проверка на Windows-стенде (`Get-NetTCPConnection` на 19031–19043 — только loopback;
  `netsh int ipv4 show excludedportrange`) не выполнялась.
- `../video_a/.vscode/tasks.json` держит analytics-worker на `51012`/`49022` — тот же дефект в
  соседнем репозитории, отдельная задача.

## Связано

[docs/architecture/distributed.md](../../architecture/distributed.md) — политика портов и loopback;
[docs/future_plans/30-dev-stack-dead-sidecar-restart.md](../../future_plans/30-dev-stack-dead-sidecar-restart.md) —
найденный по пути дефект `start()`.
