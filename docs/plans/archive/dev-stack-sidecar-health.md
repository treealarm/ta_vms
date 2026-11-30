# Работоспособность сайдкара проверяется ответом metrics-сервера, а не TCP-коннектом

> План по будущей задаче `32-sidecar-health-tcp-only.md` (файл перенесён в
> [legacy](../../future_plans/legacy/32-sidecar-health-tcp-only.md)) — дефект найден 2026-11-29
> при живой проверке восстановления сайдкара. Ветка: `fix/dev-stack-sidecar-health` от `master` в
> `ta_vms`. Составлен и выполнен 2026-11-30. Sibling-репозитории не затронуты.

## Что было

`_listening()` — это `connect_ex` к порту, и `_sidecar_state()` вместе с `wait_sidecars()` считали
сайдкар живым, если metrics-порт принимает TCP-соединение. Остановленный `SIGSTOP` (отладчик,
забитый процессором хост) или зависший `daprd` держит слушающий сокет, и ядро завершает handshake
из backlog, даже если приложение не вызывает `accept()`. Поэтому `status` показывал
`daprd=<pid>:up`, `up <service>` отвечал `already running`, а гейт F5 `wait: sidecars ready`
открывался — при сайдкаре, который не обслуживает ни одного запроса. `status` — единственный
способ оператора увидеть, что сайдкар сломан, и он врал.

## Что сделано

`scripts/dev_stack.py`:

- **`_metrics_answers(port, timeout)`** — HTTP-запрос к metrics-серверу сайдкара, критерий —
  статус 200. Запрос идёт на `/`: в Dapr 1.18.3 (`pkg/metrics/exporter.go`) задано
  `defaultMetricsPath = "/"` и маршрут регистрируется как `mux.Handle("/", promhttp.HandlerFor(...))`
  — subtree-паттерн Go, поэтому `/metrics` тоже отвечает, но проба не полагается на эту семантику.
  Тело ответа не читается, соединение закрывается; `socket.timeout` — подкласс `OSError`, обрывы и
  мусор в статусной строке — `http.client.HTTPException`; оба случая дают `False`. Зависимостей у
  скрипта не прибавилось (`http.client` — stdlib).
- **`METRICS_PROBE_TIMEOUT = 1.0`** — потолок ожидания зависшего процесса, а не бюджет задержки:
  на loopback daprd отвечает за миллисекунды.
- **`_sidecar_state()`**: `up` теперь требует трёх совпадений — записанный pid жив, это daprd этого
  checkout (`_is_our_daprd`), и metrics отвечает HTTP-запросом. `_is_our_daprd()` проверяется до
  запроса, чтобы чужому pid не ждать таймаут. Замороженный свой `daprd` даёт `down`, и уже
  существующая ветка `start()` (план
  [dev-stack-dead-sidecar-restart](dev-stack-dead-sidecar-restart.md)) останавливает его, поднимает
  новый и переиспользует приложение — этот код не менялся. Смысл `stray` («metrics-порт занят без
  pid-файла») остался TCP-проверкой: он про владение портом, а не про здоровье.
- **`wait_sidecars()`**: гейт F5 проверяет каждый сайдкар HTTP-запросом. Таймаут каждой пробы
  урезается остатком общего `deadline` — 13 зависших сайдкаров больше не растягивают
  `wait-sidecars 5` до 18 секунд. Пробы, до которых deadline не дошёл, в сообщении названы
  `(not probed)`, а не выдаются за неготовые; если deadline истёк во время паузы между проходами,
  сообщение повторяет результаты последнего прохода, а не объявляет все сайдкары непроверенными.
- **Что осталось TCP** (`_listening`): готовность приложения по `app_port` в `start()`,
  `_reuse_app()`, `status()` — у приложений нет единого HTTP-health (grpc-сервисы .NET, C++ `vms`,
  `appProtocol` в dapr.yaml разный); `_busy_ports()` (fallback без `/proc/net/tcp`), `_await_free()`,
  `_require_free()`, `held` в `_sidecar_state()`, `stop-strays` — это занятость порта. В docstring
  `_listening()` добавлено, что успешный connect не доказывает, что собеседник отвечает.
- Проверка — именно metrics-сервер внутри сайдкара, а не полный health Dapr: доступность Placement,
  загрузку компонентов и связь с приложением она не покрывает и не должна.

