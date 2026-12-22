# D4. Универсальный GUI — план реализации

> **Веха D4 закрыта и влита в master; файл остаётся историей реализации.**

## Контекст

D3 закрыт и слит в master (HEAD `7e1d73dd`). Но GUI-пути к реестру устройств нет:

- REST `/api/devices` (`dotnet/web_srv.Server/Controllers/DevicesController.cs`) существует, но
  фронтенд его не использует — в `dotnet/web_srv.client` нет ни `devicesApi`, ни страницы
  `/admin/devices`, ни TS-типов устройства.
- `Admin → Integrations` только читает агрегаты (`dotnet/web_srv.Server/Controllers/IntegrationsController.cs`):
  ни экземпляров, ни health.
- `POST /api/devices` не принимает `instance_app_id`, поэтому при двух зарегистрированных
  экземплярах одной интеграции создание упирается в 409, а выбора в браузере нет.
- Команды устройства (`CommandDescriptor`, `DeviceIntegration.ExecuteCommand`) реализованы в
  адаптерах, но ядро их не исполняет: D2 отложило «пользовательский путь с правами» на D4.
- Камеры управляются отдельным разделом `/admin/cameras`; универсальной страницы нет.
- Удаление устройства — жёсткое: `objects` → каскад сносит журнал, состояния и тревоги. Ошибочно
  удалённую панель нельзя вернуть, вид с identity `server` — воссоздать с прежним id, а история
  работы исчезает вместе с журналом.

Цель — выполнить критерий готовности D4: панель создаётся, правится, отключается и удаляется из
браузера; камера продолжает работать; синтетический вид без специализированного компонента получает
рабочую универсальную форму; интеграции видны с версией и health; `Admin → Devices` становится
точкой входа, а не просто списком. Удаление перестаёт быть необратимым: история журнала переживает
узел, а устройство можно воссоздать с прежним id.

Ветка: `device-integration/d4` от `master` (`7e1d73dd`). Изменения в `../ta_install` не нужны —
нет нового сервиса, портов и env.

## Решения D4

| Вопрос | Решение |
|---|---|
| Команды `CommandDescriptor` | Включить полностью: сквозной путь web_srv → VmsMap → адаптер, отдельное право `control`, таймаут, `request_id`, журнал |
| Универсальный discovery | Не включать; записать в `docs/future_plans/36-...md` (вопрос маршрута при нескольких экземплярах — там же) |
| Навигация камер | Обе вкладки: `Devices` — дефолт и универсальное управление; `Cameras` — специализированное рабочее место (серверы, потоки) |
| Экземпляр интеграции | Показывать `app_id` в выборе при создании устройства; отдельный admin-эндпоинт только для формы; в карточке устройства и на странице Integrations `app_id` по-прежнему нет |
| Удаление | Локальное: запись VmsCfg + живое состояние и привязки карты; RPC адаптеру не отправляется, физическое устройство не затрагивается; **журнал и закрытые тревоги сохраняются** |
| История | Журнал и закрытые записи тревог переживают удаление узла; строки журнала несут идентичность устройства; после воссоздания с тем же id история снова видна |
| Воссоздание | Новая форма создания принимает `restoreDeviceId` (GUID); только администратор и только не-камерные виды; для `uuid5` id обязан совпасть с вычисленным |

Что учтено из ревью (кроме согласованных решений выше):

| Замечание | Где в плане |
|---|---|
| Не удалять историю вместе с устройством | «Удаление и восстановление», шаг 7: журнал и закрытые тревоги переживают узел |
| Повтор команды сохраняет `request_id` | «Команды и жизненный цикл», шаг 13 |
| Stale-экземпляр: предупреждение и подтверждение | «Универсальная форма», шаг 11 |
| Право `control` в ACL-редакторе | Шаг 8; проверено, что редактор берёт действия из `GetRightActions`, отдельной фронтенд-работы нет |
| Health: статусы, лимит, single-flight, `checkedAt` | «web_srv», шаг 5; UI — шаг 14 |
| Приоритет статуса, неизвестный тип, busy команды, сырые ключи i18n | Frontend, шаги 11–14 |
| Дедупликация — обязательный контракт адаптера, а не рекомендация | «Команды и жизненный цикл»: окно ≥ 5 мин обязательно для всех команд; пустой `request_id` отвергается; UI учитывает `idempotent` |
| Восстановление по произвольному GUID — это ручное назначение id | «Универсальная форма»: предупреждение о связи с прежней историей; tombstone не вводится, записан в `future_plans/37` |
| `builtin` определяется типом интеграции, а не числом экземпляров | «web_srv»: статус из `IntegrationSummary.Builtin`; обычная интеграция без экземпляров — `unavailable` |
| Тест «ответ потерялся, повтор не выполнил действие второй раз» | «Тесты»: существующие тесты `VmsTestSensor` + сквозной тест сохранения `request_id` на стороне VmsMap |

Сознательные отклонения, которые фиксируются в плане и docs:

- `app_id` уходит в браузер **только** через `GET /api/integrations/{id}/instances`, только
  администратору и только для выбора назначения. Комментарии в `proto/vms_cfg.proto` и DTO
  правятся: значение проверяет VmsCfg по списку зарегистрированных экземпляров, свободный ввод
  невозможен.
- Право `control` добавляется не-камерным устройствам (`RightActions.For(NodeKind.Device)`).
  Комментарий «non-camera device is read-only at the hardware level» заменяется: read-only —
  конкретный вид (BACnet) без объявленных команд, а не все не-камерные устройства.
- **`events.object_id` и `alarms.object_id` теряют внешние ключи на `objects`.** Прежнее правило
  «удалённая камера забирает свою историю» (`proto/vms_map.proto`, `GetEventRequest`) отменяется
  целиком: история принадлежит не строке дерева, а устройству и его id. Удаляются живые состояния,
  открытые тревоги, права и привязки.
- Новый флаг «адаптер поддерживает безопасный повтор» не вводится: дедупликация по
  `(device_id, request_id)` — обязательный контракт `ExecuteCommand`, а адаптер без неё не объявляет
  команды. Повторяемость команды уже выражена существующим `CommandDescriptor.idempotent`.
