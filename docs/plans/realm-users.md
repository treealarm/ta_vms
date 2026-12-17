# Управление пользователями реалма из админки VMS

> Ветка `feature/realm-users` от `master`. Задача: админ VMS добавляет, удаляет, сбрасывает пароль
> и меняет роли пользователей текущего реалма прямо в интерфейсе ta_vms, без второго приложения и
> второго входа. Реалмы и роли реалма в самой VMS не создаются и не удаляются — они зашиты в реалм.

## Прогресс

- [ ] Backend: `RealmUsersController` в web_srv (список ролей, создание, удаление, сброс пароля,
      роли пользователя), валидация и самозащита, тесты
- [ ] Backend: `POST /api/auth/change-password` только для роли `admin`
- [ ] Frontend: `Admin → System → Users`, диалоги создания/пароля/удаления, чекбоксы ролей
- [ ] Frontend: кнопка «Change password» в `ViewControls` только администратору
- [ ] i18n: строки страницы во всех пяти языках
- [ ] `../ta_install`: убрать сервис `mt_admin` (standalone) из поставки, `MT_ADMIN_PORT`
- [ ] ta_vms: убрать `userAdminPort`/`MT_ADMIN_PORT` из конфигурации фронтенда
- [ ] Документация: `login.md`, `distributed.md`
- [ ] Живая проверка: создать/удалить пользователя, сменить пароль, назначить роль, проверить
      403 и скрытую кнопку под обычным пользователем
- [ ] Полный прогон: сборка, тесты web_srv и клиента, lint

## Контекст

- Пользователи только кейклоковские. `web_srv` уже держит `IKeycloakAdminClient` с
  master-админом и знает `KEYCLOAK_REALM_NAME`/`KEYCLOAK_CLIENT_ID`
  ([Program.cs](../../dotnet/web/web_srv.Server/Program.cs)), а `AuthController` уже ходит в
  Admin API за списком пользователей.
- `mt_admin` в standalone-режиме (`MT_ADMIN_REALM`) — отдельный сервис, отдельный вход и
  отдельный порт `8013` — умеет добавлять/удалять пользователей, переключать `admin` и сбрасывать
  пароль. `ta_install` его возит и в Docker, и в Windows-установке.
- В SPA `userAdminPort` из `/api/config/frontend` только сохраняется в Redux и нигде не
  используется: ссылки/кнопки на mt_admin нет.
- Роли в реалме — фиксированный набор (по умолчанию `admin`, `user`, плюс настроенные в реалме;
  служебные `offline_access`, `uma_authorization`, `default-roles-*`). В VMS роли не создаются и не
  удаляются: `admin` даёт полный доступ ко всему, остальные роли и имена пользователей — субъекты
  прав на дереве в VmsMap.
- `POST /api/auth/change-password` сейчас доступен любому аутентифицированному пользователю.

## Объём

Входит:

- администратор VMS (realm-роль `admin`) в разделе `Admin → System → Users` видит всех
  пользователей реалма, их роли, добавляет пользователя, удаляет его, сбрасывает пароль, меняет
  набор ролей пользователя из существующих ролей реалма;
- серверные эндпоинты в `web_srv` под политикой `AdminOnly`;
- смена собственного пароля — только администратору (и серверный эндпоинт, и кнопка в UI);
- уборка standalone-режима `mt_admin` из поставки (`../ta_install`) и его проброса в SPA.

Не входит:

- создание/удаление реалмов и ролей реалма из VMS (остаётся в multi-tenant консоли `mt_admin`);
- переименование пользователя и правка email/профиля (Keycloak-поля, в VMS не используются);
- смена собственного пароля под обычным пользователем;
- новое право на дереве «управлять пользователями» — управляет только роль `admin`;
- изменение модели прав (VmsMap `rights`) и назначение прав на узлы.

## Решения

- **Кто управляет пользователями** — только роль `admin` через существующую политику
  `AuthPolicies.AdminOnly` (`[Authorize(Policy = AuthPolicies.AdminOnly)]`). Права на дереве к
  пользователям не относятся: пользователь — не узел дерева.
- **Где API** — новый `RealmUsersController` в `web_srv.Server` по адресу `/api/admin/users`:
  - `GET /api/admin/roles` — назначаемые роли реалма: `GetRealmRolesAsync` без служебных
    (`offline_access`, `uma_authorization`, `default-roles-*`);
  - `POST /api/admin/users` — `{ username, password, roles }`: создание пользователя, затем
    назначение ролей; новый пользователь получает выбранные роли (если `admin` не выбран — роль
    `user` по умолчанию, как в `mt_admin` standalone);
  - `DELETE /api/admin/users/{username}` — удаление;
  - `POST /api/admin/users/{username}/password` — `{ password }` — сброс пароля без принудительной
    смены (`Temporary = false`: временный пароль Keycloak отвергает в password grant);
  - `PUT /api/admin/users/{username}/roles` — `{ roles }` — замена назначаемых ролей пользователя;
    служебные роли, уже имеющиеся у пользователя, сохраняются (клиент `AssignRolesToUserAsync`
    заменяет весь набор).
  Список пользователей для страницы берётся из существующего
  `GET /api/auth/users?includeSelf=true&withRoles=true` — он уже отдаёт `username`, `roles`,
  `isAdmin` и нужен панели прав; дублировать его не нужно.
