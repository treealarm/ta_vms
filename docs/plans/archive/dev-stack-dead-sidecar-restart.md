# `dev_stack.py up` восстанавливает пару, переиспользуя живое приложение

> План по будущей задаче `30-dev-stack-dead-sidecar-restart.md` (файл удалён после выполнения) —
> дефект найден 2026-11-29 при переносе портов Dapr. Ветка:
> `fix/dev-stack-dead-sidecar-restart` от `master` в `ta_vms`. Составлен и выполнен 2026-11-29.

## Что было

`start()` считал пару живой только когда живы оба pid-файла, а иначе требовал свободными все
порты сервиса. При живом приложении и мёртвом `daprd` app-порт держало само приложение: `up
<service>` завершался на проверке портов и предлагал `stop-strays`, который снимает и приложение.
Единственным способом починить сайдкар был полный перезапуск пары, хотя приложение было здорово.

Хуже: решение принималось по «pid жив», а не по состоянию из `status()`. Живой `daprd` без
отвечающего metrics-порта (`down`) мог держать HTTP/gRPC/internal-порты, и его нельзя было ни
корректно остановить, ни запустить новый поверх.

## Что сделано

`scripts/dev_stack.py`, `start()` и помощники:

- Решение по `_sidecar_state()` (`up`/`down`/`dead`/`stray`/`-`) и идентичности обоих процессов:
  - приложение живо + сайдкар `dead`/`-` → убрать устаревший файл, запустить только `daprd`,
    приложение переиспользовать, его pid-файл не трогать;
  - приложение живо + `down`, pid — наш `daprd` → остановить его **до** проверки портов,
    дождаться освобождения, запустить новый;
  - приложение живо + `down`, pid — чужой → отказ с диагностикой, ничего не сигналить;
  - `stray` → отказ без запуска и остановки;
  - приложение мертво + `up` → сайдкар переиспользовать, запустить приложение (прежний путь);
  - чужой pid приложения → отказ, а не «приложение мертво»;
  - живое приложение с закрытым app-портом → отказ с рекомендацией `restart`.
- Идентичность процесса — pid + `starttime` из `/proc/<pid>/stat` (`_start_time()`,
  `_identity()`, `_same_process()`); `_stop_process(pid, expected)` сверяет её перед SIGTERM и
  перед SIGKILL, поэтому переиспользованный ОС pid не сигналится.
- `_require_free()` (вынесенный отказ по занятым портам), `_await_free()` (ожидание освобождения
  после остановки `down`-сайдкара), `_spawn_sidecar()` (при ошибке `Popen` или записи pid-файла
  не оставляет бесхозный процесс), `_reuse_app()` (успех только когда сайдкар `up` и то же
  приложение слушает порт).
- `up --build` на уже запущенном сервисе печатает, что новый бинарник не применится без
  `restart`; `--no-demo` при переиспользовании приложения — то же про `DEMO_CONFIG`.

`docs/future_plans/`:

- [31-restart-pid-identity-guard.md](../../future_plans/31-restart-pid-identity-guard.md) —
  `stop`/`restart` по-прежнему сигналят по pid-файлу без проверки идентичности.
- [32-sidecar-health-tcp-only.md](../../future_plans/32-sidecar-health-tcp-only.md) — health
  сайдкара проверяется TCP-коннектом; остановленный процесс всё равно выглядит `up`.

## Как проверено

Живой dev-стек, `vmslogger`:

- Исходный `up --no-demo` — 13/13, `wait-sidecars` → `sidecars ready: 13/13`.
- **`dead`:** `kill` сайдкара → `status` = `daprd=-:dead`; `up vmslogger` → `sidecar up on 9195
  (pid 964902), app pid 963600 reused`; app pid и содержимое `vmslogger.app.pid` не изменились,
  `13/13 answering`.
- **`down`:** настоящий `daprd` запущен с `-metrics-port 19299` (нормальные HTTP/gRPC/internal
  заняты, порт 9195 молчит), pid записан в `vmslogger.pid` → `status` = `daprd=966112:down`.
  `up vmslogger` за 0.6 с: старый pid исчез, порты 3605/19016/19036/9195 перешли к новому
  `daprd` 966225, приложение переиспользовано (pid 963600).
- **`down` с чужим pid:** pid постороннего процесса в `vmslogger.pid` → отказ «is not a daprd of
  this checkout», процесс жив, pid-файл не тронут.
- **`stray`:** pid-файл удалён, сайдкар жив → `status` = `-:stray`; `up` отказывает до любых
  действий, процесс жив.
- **Чужой pid приложения:** `sleep` из `/tmp` в `vmslogger.app.pid` → отказ «is not this
  checkout's application», процесс жив, файл не тронут.
- **Живое приложение с закрытым портом:** реальное приложение остановлено, в `app.pid` — живой
  процесс с cwd под ROOT → отказ «is alive but app port 5138 is closed; run ... restart», сайдкар
  не тронут; затем `up` при мёртвом приложении и живом сайдкаре поднял приложение, сайдкар
  переиспользован.
- **`restart vmslogger`** — сменились оба pid.
- **`up --build vmslogger`** при живом приложении — сборка прошла, приложение не перезапущено,
  напечатано примечание про `restart`.
- **`stop-strays`** при живом приложении и мёртвом сайдкаре — снял приложение по app-порту (и
  весь остальной стек, как и было задумано).
- Возврат стека полным `up --no-demo` — 13/13, `wait-sidecars` → `sidecars ready: 13/13`.

Ошибки `_spawn_sidecar` (не запустился `daprd`, не записался pid-файл) проверены чтением кода:
в первом случае процессов не остаётся, во втором запущенный `daprd` гасится напрямую по
`proc.pid`.

## Что осталось

- `stop`/`restart` не защищены от переиспользования pid — future plan 31.
- Health-check сайдкара — только TCP-коннект: `SIGSTOP`-зависший `daprd` выглядит `up`. Поэтому
  сценарий `down` проверялся настоящим `daprd` с другим metrics-портом, а не `kill -STOP`
  (первая попытка через SIGSTOP дала `already running` — см. future plan 32).
- `up --build`/`--no-demo` не меняют уже запущенное приложение: применяется `restart <service>`.

## Связано

[scripts/dev_stack.py](../../../scripts/dev_stack.py) — `start()`, `_stop_process()`,
`_reuse_app()`, `_sidecar_state()`, `status()`;
[dapr-ports-ephemeral.md](dapr-ports-ephemeral.md) — откуда найдено;
[docs/future_plans/31-restart-pid-identity-guard.md](../../future_plans/31-restart-pid-identity-guard.md);
[docs/future_plans/32-sidecar-health-tcp-only.md](../../future_plans/32-sidecar-health-tcp-only.md).