- Tombstone/реестр удалённых id не вводится: `restore_device_id` для identity `server` — это ручное
  назначение id, а не проверенное восстановление. Предупреждение в UI и `future_plans/37` фиксируют
  это явно.

## Поведенческие правила

### Команды и жизненный цикл устройства

Команда не должна исполняться по устаревшему маршруту. Проверки — на сервере, не только скрытием
кнопок:

| Ситуация | Ответ |
|---|---|
| Устройство выключено (`device.enabled = false`) | `FAILED_PRECONDITION` → HTTP 409; UI дополнительно гасит кнопки |
| Устройство удалено / неизвестно | `NOT_FOUND` → 404 |
| Канонического узла на карте нет (снимок ещё не применён) | `FAILED_PRECONDITION` → 409: права и журнал живут на узле карты |
| Устройство не назначено, у интеграции >1 экземпляра | `FAILED_PRECONDITION` из `ResolveIntegrationRoute` → 409 |
| Экземпляр stale / недоступен / нет живого экземпляра | `UNAVAILABLE` → 503 |
| Назначение или экземпляр сменились | маршрут резолвится заново на каждую команду по БД; кеша маршрута нет |
| Команды нет в дескрипторе вида | `INVALID_ARGUMENT` → 400 |
| Пустой `request_id` | `INVALID_ARGUMENT` → 400: без него адаптер не отличит повтор от новой команды |
| Адаптер не ответил за таймаут | `DEADLINE_EXCEEDED` → 504 |
| Нет права `control` на узле (с учётом любой гео-реплики) | `PERMISSION_DENIED` → 403 |

Порядок в `DeviceCommandService`:

1. `IDeviceCatalog.GetAsync(deviceId)` — **без кеша**, авторитетные `enabled`, `kind`,
   `integration` (не `GetSummaryAsync`: кеш до минуты допускал бы команду выключенному устройству).
2. Канонический узел: `device_node` по `(source_kind = kind, source_id = device_id,
   part_kind = 'device')`; нет строки → 409.
3. `IRightsService.AllowedAsync([nodeId], RightActions.Control, caller, ct)` — учитывает гео-реплики.
4. Дескриптор `(kind, integration)` из `ListKindsAsync` → команда обязана быть объявлена;
   `timeout_seconds` (0 → 10 с, максимум 300).
5. `IDeviceCatalog.ResolveRouteAsync(integration, deviceId)` — свежий маршрут; `null` или
   `Available = false` → 503.
6. `IAdapterCommandClient.ExecuteAsync(appId, DeviceRef, commandId, params, requestId, timeout)` —
   обёртка над Dapr и `DeviceIntegration.ExecuteCommand`; клиенты кешируются по `app_id` (как
   `ServerPairRegistry.Invoker`). Транспортные ошибки/недоступность адаптера превращаются в
   `UNAVAILABLE` (503) с текстом, а не в 502 без причины.
7. Журнал: событие `device_command` на каноническом узле, `param0 = command_id`,
   `param1 = accepted|rejected|error|timeout`, `extra_props`: `user`, `device_id`, `source_kind`,
   `request_id`, `error`, `result` (JSON, если есть). Пишется после попытки вызова адаптера — и при
   успехе, и при его ошибке/таймауте; сбой записи журнала логируется и не превращает выполненную
   команду в ошибку. Предварительные отказы (выключено, нет узла, нет права, нет маршрута,
   неизвестная команда) — только в лог сервиса: записи в журнал от имени пользователя без права
   не создаются.

**Дедупликация — контракт адаптера, а не рекомендация.** `ExecuteCommand` обязан дедуплицировать
по `(device_id, request_id)` в окне не меньше 5 минут: повтор возвращает сохранённый результат
первого выполнения и не выполняет действие второй раз (так уже работает `VmsTestSensor`; его тесты
`ARepeatedRequestIdReturnsTheFirstResultWithoutTouchingState` и
`ConcurrentRequestsWithTheSameRequestIdExecuteOnce` — эталон). Адаптер, который не может этого
обеспечить, не объявляет команды: дескриптор — единственный путь к ним, поэтому «команда без
безопасного повтора» просто не появляется в GUI. Уточнить это в комментарии
`proto/device_integration.proto` и в `docs/maps/control.md`.

**`request_id` и повтор.** UI генерирует `crypto.randomUUID()` при первом запуске и запоминает его
в паре с `(commandId, JSON параметров)`. Повтор после транспортной ошибки, 503 или 504 идёт **с тем
же** id, пока открыто пятиминутное окно дедупликации адаптера, — адаптер вернёт сохранённый
результат, а не выполнит команду второй раз. После окна адаптер уже не обязан помнить попытку,
поэтому повтор получает новый id и считается новой командой; для неидемпотентной команды он
требует подтверждения. Успех, явный `accepted = false` или изменение параметров тоже сбрасывают
id: новая самостоятельная команда получает новый. Для неидемпотентной команды подтверждение
запрашивается при **любом** повторе, получившем новый id, — после определённого результата, после
смены параметров и после истечения окна: ни один из них адаптер уже не дедуплицирует. web_srv
**всегда** отправляет непустой id (заполняет тело, если клиент его опустил), VmsMap отвергает
пустой → 400. Автоматического повтора нет: повтор — действие пользователя, и он видит, что это
повтор той же попытки (или новая команда, если окно истекло или параметры изменились).

Флаг `CommandDescriptor.idempotent` (он уже есть и доходит до `IntegrationCommandDto.Idempotent`):

- `true` — повтор после определённого результата безопасен, кнопка доступна без подтверждения;
- `false` — повтор после определённого результата — **новая** команда с новым `request_id` и
  подтверждением «неидемпотентная команда: действие будет выполнено ещё раз». Неразрешённая
  попытка (503/504/транспорт) и для `false` повторяется с прежним id, пока не истекло
  пятиминутное окно, — это безопасно ровно настолько, насколько адаптер держит это окно (в
  эталонном адаптере оно в памяти, и перезапуск адаптера его обнуляет); после окна повтор —
  новая команда с подтверждением. Поэтому неидемпотентные команды (`unlock_door`, `reboot`,
  `reset_alarm`) никогда не повторяются автоматически.

