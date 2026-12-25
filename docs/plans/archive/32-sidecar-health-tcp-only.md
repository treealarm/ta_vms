# Здоровье сайдкара проверяется только TCP-коннектом

Найдено 2026-11-29 при живой проверке восстановления сайдкара
([docs/plans/archive/dev-stack-dead-sidecar-restart.md](../../plans/archive/dev-stack-dead-sidecar-restart.md)).
**Сделано 2026-11-30**, ветка `fix/dev-stack-sidecar-health` (PR #122); файл закрыт и лежит здесь
для истории. Работа описана в
[`docs/plans/archive/dev-stack-sidecar-health.md`](../../plans/archive/dev-stack-sidecar-health.md).

**Что происходит.** `_listening()` — это `connect_ex` к порту, а `_sidecar_state()` и
`wait_sidecars()` считают сайдкар живым, если metrics-порт принимает TCP-соединение.
Остановленный через `SIGSTOP` (или зависший) процесс по-прежнему держит слушающий сокет, и ядро
завершает handshake в backlog, даже если приложение не вызывает `accept()`. Поэтому `status`
показывает `daprd=<pid>:up`, `up <service>` отвечает `already running`, а гейт `wait-sidecars`
открывается; на деле sidecar не обслуживает запросы.

Воспроизведено: `kill -STOP` на живом `daprd` — `status` продолжает показывать `up`, HTTP-запрос
к metrics не получает ответа. Для проверки `down`-ветки `up` пришлось поднимать настоящий `daprd`
с `-metrics-port` на другом порту.

**Почему это важно.** `status` — единственный способ оператора увидеть, что сайдкар сломан;
`SIGSTOP`-подобное зависание (отладчик, забитый процессором хост) выглядит как здоровый стек.

**Что сделать.**

- Проверять metrics HTTP-запросом с коротким таймаутом (`/metrics`), а не только коннектом;
  `_listening` оставить для портов, где достаточно «кто-то слушает».
- Так же поправить `wait_sidecars()`: гейт F5 не должен открываться по TCP-connect.
- Учесть, что `_listening(app_port)` для приложения имеет ту же слепоту; вероятно, для гейта
  приложения достаточно TCP, но для health — нет.
- Живая проверка: `kill -STOP` на `daprd` → `status` показывает `down`, `up` восстанавливает
  сайдкар (в текущей ветке восстановления это уже поддержано).

Связано: `scripts/dev_stack.py` — `_listening()`, `_sidecar_state()`, `status()`,
`wait_sidecars()`; [30-dev-stack-dead-sidecar-restart](../../plans/archive/dev-stack-dead-sidecar-restart.md).
