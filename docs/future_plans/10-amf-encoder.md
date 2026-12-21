# AMF — аппаратный кодировщик AMD на Windows

Найдено 2026-10-26 в `docs/future_plans/10-windows-hardware-encoders.md`; работа по Media
Foundation перенесена в [`docs/plans/archive/10-windows-hardware-encoders.md`](../plans/archive/10-windows-hardware-encoders.md),
а AMF остаётся здесь: **AMD-железа для проверки нет вовсе**, а писать непроверяемый аппаратный
бэкенд незачем.

Что известно: `h264_amf` принимает кадры D3D11, как NVENC; в vcpkg-порте ffmpeg есть фича `amf`,
но в `scripts/win/Setup-WindowsBuild.ps1` список портов —
`ffmpeg[gpl,x264,x265,opus,vpx,aom,openssl,nvcodec,qsv]`, фичи `amf` там нет, поэтому
Windows-сборка её не запрашивает (и после добавления порт придётся пересобирать).

Когда появится AMD-карта: `Engine::Amf` и D3D11-бэкенд по образцу `nvenc_engine.cpp` (адаптер с
vendor id `0x1002`), имена и регистрация в `engine_order.cpp` / `engine_common.cpp`, порядок
после NVENC, `is_hardware` в `video_srv`, проверка реального аппаратного открытия и выбора
адаптера при нескольких GPU (AMD + Intel).