**Таймауты всей цепочки.** `timeout_seconds` дескриптора: 0 → 10 с, максимум 300. Дедлайн вызова
адаптера — `timeout + 5 с`. Дедлайн web_srv → VmsMap — 320 с. HTTP-запрос в Kestrel не ограничен,
нового ограничения не вводим; браузер не ставит собственный таймаут. Итог: 300 < 305 < 320, любой
таймаут превращается в 504, а не в оборванное соединение.

### Универсальная форма

| Поле дескриптора | Контрол | Проверка в UI |
|---|---|---|
| `string` | `TextField` | `required`, `pattern` (якорится как `^(?:pattern)$`) |
| `integer` | `TextField` (`inputMode=numeric`) | целое, `min`/`max` |
| `boolean` | `Switch` | — |
| `enum` | `Select` из `enumValues` | значение из списка |
| неизвестный `type` | только чтение + предупреждение «неподдерживаемый тип» | значение сохраняется при сохранении, но не интерпретируется молча как строка |

**Read-only на правке — это `identity.fields`.** VmsCfg уже отвергает смену поля идентичности
(`an identity field cannot change on update`), поэтому форма блокирует именно их (`network_key`,
`device_instance` у панели) и показывает подсказку «поле идентичности, изменить нельзя».

Флаг `editable_on_update` в D4 **не** используется как единственный источник read-only:
`ManifestField.EditableOnUpdate` — это `bool` с умолчанием `false`, поэтому поля, у которых ключ в
YAML опущен (`network`, `address`, `host`, `port` у BACnet), приходят в дескрипторе как `false`.
Блокировать по нему значило бы запретить правку адреса, которую D3 уже проверял вживую. Разделить
«опущено = редактируемо» и «явно `false`» можно только трёхзначным полем и сменой канонической формы
манифеста (это пересериализует зарегистрированные манифесты) — отдельный пункт `future_plans/36`,
не D4. Сегодня неизменяемость держит сервер (идентичность), а GUI повторяет её для идентичности.

`name` — отдельное обязательное поле формы (не из `config`). Ошибки сервера (`InvalidArgument`,
текст `поле: причина`) показываются в `DetailToolbar`; 409 устаревшей ревизии — отдельное сообщение
«конфигурация изменилась, перечитайте».

Экземпляр интеграции в форме создания:

- 0 экземпляров — выбора нет, подсказка «назначится при первой регистрации»;
- 1 — выбора нет, VmsCfg назначает сам;
- >1 — обязательный `Select` со всеми зарегистрированными экземплярами (`app_id` + версия +
  last seen + доступность); stale выбирать можно (stale не уступает устройства);
- при выборе stale показывается предупреждение с временем последней связи и обязательная галочка
  «Назначить недоступный экземпляр» — без неё отправка заблокирована;
- значение уходит в `POST /api/devices` как `instanceAppId`; VmsCfg повторно проверяет его
  существование.

**Восстановление удалённого устройства.** В режиме создания — свёрнутый блок «Восстановить
устройство с прежним id» с необязательным GUID. Для identity `server` это фактически **ручное
назначение идентификатора**: id не обязан принадлежать удалённому устройству. Подсказка говорит это
прямо: «Если id принадлежал удалённому устройству, его журнал и закрытые тревоги снова станут видны;
для произвольного id история будет пустой. Права и размещение на карте не восстанавливаются».
Tombstone не вводится: сервер не может проверить, что id «когда-то существовал», и не пытается —
это осознанно записано в `future_plans/37`; защита — предупреждение и то, что действие доступно
только администратору. Занятый id — 409. Для identity `uuid5` id вычисляется из полей, и
`restore_device_id` обязан совпасть с вычисленным, иначе 400 с обоими id в тексте. Камера этот путь
не использует (её id приходит из камерного API).

### Удаление и восстановление

`DELETE /api/devices/{id}` → `DeleteDevice` в VmsCfg снимает запись реестра и детальную
конфигурацию, публикует `device-config-changed`; VmsMap сносит канонический узел, части, реплики,
`geo_objects`, живые состояния, открытые тревоги, права и диаграммы. Адаптер узнаёт об удалении из события и
перестаёт опрашивать устройство. RPC адаптеру не отправляется.

**История не удаляется.** Новый файл миграции
`dotnet/VmsMap/Grpc/migrations/0003_events_outlive_objects.sql` снимает два FK:
`events.object_id → objects(id) ON DELETE CASCADE` (`events_object_id_fkey`) и
`alarms.object_id → objects(id) ON DELETE CASCADE` (`alarms_object_id_fkey`). Строки журнала и
**закрытые** записи тревог остаются с прежним `object_id`; `event_props` по-прежнему каскадит от
`events`. Это осознанная отмена прежнего правила, а не утечка: «новое поколение того же узла
сохраняет журнал» уже существует в `DeviceSnapshotGate`, и удаление теперь следует той же идее.
Живые состояния (`object_states`, `alarm_states`) и открытые тревоги — не история, а текущая
картина: `MapDb.RemoveAsync` (общий путь удаления, которым пользуется и
`DeviceNodeService.RemoveDeviceAsync`) удаляет открытые записи (`status <> 'closed'`)
явно, в той же транзакции, что и поддерево; `DeviceSnapshotGate.ClearGenerationAsync` при новом
поколении тоже чистит только открытые. Иначе частичный уникальный индекс `ux_alarms_open_dedup`
запретил бы новую тревогу после восстановления.

Идентификация: события устройств уже пишут `source_kind`/`source_id` в `extra_props`
(`GenericDeviceTranslator`); тот же набор добавляется в `DeviceEventTranslator.Props`, чтобы
`sensor`/`relay`-события и история частей тоже называли устройство. Строка без узла остаётся
читаемой по этим свойствам и по `object_id`. Закрытая запись тревоги несёт `dedup_key`,
`raised_at`, `cleared_at`, `closed_at` и `closed_by` — этого достаточно, чтобы опознать эпизод.