- **Правила валидации** — как в `mt_admin/UsersController`, перенести в один общий помощник:
  username после `Trim()` не пуст; пароль не короче 8 символов и не совпадает с именем
  пользователя (без учёта регистра); дубликат имени — `409`; удалить себя или снять с себя роль
  `admin` нельзя — `400` с кодом ошибки. Ошибки — JSON `{ code, error }`, как уже принято в
  `AuthController`.
- **Ошибки Keycloak** — недоступность IdP (`FlurlHttpException`/сеть) — `503` с кодом
  `identity_provider_unavailable`; отказ Keycloak создать/изменить — `502` с кодом `keycloak`;
  пользователь не найден — `404`.
- **Роли не редактируются как сущности.** Нет эндпоинтов создания/удаления ролей реалма. В UI
  показываются только роли, уже существующие в реалме. `Administrator` — обычный переключатель
  роли `admin` в общем списке ролей (или отдельная колонка-переключатель, синхронная с ним).
- **Свой пароль** — `POST /api/auth/change-password` меняет политику с `Authenticated` на
  `AdminOnly`. Под обычным пользователем endpoint отвечает `403`; кнопка «Change password» в
  `ViewControls` показывается только администратору. Админ по-прежнему меняет свой пароль через
  текущий диалог (с проверкой текущего пароля).
- **UI** — новый пункт `users` в группе `system` навигации админки
  ([navGroups.ts](../../dotnet/web/web_srv.client/src/components/navGroups.ts)), маршрут
  `/admin/users` в `AdminView` и панель `UsersAdminPanel` по образцу `StandaloneUsers` из
  `mt_admin`: таблица (имя, роли, кнопки сброса пароля и удаления), диалог добавления
  (username, password, роли) и диалог сброса пароля. Действия применяются сразу, без кнопки
  «Сохранить». Роли — чекбоксы из `GET /api/admin/roles`.
- **Уборка mt_admin.** В `../ta_install` сервис `mt_admin` и `MT_ADMIN_PORT` уходят из
  `docker-compose.yml`, `docker-compose.distributed.yml`, `.env` и `windows/config/services.json`
  (Windows-манифест и `windows.env`). В ta_vms удаляются `FrontendConfigDto.UserAdminPort`,
  `TryUserAdminPort`, поле `userAdminPort` в `frontendConfigSlice.ts` и упоминание `mt_admin` в
  `docs/architecture/distributed.md` («User administration stays on the core»). Само приложение
  `multitenant_admin` не трогаем: multi-tenant консоль (реалмы, tenant-БД) остаётся для
  multi-tenant-развёртываний, но в поставку standalone-VMS больше не входит.
- **Документация.** `docs/architecture/login.md`: пользователи реалма добавляются и удаляются в
  VMS администратором; смена своего пароля — только администратору; `mt_admin` не входит в
  standalone-поставку.

## Порядок работ

1. **Backend.** `RealmUsersController` + общий помощник валидации; смена политики
   `change-password`; юнит-тесты с фейковым `IKeycloakAdminClient` (валидация, самозащита, фильтр
   служебных ролей, сохранение служебных ролей при `PUT roles`).
2. **Frontend.** Слайс/thunk для `/api/admin/users`, страница `UsersAdminPanel`, маршрут и пункт
   навигации, скрытие кнопки смены пароля для не-админа, строки i18n (`en`, `ru`, `de`, `es`,
   `zh`), тест `navGroups`.
3. **Уборка поставки.** `../ta_install` (та же ветка `feature/realm-users` от его ветки по
   умолчанию) — удалить сервис `mt_admin`, `MT_ADMIN_PORT`, Windows-запись; в ta_vms убрать
   `userAdminPort`/`MT_ADMIN_PORT`; обновить `login.md` и `distributed.md`.
4. **Проверка.** Dev-стек с Keycloak (`localhost:8080`, `myrealm`): под `admin` создать
   пользователя, назначить роль, сбросить пароль, удалить; войти новым пользователем и убедиться,
   что `/api/auth/change-password` отвечает `403`, кнопки и пункта Users нет, а права на дереве
   работают через назначенную роль; проверить сборку и тесты `web_srv`, клиентские тесты и lint.
