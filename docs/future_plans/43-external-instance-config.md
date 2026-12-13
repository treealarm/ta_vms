# 43 — Проверка внешнего экземпляра на Windows

**Найдено 2026-12-13** при проверке целиком этапов 2–3
(`docs/plans/archive/integration-instances.md`); исправлено в тот же день.

`GetInstanceConfigAsync` теперь отвечает `NotFound` для любого `integration_instance` с
`managed_by != 'defined'`, так что внешний запуск снова берёт конфигурацию из env. На dev-стенде
проверено: после первой регистрации `vmsbacnet` стартует на машине с несколькими интерфейсами,
и `BACNET_LOCAL_IP` из env применяется.

Осталось проверить на Windows: `BACNET_LOCAL_IP`, который установщик пишет в `site.env`, должен
применяться после первой регистрации службы `vmsbacnet` — так же, как на dev-стенде.