Воссоздание с прежним id возвращает тот же канонический узел: id узла детерминирован
(`DeviceObjectId.For(kind, id, "device", "")`), поэтому старый журнал снова попадает в запрос по
узлу. `device_info` (без FK) вообще переживает удаление и переиспользуется. Права и размещение
удаляются каскадом и не восстанавливаются.

Подтверждение в UI показывает id устройства (его можно скопировать для восстановления) и текст:
«Удаляет устройство, его текущее состояние и привязки на карте. Журнал и закрытые тревоги
сохраняются и вернутся, если воссоздать устройство с тем же id. Физическое устройство не
затрагивается».

Полная очистка истории (жёсткое удаление / retention) — отдельная операция, в D4 её нет:
[`37-device-history-retention.md`](37-device-history-retention.md).

## Контракты

### VmsCfg — список экземпляров и восстановление

`proto/vms_cfg.proto`:

```proto
rpc ListIntegrationInstances(ListIntegrationInstancesRequest) returns (ListIntegrationInstancesResponse);

message ListIntegrationInstancesRequest { string integration_id = 1; }
message ListIntegrationInstancesResponse { repeated IntegrationInstance instances = 1; }

message IntegrationInstance {
  string app_id = 1;          // deployment fact: the create form's assignment choice
  string version = 2;
  google.protobuf.Timestamp last_seen_at = 3;
  bool available = 4;         // fresh by the same 90 s threshold as ListIntegrations
}

message CreateDeviceRequest {
  // ...
  // Restore only: the id of a previously deleted device. Empty for a normal create.
  optional string restore_device_id = 9;
}
```

`IntegrationRegistry.ListIntegrationInstancesAsync` переиспользует существующий
`ListInstancesAsync`, сортирует по `app_id`, считает `Available` через `IsFresh`; неизвестная
интеграция — `NOT_FOUND`. Обновить комментарий у `CreateDeviceRequest.instance_app_id`.

`IntegrationSummary.builtin` теперь берётся из манифеста (`integration.builtin`), а не из числа
экземпляров: встроенный манифест камеры объявляет `builtin: true`, адаптеры ключ не пишут. Обычная
интеграция без экземпляров остаётся `builtin: false` и `available: false`.

`DeviceIdentity.TryResolve` получает `restoreId`:

- `caller` — `restore_device_id` запрещён (камерное имя приходит в `id`);
- `server` — пусто → `Guid.NewGuid()`, иначе разобранный GUID (каноническая запись);
- `uuid5` — id вычисляется; `restore_device_id` обязан совпасть, иначе `INVALID_ARGUMENT` с
  вычисленным id в тексте;
- занятый id — прежний `ALREADY_EXISTS` (409).

Для `server` это именно ручное назначение id: сервер проверяет только формат GUID и занятость, но не
то, что id принадлежал удалённому устройству. Так и задумано — реестра удалённых id нет.

### web_srv

| Маршрут | Назначение |
|---|---|
| `GET /api/integrations/{id}/instances` | `IntegrationInstanceDto[]`; единственное место, где браузер видит `app_id` |
| `GET /api/integrations/{id}/health` | сводный `IntegrationHealthDto`; опрос живых экземпляров |
| `POST /api/devices` | новые `instanceAppId` и `restoreDeviceId` в `DeviceCreateRequest` |
| `POST /api/devices/{id}/commands/{commandId}` | отдельный `DeviceCommandsController` (Authenticated, `[NoRights]` — права проверяет VmsMap); тело `{ params?, requestId? }`, ответ `{ accepted, result, error, requestId }`; дедлайн RPC 320 с |
| `POST /api/map/objects/device-nodes` | `[{ kind, deviceId }]` → `[{ kind, deviceId, nodeId, found }]` |

Health: `IntegrationHealthProbe` (`web_srv.Server/Grpc/`) читает `Builtin` из `ListIntegrations`,
экземпляры — из `ListIntegrationInstances` (свежий вызов), опрашивает только `available` и только у
не-builtin интеграций: `DeviceIntegration.Health` через `DaprClient.CreateInvocationInvoker(appId)` с
дедлайном 5 с и общим на процесс `SemaphoreSlim(4)` (или `Parallel.ForEachAsync` с лимитом 4).
Одновременные запросы одной интеграции делят один `Task` (single-flight), результат живёт 5 с —
как `CfgHealthProbe`, но с ключом по integration id. Дедлайн HTTP-обработчика 6 с: один зависший
экземпляр не вешает страницу.

```csharp
IntegrationHealthDto {
  string Status;        // "builtin" | "healthy" | "degraded" | "unavailable" | "unknown"
  int Probed;           // живых экземпляров опрошено
  int Failed;           // из них не ответили или ответили ok=false
  int ActiveDevices;    // сумма по ответившим
  string? LastError;    // первая ошибка, если была
  DateTimeOffset? CheckedAt;
  IntegrationInvalidConfigDto[] InvalidConfigs;
}
```

Семантика: `builtin` — интеграция помечена `IntegrationSummary.Builtin` (встроенная, процесса нет);
`unavailable` — интеграция обычная, но живых экземпляров нет (включая случай, когда ни один ещё не
зарегистрировался) или ни один живой не ответил `ok`; `degraded` — часть живых не ответила или
ответила `ok = false`; `healthy` — все
живые ответили `ok`; `unknown` — не удалось прочитать интеграцию или список экземпляров. `builtin`
определяется **типом интеграции**, а не отсутствием экземпляров: обычная интеграция без экземпляров —
`unavailable`, а не `builtin`. `app_id` в ответе health нет. `Builtin` читается из
`ListIntegrations` до вызова `ListIntegrationInstances`; для встроенной интеграции экземпляры не
запрашиваются.

### VmsMap

`proto/vms_map.proto`:

