# 40 — VmsOnvif на контракте `DeviceIntegration`

**Найдено 2026-12-12** при D6 (`docs/plans/archive/device-integration-d6.md`).

D0–D5 перевели на контракт реестр устройств, карту и два адаптера: `VmsBacnet` и синтетический
`VmsTestSensor`. Контрактные тесты `VmsIntegration.Testing.AdapterContractTests` покрывают оба и
адаптер, сгенерированный шаблоном. `VmsOnvif` в этом наборе нет: камера по-прежнему живёт на
камерном пути (`CameraConfigService`, `server-config-changed`/`device-config-changed`,
`camera_setup`, собственный `VmsOnvif`-опросник), а встроенный манифест `onvif`/`camera` лежит в
VmsCfg без зарегистрированного экземпляра.

Это осознанно оставлено вне D6: критерий готовности вехи — шаблон, стенд, документы и ревью, а не
перевод камеры. Но расхождение нужно держать в виду: главный план говорит, что capabilities камеры
появятся «вместе с переходом `VmsOnvif` на `DeviceIntegration`», и без этого пункта контрактные
тесты для `VmsOnvif` из проверки D6 недостижимы.

## Что сделать

1. **Регистрация экземпляра.** `VmsOnvif` регистрирует `(onvif, vmsonvif-<node>)` через
   `RegisterIntegration`/`Heartbeat`, как это делают VmsBacnet и VmsTestSensor. `app_id` — узел
   (реплики одного узла делят его); встроенный манифест камеры в VmsCfg заменяется каноническим
   манифестом живой регистрации.
2. **Манифест `onvif`/`camera`.** `container: server`, `connection_loss_state: DISCONNECTED`,
   `identity: caller`, `config_storage: typed`, части `digital_input`/`relay`; capabilities
   `ptz`, `video_stream`, возможно `analytics`/`discovery` — по мере реализации обработчиков;
   `features` — базовый набор.
3. **`DeviceIntegration` в VmsOnvif.** `ValidateConfig`, `ProbeDevice`, `GetObjects`,
   `ExecuteCommand` (если объявляются команды), `Health`; `Discover` — только при capability
   `discovery`. Видеопотоки, PTZ, ONVIF-подписки и I/O остаются в камерном конвейере: контракт
   описывает внешнюю сторону устройства, а не переписывает его предметную начинку.
4. **Контрактные тесты.** `VmsOnvifContractTests : AdapterContractTests` с фейковым Cfg и
   динамическим портом, как у VmsBacnet/VmsTestSensor; плюс существующие камерные тесты.
5. **Проверка.** `ListDeviceKinds` отдаёт `camera` из живой регистрации, Admin → Integrations
   показывает экземпляры и health, камерная страница, архив, PTZ и стенд `all` не регрессируют.
6. **Документы.** `docs/maps/devices.md`/`docs/maps/states-and-alarms.md` — убрать оговорку, что
   `VmsOnvif` ещё не на контракте; главный план — отметить переход.

Не входит: перенос видеоконвейера, архивов, PTZ и аналитики в контракт; смена формата
`camera_setup`; удаление камерных RPC, которые ещё читают VmsFs/video_srv.
