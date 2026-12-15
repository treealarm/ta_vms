# 41 — Распространение SDK интеграций и шаблона вне checkout

**Найдено 2026-12-12** при D6 (`docs/plans/archive/device-integration-d6.md`).

Шаблон `dotnet new ta-vms-integration` и его README рассчитаны на запуск внутри checkout ta_vms:
`ProjectReference` на `VmsIntegration.Contracts`/`Manifest`/`Testing` идёт путём через
`--sdkRoot`, а Dockerfile — от корня репозитория. Сторонний разработчик, у которого нет этого
checkout, собрать адаптер по шаблону не сможет. Публикация SDK как пакетов и шаблона как
`dotnet new`-пакета — отдельная работа, а не часть D6.

## Что сделать

1. **Пакеты.** `VmsIntegration.Contracts`, `VmsIntegration.Manifest` и
   `VmsIntegration.Testing` упаковать в NuGet (`PackageId`, версия, `IsPackable` для Testing —
   сейчас `false`). Версия пакета — версия SDK, а не `api_version` контракта; `api_version`
   остаётся полем манифеста и сверяется при регистрации.
2. **Шаблон как пакет.** `dotnet/integrations/templates/ta-vms-integration` упаковать в NuGet-пакет шаблона
   (`PackageType: Template`), чтобы `dotnet new install TaVms.Integration.Templates` работал без
   локального пути. Параметр `--sdkRoot` тогда не нужен: csproj ссылается на пакеты.
3. **Версионирование и совместимость.** Описать, какие версии SDK совместимы с каким
   `api_version`; мажорное изменение контракта — новая версия пакета, а не тихая правка.
   Адаптер с неподдерживаемой версией должен падать на старте, как сейчас с `api_version`.
4. **Проверка вне checkout.** Smoke-скрипт D6 генерирует адаптер в отдельном каталоге без
   `ProjectReference` на этот репозиторий, собирает, гоняет контрактные тесты и Docker-образ.
   Только это доказывает, что README годится для стороннего автора.
5. **Документы.** README шаблона: установка из фида, версия SDK, обновление; убрать оговорку
   «работает только внутри checkout». `docs/README.md` — ссылка на пакет/фид.

Не входит: публичный каталог интеграций, hot-plug и установка адаптеров без deployment-записей;
они остаются вне платформы и после этой задачи.