```proto
rpc GetDeviceNodes(GetDeviceNodesRequest) returns (GetDeviceNodesResponse);
message DeviceNodeKey { string kind = 1; string device_id = 2; }
message GetDeviceNodesRequest { repeated DeviceNodeKey keys = 1; Caller caller = 2; }
message DeviceNodeRef { string kind = 1; string device_id = 2; string node_id = 3; bool found = 4; }
message GetDeviceNodesResponse { repeated DeviceNodeRef nodes = 1; }

rpc ExecuteDeviceCommand(ExecuteDeviceCommandRequest) returns (ExecuteDeviceCommandResponse);
message ExecuteDeviceCommandRequest {
  string device_id = 1;
  string command_id = 2;
  google.protobuf.Struct params = 3;
  string request_id = 4;
  Caller caller = 5;
}
message ExecuteDeviceCommandResponse {
  bool accepted = 1;
  google.protobuf.Struct result = 2;
  string error = 3;
  string request_id = 4;
}
```

- `GetDeviceNodes` — запрос к `device_node` (`part_kind = 'device'`), сгруппированный по
  `source_kind` + `source_id = ANY(...)`, затем `IRightsService.VisibleAsync` одним проходом;
  невидимый/несуществующий узел — `found = false`. Лимит 500 ключей на вызов. Реализация — новый
  partial `MapServiceImpl.Devices.cs`.
- Команды — новый `Domain/Control/DeviceCommandService` (инжектится в `MapServiceImpl`), интерфейс
  `IAdapterCommandClient` + `DaprAdapterCommandClient` (кеш клиентов по `app_id`, дедлайн
  `timeout + 5 с`), интерфейс `IDeviceCommandJournal` + реализация поверх `EventsWriter` (журнал
  тестируется фейком). `RightActions.For(NodeKind.Device)` получает `Control`; комментарий
  `DeviceActions` и `proto/vms_map.proto` про «read-only non-camera device» правятся. ACL-редактор
  получает действие автоматически: `GetRightActions` строит таблицу из `RightActions.For`, а
  `ObjectRights` рисует колонки по ответу `/api/map/rights/actions` — отдельной фронтенд-работы нет,
  нужен только тест `For(Device)`.
- Удаление истории — миграция `0003_events_outlive_objects.sql` (оба FK), явное удаление открытых
  тревог в `DeviceNodeService.RemoveDeviceAsync`, фильтр `status <> 'closed'` в
  `DeviceSnapshotGate.ClearGenerationAsync`, комментарии `MapDb.RemoveAsync` и
  `proto/vms_map.proto` (`GetEventRequest`); `DeviceEventTranslator.Props` получает
  `source_kind`/`source_id`.
- Новый параметр конструктора `MapServiceImpl` затрагивает `VmsMap.Tests/TestWiring.cs`
  (`MapRpc`) и `MapPostgres.Grpc` — обновить их в том же коммите.
- В `VmsMap.csproj` добавляется `device_integration.proto` (`GrpcServices="Client"`).

### Frontend

Новые файлы (`dotnet/web_srv.client/src`):

| Файл | Что |
|---|---|
| `api/devicesApi.ts` | list/get/create/update/setEnabled/delete, commands |
| `api/integrationsApi.ts` | + `listInstances`, `probeHealth` |
| `api/mapApi.ts` | + `getDeviceNodes` |
| `devices/deviceRegistry.ts` | `detailKind(kind, integration)` → `camera` \| `generic`; `fire_panel:bacnet` — явная запись generic |
| `devices/deviceForm.ts` | `initialValues`, `fieldErrors`, `toPayload` (типы/required/pattern/min/max/enum; неизвестный тип — только чтение) |
| `devices/deviceStatus.ts` | `enabled + состояния VmsMap → disabled/alarm/offline/ok/unknown` + цвета |
| `devices/commandRetry.ts` | решение о `request_id`: сохранить после 503/504/транспорта, заменить после определённого результата; подтверждение для `idempotent: false` |
| `devices/DeviceKindIcon.tsx` | `icon` манифеста → MUI-иконка с запасной |
| `devices/DeviceFieldRow.tsx` | один контрол по `IntegrationFieldDto` (общий для формы и команд) |
| `components/DevicesAdminPanel.tsx` | список, фильтр по виду, страницы, refresh, «+» |
| `components/devices/GenericDeviceForm.tsx` | создание/правка, экземпляр, восстановление, enable, delete, 409 |
| `components/devices/CameraDeviceDetail.tsx` | обёртка `CameraSetupPanel` для реестра |
| `components/devices/DeviceCommands.tsx` | карточки команд по `CommandDescriptor`; повтор через `commandRetry`, подтверждение для неидемпотентных |
| `components/devices/useDeviceStates.ts` | node ids → `loadVisualStates` + `useMapLive` |
| `dto/dtos.tsx` | `DeviceDto`, `DeviceDetailDto`, `DeviceListDto`, `IntegrationInstanceDto`, `IntegrationHealthDto`, `DeviceCommandResultDto` |

Приоритет статуса устройства: `disabled` (enabled=false) > `alarm` > `offline` > `ok` > `unknown`
(нет живой строки состояния). Цвета: disabled — серый, alarm — `ALARM_COLOR`, offline — тёмно-серый,
ok — зелёный, unknown — нейтральный.

Страница: `MasterDetailLayout`; фильтр по виду — иконка-меню в `listActions`; догрузка страниц по
`nextPageToken` при появлении последней строки (sentinel, без кнопки); `+` — меню видов из
`GET /api/devices/kinds` (`camera` → `OnvifDiscoveryDialog`; виды с `configStorage = generic` →
новая деталь; typed-виды кроме камеры через этот API не создаются). Деталь: `detailKind` →
`CameraDeviceDetail` или `GenericDeviceForm`. Общие операции — `DetailToolbar` (Apply/Cancel/Delete +
Switch enabled в `extra`); состояние — `NodeStateChips` в детали и точка статуса в строке списка.
Сохранение/включение обновляют строку на месте, создание добавляет в начало, удаление убирает — без
сброса загруженных страниц; refresh перезагружает с первой. Маршрут `/admin/devices`,
wildcard-редирект и дефолт админки — на него; `cameras` остаётся вкладкой и по
`/admin/cameras?camera=`.