## Как проверено

Живой dev-стек (`docker compose up -d postgres rabbitmq mediamtx db-init`, затем
`scripts/dev-up.sh --no-demo`), 13 сервисов.

- **Здоровый путь:** `up --no-demo` — 13/13; `status` — `sidecars: 13/13 answering` за 0.07 с;
  `curl` по metrics-порту: `/` → 200 и `/metrics` → 200 (подтверждает `defaultMetricsPath`);
  `wait-sidecars 30` → `sidecars ready: 13/13`; `up vmslogger` → `already running`.
- **Дефект воспроизведён:** `kill -STOP` на `daprd` `vmslogger` (pid 890123): `nc -z` к 9195
  проходит, HTTP-запрос не получает ответа (`000`); `status` → `daprd=890123:down`,
  `12/13 answering`, за 1.08 с (одна проба в таймаут).
- **Гейт:** `wait-sidecars 5` → код 1 за 5.06 с, в сообщении только `vmslogger` (остальные
  успевают проверяться); раньше гейт открывался по TCP-коннекту.
- **Общий deadline:** восемь замороженных сайдкаров — `wait-sidecars 5` → код 1 за 5.07 с;
  проверенные-молчащие названы по имени, до которых не дошли — `(not probed)`. После `SIGCONT`
  семи из них `status` → `12/13`, в пропущенных только `vmslogger`.
- **Восстановление:** `up vmslogger` при замороженном сайдкаре — 11.5 с (SIGTERM висит у
  SIGSTOP-процесса, через 10 с уходит SIGKILL), новый `daprd` pid 893281, приложение
  переиспользовано: pid 890124 и содержимое `vmslogger.app.pid` не изменились, `status` → 13/13.
- **`down`/`restart`/`stop-strays`:** `wait-sidecars 60` → 13/13; `restart vmslogger` сменил оба
  pid; `down vmslogger` остановил пару (`12/13`), `up` вернул её; `stop-strays` освободил 65
  портов и завершился успешно; полный `up --no-demo` поверх устаревших pid-файлов → 13/13.
- **Изолированная проба `_metrics_answers()`** (разовый скрипт в `/tmp`, в репозиторий не кладётся):
  HTTP 200 → `True`, HTTP 404 → `False`, закрытый порт → `False`, сокет, принимающий соединение и
  не отвечающий → `False`; при этом `_listening()` того же сокета возвращает `True` — то есть
  проверка ловит ровно тот случай, ради которого сделана.

После проверки dev-стек погашен (`scripts/dev-down.sh`); контейнеры postgres/rabbitmq/mediamtx
оставлены запущенными.

Follow-up по ревью после мержа:

- Deadline мог истечь во время `sleep(0.5)` между проходами, и следующий проход, не успев
  проверить ни одного сайдкара, объявлял все 13 `(not probed)`, хотя предыдущий проход их
  проверял. Теперь пауза урезается остатком deadline, а после неё печатаются результаты
  последнего прохода. Проверено живым стендом с замороженным `vmslogger`: при `wait-sidecars 1.3`
  (deadline попадает в паузу) сообщение — `sidecars not ready after 1s: vmslogger`, без ложных
  `(not probed)`; при `1.0`/`1.6`/`2.2` deadline режется посреди прохода, и непроверенные названы
  честно.

## Что осталось

- Одновременные `up` одного сервиса не сериализованы — закрыто в
  [dev-stack-up-locking.md](dev-stack-up-locking.md).
- `up --build`/`--no-demo` не меняют уже запущенное приложение: применяется `restart <service>`.
- Постоянного unit-теста для `dev_stack.py` нет: в репозитории нет Python-тестовой инфраструктуры
  (CI — `images.yml` и `windows.yml`), и правки этого скрипта проверяются живым стендом.
  Изолированная проба `_metrics_answers()` выполнена разово.

## Связано

[scripts/dev_stack.py](../../../scripts/dev_stack.py) — `_metrics_answers()`, `_listening()`,
`_sidecar_state()`, `wait_sidecars()`;
[dev-stack-dead-sidecar-restart.md](dev-stack-dead-sidecar-restart.md) — восстановление
`down`-сайдкара, которое эта проверка теперь наконец находит;
[dev-stack-up-locking.md](dev-stack-up-locking.md) — лок на `up`/`stop` одного сервиса, отдельная
работа.
