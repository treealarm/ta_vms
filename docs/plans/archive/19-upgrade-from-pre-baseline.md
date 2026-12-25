# Обновление установки старше 2026-11-06 останавливало VmsFs и аналитику

Найдено 2026-11-09 прогоном CI (job `core-upgrade`: релиз v0.1.7, затем установщик текущей
сборки) и подтверждено логами job `upgrade`. **Закрыто 2026-12-08** (ветка `squash-db-migrations`,
коммит `99a5bed9`): коммерческого релиза ещё не было, поэтому совместимость со старыми
установками не поддерживается, а миграции сведены в один файл создания. Файл закрыт и лежит
здесь для истории.

## Как проявлялось

`VmsFs` и `VmsAnalyticsSingleton` после обновления падали в цикле:

```
Unhandled exception. System.InvalidOperationException: VmsFs: database 'ta_fs' has tables but no
'0000_init.sql' baseline — its schema predates the baseline, and the baseline cannot be applied over
it. Recreate the database (drop it and run the preparation step again); no data is carried over from
a pre-baseline schema.
```

Это следствие свёртки схемы в один baseline (`ta_vms eab147e`, 2026-11-06) и защиты мигратора
(`bb5df8f`): схема, созданная до неё, сознательно не мигрируется. На v0.1.7 и старше базы
пересоздать было нельзя без потери конфигурации.

Заметить это было трудно: web поднимался, вход `admin/admin` работал, `TaVmsHost status` показывал
сервисы живыми, а VmsFs и аналитика перезапускались каждые несколько секунд. Job `upgrade`
поэтому проходил, хотя записи и аналитики после обновления не было; job `core-upgrade` проверял
вход, токен и TLS, но не работу VmsFs.

## Решение

- Установки ≤ v0.1.7 непереходящие: их переустанавливают.
- В `VmsCfg` и `VmsMap` остался один `0000_init.sql`; `VmsFs` и `VmsAnalyticsSingleton` уже были
  однофайловыми. Правило на будущее записано в
  [architecture/database.md](../../architecture/database.md): с первого коммерческого релиза
  каждое изменение схемы — новый `000N_*.sql`, baseline не трогается; защита мигратора от
  pre-baseline схемы остаётся.
- Job'ы `upgrade` и `core-upgrade` берут последний релиз динамически, поэтому после первого
  post-baseline релиза снова тестируют поддерживаемый путь.