Переводы `title_key` манифестов (`deviceKind.camera|firePanel|testSensor`, `deviceObject.*`,
`command.*`) добавляются в пять локалей; ключей полей — `devices.field.<name>`. Общий помощник
`translateKey(t, key, fallback)` возвращает `fallback` (имя вида/команды), а не сырой ключ; тест
проверяет и наличие ключей D4 во всех пяти локалях, и что помощник не возвращает `a.b.c`.
`KindDetail` в `IntegrationsPanel` перестаёт печатать `kind.titleKey` как есть, берёт название
команды из `command.titleKey` и переводит пометку `(idempotent)` вместо английского суффикса.
Событие журнала `device_command` получает вид `command` в `eventPresentation.ts` /
`eventsFilter.ts` / `EventsJournal.tsx` и ключи `events.*` в пяти локалях.

Команды в UI: пока команда идёт, вся панель команд выключена, на кнопке `CircularProgress` и
счётчик секунд; повтор после 503/504 идёт с прежним `request_id`, после успеха или смены параметров
— с новым. Для `idempotent: false` повтор после определённого результата — новая команда с новым
`request_id` и подтверждением; после неразрешённой попытки — прежний id без подтверждения (адаптер
дедуплицирует). Если у устройства нет узла VmsMap или оно выключено — подсказка вместо кнопок.

## Шаги (каждый — отдельный коммит)

Ветка `device-integration/d4` от `master` (`7e1d73dd`). Чекбокс шага отмечается в
`docs/plans/device-integration-d4.md` сразу после его проверки, в том же коммите. Пуш и мерж —
только по просьбе пользователя; при мерже `../ta_install` не меняется.

Отклонение от правила «каждый шаг — отдельный коммит»: шаги 10–13 легли одним коммитом
(`de7cde52`). Страница устройств импортирует форму, хук состояний и панель команд, поэтому шаг 10
в таком виде отдельно не собирается; разделить их можно только искусственными заглушками.

- [x] **1. План в репозитории.** `docs/plans/device-integration-d4.md` (этот план), ссылка из
      раздела D4 в `docs/plans/device-integration.md` и строка в `docs/README.md`; поправить
      «`app_id` в браузер не уходит» (исключение — выбор экземпляра при создании);
      `docs/future_plans/36-...md` (убрать «D4: назначение экземпляра», обновить §reset и
      §`editable_on_update`, добавить универсальный discovery); новый
      [`37-device-history-retention.md`](37-device-history-retention.md) (просмотр истории удалённых устройств,
      retention/purge, жёсткое удаление, отсутствие tombstone удалённых id) и обе строки в
      `docs/future_plans/README.md`. Кода нет.
- [x] **2. VmsCfg: `ListIntegrationInstances`.** proto, `CfgServiceImpl`,
      `IntegrationRegistry.ListIntegrationInstancesAsync`, декларативный `builtin` в манифесте
      вместо «нет экземпляров», Postgres-тесты (все экземпляры, stale, неизвестная интеграция,
      интеграция без экземпляров не builtin).
- [x] **3. web_srv: экземпляры и назначение при создании.** `IntegrationInstanceDto`,
      `GET /api/integrations/{id}/instances`, `DeviceCreateRequest.InstanceAppId` → proto,
      комментарии, тест DTO/сериализации.
- [x] **4. Восстановление по id.** `CreateDeviceRequest.restore_device_id`, правила
      `DeviceIdentity.TryResolve`, `DeviceCreateRequest.RestoreDeviceId` в web_srv; тесты VmsCfg
      (server с id, uuid5 совпал/не совпал, кривой GUID, занятый id) и маппинга REST.
- [x] **5. web_srv: health интеграций.** `device_integration.proto` (Client),
      `IntegrationHealthProbe` (single-flight, лимит 4, дедлайн 5 с, `CheckedAt`) + агрегатор +
      `GET /api/integrations/{id}/health`, unit-тесты статусов
      `healthy/degraded/unavailable/builtin` и «обычная интеграция без экземпляров —
      `unavailable`».
- [x] **6. VmsMap: `GetDeviceNodes` + REST.** proto, `MapServiceImpl.Devices.cs`,
      `POST /api/map/objects/device-nodes`, тесты с Postgres и правами (найден, не найден, невидим,
      пакет > страницы).
- [x] **7. VmsMap: удаление без потери истории.** Миграция `0003_events_outlive_objects.sql`
      (FK у `events` и `alarms`), явное удаление открытых тревог в `MapDb.RemoveAsync` (общий путь
      удаления), фильтр `status <> 'closed'` в `ClearGenerationAsync`, `source_kind`/`source_id` в
      `DeviceEventTranslator.Props`, комментарии `MapDb.RemoveAsync` и `GetEventRequest`;
      Postgres-тесты: после удаления узла событие, `event_props` и закрытая тревога живы, живые
      состояния и открытая тревога удалены, повторное создание узла с тем же id возвращает журнал
      и закрытую тревогу, а новая тревога не блокируется `ux_alarms_open_dedup`.
- [x] **8. VmsMap: `ExecuteDeviceCommand`.** proto, контракт дедупликации в
      `proto/device_integration.proto` (окно ≥ 5 мин, адаптер без неё не объявляет команды),
      `IAdapterCommandClient`/Dapr-клиент, `DeviceCommandService` (проверки из таблицы, пустой
      `request_id` — 400), `control` для `NodeKind.Device` + тест, журнал `device_command`, тесты с
      фейками каталога/прав/адаптера + Postgres для узла и журнала; повтор после таймаута сохраняет
      `request_id` для адаптера.
- [x] **9. web_srv: endpoint команд.** `DeviceCommandsController`
      (`POST /api/devices/{id}/commands/{commandId}`, Authenticated + `[NoRights]`, права — в
      VmsMap), всегда непустой `requestId` (генерируется, если клиент опустил),
      `DeviceCommandResultDto`, дедлайн 320 с, тест валидации запроса.
