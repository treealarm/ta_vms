# 35 — Оставшиеся потребители `server-config-changed` для камер

**Найдено 2026-12-10** при планировании D1/D2 интеграции устройств
(`docs/plans/archive/device-integration-d1-d2.md`).

D1/D2 переводят на `device-config-changed` согласованный набор потребителей: VmsFs (только
конфигурация; runtime/расписание она по-прежнему читает из `server-config-changed`), VmsOnvif,
VmsMap и кэш ONVIF-маршрутизации web_srv. Ещё четыре потребителя остаются на
`server-config-changed`, потому что их области — видеоконвейер, PTZ и аналитика — явно вне границ
D1/D2:

- `video_srv/config_subscriber.cpp` — перезагружает камеры узла по `server_id`;
- `dotnet/video/VmsPtzTrackingSingleton/CameraConfigSubscriber.cs` — кэши маршрутизатора, калибровки,
  привязок и политик трекинга;
- `dotnet/video/VmsAnalyticsSingleton/AnalyticsWatchSubscriber.cs` — кэш сервера камеры и сверка
  аналитических наблюдений;
- `dotnet/video/VmsUtils/MediaMtxConfigSubscriber.cs` — кэш MediaMTX-путей по камере.

Пока они не переключены, камерная часть `server-config-changed` публикуется. Это не второй способ
конфигурирования новых видов: новые виды используют только `device-config-changed`.

## Что сделать

1. Для каждого из четырёх: подписка на `device-config-changed` с фильтром
   `kind=camera`/`integration=onvif`; `container_ids` — адресация, чтобы узловой потребитель
   отбрасывал чужое до похода в VmsCfg. Пустой `device_ids` — весь вид.
2. Отдельно сохранить runtime-сигналы: `schedule_active`, alarm/manual overrides, stream stats,
   arming (`camera-state-changed`) — они не двигают `config_revision` и не должны идти по
   `device-config-changed`. Для расписания нужен один явный runtime-канал (сегодня это
   `server-config-changed`), иначе video_srv и VmsFs перестанут видеть границы окон.
3. После переключения убрать камерные id из `server-config-changed`: тема остаётся для серверов,
   MediaMTX и runtime, но не для конфигурации камер. `cam-node-version` уже удалён в D1 в пользу
   `device-config-version`.
4. Проверки: сессии PTZ, маршрутизация аналитики, кэш MediaMTX, границы расписаний и живая
   перезагрузка video_srv — поведение не меняется; `fire_panel_bench.py all` и камерная страница
   зелёные.

Когда работа начнётся, этот файл удаляется или сокращается до того, что осталось.
