# `stop` и `restart` сигналят по pid-файлу без проверки идентичности

Найдено 2026-11-29 при починке восстановления сайдкара
([docs/plans/archive/dev-stack-dead-sidecar-restart.md](../plans/archive/dev-stack-dead-sidecar-restart.md)):
`start()` теперь сверяет пару «pid + start time» из `/proc/<pid>/stat` перед каждым сигналом, а
`stop()` / `restart` — нет.

**Что происходит.** `_stop_pid_file()` читает pid из файла и сразу шлёт SIGTERM. Если записанный
процесс уже завершился, а ОС отдала его номер другому процессу, будет убит чужой. `stop-strays`
защищён (`_is_ours` по держателю порта), новый путь `start()` — тоже; `down`/`restart` — нет.
Поэтому `start()` при живом, но чужом pid приложения отказывает и **не** советует `restart`: тот
отправил бы SIGTERM этому же pid.

**Что сделать.**

- Перед сигналом в `_stop_pid_file()` проверять, что процесс всё ещё тот, о котором говорит
  файл: либо `_is_ours(pid)` (+ basename `/proc/<pid>/exe`), либо хранить в pid-файле ещё и
  start time и сверять через `_identity()`/`_same_process()`.
- Покрыть `down` и `restart` сценарием с чужим pid в pid-файле: чужой процесс не должен быть
  затронут, файл — оставаться для ручной разборки.
- Учесть, что формат pid-файла с двумя числами должен читаться и `status()`, и
  `_sidecar_state()`, и `stop-strays` (последний pid-файлы не читает).

Связано: `scripts/dev_stack.py` — `_stop_pid_file()`, `_stop_process()`, `stop()`, `_stop_pair()`,
`start()`; [30-dev-stack-dead-sidecar-restart](../plans/archive/dev-stack-dead-sidecar-restart.md).