- [x] **10. Frontend: страница устройств.** API-клиент, DTO, `DevicesAdminPanel` (список, фильтр,
      страницы, refresh, меню «+»), реестр деталей, `CameraDeviceDetail` + discovery-диалог,
      маршрут/навигация/wildcard, базовые i18n-ключи; vitest для `deviceRegistry` и `deviceStatus`.
- [x] **11. Frontend: универсальная форма.** `deviceForm.ts` + `DeviceFieldRow`,
      `GenericDeviceForm` (создание/правка, экземпляр, stale-подтверждение, восстановление по id,
      enable, delete с новым текстом, 409), i18n; vitest для конверсии/валидации. Неизвестный тип
      поля — только чтение с предупреждением. Если дескриптор вида исчез — предупреждение, только
      чтение, enable/delete доступны.
- [x] **12. Frontend: состояния VmsMap.** `getDeviceNodes` при загрузке страницы,
      `useDeviceStates` (`loadVisualStates` + `useMapLive`), точка в списке, чипы в детали;
      обновление при добавлении страницы.
- [x] **13. Frontend: команды.** `DeviceCommands` по `CommandDescriptor` (параметры тем же
      рендерером), `commandRetry.ts` с правилом `request_id` и подтверждением для
      `idempotent: false`, busy/счётчик секунд, результат/ошибка, блокировка при
      `enabled = false` и без узла VmsMap; представление `command` в журнале; i18n.
- [x] **14. Frontend: health и переводы.** Секция Health в `IntegrationsPanel` (статус, counts,
      `checkedAt`, ошибка), `builtin` без ошибки; `KindDetail` через `translateKey`; i18n.
- [x] **15. Финализация.** Тест ключей D4 и отсутствия сырых ключей, `docs/maps/control.md`
      (команды, право `control`, обязательная дедупликация адаптера, `idempotent`, журнал),
      `docs/maps/devices.md` (страница Devices, экземпляры, health, удаление/восстановление как
      ручное назначение id, история), `docs/maps/states-and-alarms.md` (журнал переживает узел),
      полная живая проверка ниже; пройти по чекбоксам плана и сверить их с кодом.

## Тесты

- `dotnet build dotnet/ta_vms.sln`.
- `VmsCfg.Tests` (с `VMS_CFG_TEST_DSN`): `ListIntegrationInstances` — все строки, stale, NOT_FOUND;
  restore — `server` с заданным id, `uuid5` совпал/не совпал, кривой GUID, занятый id.
- `web_srv.Tests`: агрегатор health (healthy/degraded/unavailable/builtin); обычная интеграция без
  экземпляров — `unavailable`, а не `builtin`; сериализация
  `DeviceDetailDto` без `appId` (существующий тест); валидация команды без `commandId`; маппинг
  `restoreDeviceId`.
- `VmsTestSensor.Tests` — без дублирования: существующие
  `ARepeatedRequestIdReturnsTheFirstResultWithoutTouchingState` и
  `ConcurrentRequestsWithTheSameRequestIdExecuteOnce` уже доказывают, что повтор с тем же
  `request_id` не выполняет действие второй раз и состояние остаётся от первого выполнения.
- `VmsMap.Tests` (с `VMS_MAP_TEST_DSN`): `GetDeviceNodes` — найден/не найден/невидим, пакет 500;
  удаление узла сохраняет `events`/`event_props` и закрытые тревоги, удаляет живые состояния и
  открытые тревоги; воссоздание узла возвращает журнал и закрытую тревогу, новая тревога с тем же
  `dedup_key` не падает на `ux_alarms_open_dedup`; `For(NodeKind.Device)` содержит `control`;
  `DeviceCommandService` — выключенное устройство, нет узла, нет права, неизвестная команда,
  stale-маршрут, таймаут, успешный вызов, событие `device_command` в журнале, пустой `request_id` —
  `INVALID_ARGUMENT`; повтор после 504 уходит в адаптер с **тем же** `request_id`, а журнал
  содержит две попытки с одним id и разными `param1` (`timeout`, затем `accepted`).
- Frontend: `npm test` — `deviceRegistry`, `deviceStatus`, `deviceForm`, `commandRetry` (сохранение
  id после 503/504, новый id после успеха, подтверждение для `idempotent: false`), `translateKey`,
  представление `device_command`; `npm run build`.

## Проверка вживую

Инфраструктура: `docker compose up -d postgres rabbitmq mediamtx db-init`, Keycloak :8080,
`scripts/dev-up.sh --build`; `docker compose --profile app --profile test up -d` для
`vmstestsensor` (или сервис через `.vscode`); при необходимости `--profile bacnet` + `bacnetsim`.

1. `Admin → Devices` — дефолтная админка; список камер, фильтр по виду, refresh, догрузка страниц.
2. Камера: создание через ONVIF-диалог из «+», строка открывает `CameraSetupPanel`, сохранение и
   удаление работают; `/admin/cameras?camera=...` по-прежнему ведёт в специализированный раздел.
3. Панель `fire_panel`: создание формой, правка `host` без рестарта адаптера, отключение/включение,
   удаление с предупреждением; `network_key`/`device_instance` на правке заблокированы.
4. `test_sensor`: универсальная форма; 0/1 экземпляр — выбора нет; при >1 форма требует выбор;
   stale-экземпляр требует галочку подтверждения; создание без выбора — 409.
5. Восстановление: удалить `test_sensor`, воссоздать с прежним id — новый id совпал, `device_node`
   тот же, старые события журнала снова видны; для `uuid5` неверный id — 400, занятый id — 409.
6. Удаление и история: удалить устройство с событиями и закрытой тревогой — строки `events`,
   `event_props` и закрытая запись `alarms` остались в БД, живые состояния и открытые тревоги
   исчезли; после восстановления с тем же id журнал и закрытая тревога видны снова.
7. Команды: `set_value` на `test_sensor` → `accepted`, состояние в детали меняется, в журнале
   `device_command` с пользователем и результатом; выключенное устройство — 409; остановленный
   адаптер — 503; повтор после 503/504 несёт тот же `requestId` (видно в DevTools), после успеха —
   новый. Отдельно — дедупликация: повторить `curl`-ом ту же команду с тем же `requestId`, но
   другим значением — вернётся результат первого выполнения, состояние не изменится; с новым
   `requestId` команда выполнится.
8. ACL: вкладка Rights на узле устройства предлагает `control` (после перезагрузки страницы —
   `actionsByKind` кешируется на сессию).
9. `Admin → Integrations`: версии, health `healthy`; остановить один из двух экземпляров —
   `degraded`, остановить оба — `unavailable`, страница не зависает; `camera` — «встроенная».
10. Состояние: у панели/сенсора в детали видны чипы VmsMap, в списке — точка; снимок без узла не
    ломает страницу.
11. Точечная Playwright-проверка (ad-hoc, не коммитится) тех же сценариев; `node tests/demo/gui/check_gui.cjs`
    не должен регрессировать.

## Документация и future_plans

- `docs/plans/device-integration.md` — раздел D4: ссылка на детальный план, решения и чекбоксы.
- `docs/future_plans/36-fire-panel-discovery-reset-nesting.md` — убрать D4-пункт про экземпляр;
  §reset: сквозной путь команд появился, у BACnet остаётся отсутствие `LifeSafetyOperation`;
  §`editable_on_update`: `bool` с умолчанием `false` делает опущенные поля (`host`, `port`, …)
  неизменяемыми по дескриптору; нужен `bool?`/явное «опущено = редактируемо» и серверная проверка,
  это меняет каноническую форму манифеста; в D4 GUI блокирует только `identity.fields`; добавить
  «Универсальный discovery для не-камерных видов».
- [`37-device-history-retention.md`](37-device-history-retention.md) — журнал и закрытые тревоги переживают узел,
  но: нет экранного просмотра истории удалённых устройств (запрос по `source_kind`/`source_id` и
  `alarms.object_id`), нет retention/purge и жёсткого удаления истории, не решён вопрос истории
  камер и старых гео-наблюдений; нет реестра/tombstone удалённых id, поэтому сервер не может
  проверить, что `restore_device_id` принадлежит удалённому устройству — это осознанно оставлено
  ручным назначением id.
- `docs/maps/control.md` — команды устройства: право `control`, порядок проверок, `request_id`,
  обязательная дедупликация адаптера по `(device_id, request_id)` ≥ 5 минут (адаптер без неё не
  объявляет команды), `idempotent`, таймауты цепочки, журнал.
- `docs/maps/devices.md` — `Admin → Devices`, назначение экземпляра, health, локальное удаление,
  восстановление по id (для `server` — ручное назначение id и предупреждение о связи с прежней
  историей), сохранение истории.
- `docs/maps/states-and-alarms.md` — журнал принадлежит устройству, а не строке дерева.
- `../ta_install` — изменений нет; при мерже ветки там ничего не создаётся.

## Вне D4

- Универсальный `Discover` и маршрутизация поиска при нескольких экземплярах (future_plans).
- Пересечение фактических `features` устройства с объявленными для видовых действий (PTZ,
  телеметрия и т. п.): у камеры это существующие вкладки, у не-камерных видов в D4 действий,
  кроме команд из дескриптора, нет.
- `ProbeDevice`, `GetObjects`, `ValidateConfig` из GUI.
- Размещение устройств и палитра карты (`device_placement`, `pendingNode`) — D5.
- Полная семантика `editable_on_update` (трёхзначное значение «опущено = редактируемо»,
  серверная проверка неизменяемых полей, смена канонической формы манифеста) — future_plans.
- Просмотр истории удалённых устройств, retention/purge и жёсткое удаление истории — 37.
- Восстановление камер этим путём (их id называет камерный API), восстановление прав и размещения.
- Два хвоста ревью D3 (согласование пожарных записей вне транзакции снимка; `Ensure` до захвата
  ключа устройства) — не трогаются.

## Риски

- Снятие FK у `events.object_id` и `alarms.object_id` меняет инвариант: осиротевшие строки не видны
  обычному журналу и ленте тревог (visibility идёт через `objects`), но `GetEventRequest` их отдаёт.
  Запросы не должны рассчитывать на FK; при воссоздании id история возвращается. Открытые тревоги
  удаляются явно, иначе частичный уникальный индекс заблокирует новую. Объём истории теперь растёт
  без очистки — 37.
- Восстановление с `server`-id — это ручное назначение id: администратор может связать новое
  устройство с прежним журналом произвольного id. Это и есть цель сценария, но проверить, что id
  действительно принадлежал удалённому устройству, сервер не может (tombstone не вводится —
  `future_plans/37`); единственная защита — предупреждение в UI и `AdminOnly`. Для `uuid5`
  несовпадение id отвергается.
- Дедупликация — обязанность адаптера: ядро сохраняет `request_id` и отвергает пустой, но не может
  проверить реализацию. Адаптер без дедупликации не должен объявлять команды; иначе повтор после
  потери ответа может выполнить действие дважды. В эталонном `VmsTestSensor` окно в памяти,
  поэтому перезапуск адаптера в окне повтора его обнуляет — неидемпотентные команды не повторяются
  автоматически.
- Новый канал web_srv/VmsMap → адаптер через Dapr: ошибки доставки дают 503 с текстом; клиенты
  кешируются по `app_id`; таймауты согласованы (300/305/320).
- `control` на устройствах меняет набор действий в ACL-редакторе; для вида без команд право
  существует, но не даёт действий — сервис проверяет объявленную команду.
- Клиентская валидация `pattern` не повторяет .NET-якоря `\A(?:...)\z`; `^(?:...)$` достаточно для
  манифестов D3, авторитет — сервер/адаптер.
- Масштаб: список страницами, `GetDeviceNodes` пакетом ≤500, никаких полных обходов;
  `loadVisualStates` — только для загруженных устройств.
