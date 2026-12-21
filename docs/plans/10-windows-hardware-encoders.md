# 10 — Аппаратное кодирование на Windows без NVIDIA

Перенесено из `docs/future_plans/10-windows-hardware-encoders.md` 2026-12-21. Ветка
`media-foundation-encoder` в `ta_vms` и в сабмодуле `roitrc/ta_roienc`.

QSV через D3D11 для Intel уже сделан и проверен на UHD 770 (один и восемь потоков, 1080p25 HEVC →
H.264; на 192.168.1.82 Ivy Bridge он корректно отказывается). Осталось два направления: Media
Foundation как универсальный бэкенд и AMF для AMD. AMF без AMD-железа проверить нечем, поэтому
он остаётся в `docs/future_plans/`; эта работа — про Media Foundation.

## Что делаем: бэкенд Media Foundation (`h264_mf`)

- [x] **Проверить, что `h264_mf` действительно есть в поставляемой Windows-сборке FFmpeg.**
      vcpkg-порт ffmpeg на закреплённом коммите всегда включает `--enable-mediafoundation` на
      Windows (отдельной фичи у порта нет), но кодировщик должен оказаться в `avcodec` DLL, а
      не только в configure. Проверено 2026-12-21 на 192.168.1.100: в
      `C:\Program Files\TreeAlarm VMS\vms\avcodec-63.dll` есть `h264_mf` и `hevc_mf`.
- [ ] **Новый движок `MediaFoundation` в `ta_roienc`** рядом с `nvenc_engine.cpp` /
      `vaapi_engine.cpp`:
  - `Engine::MediaFoundation` в `include/ta_roienc/engine_order.h`;
  - имя в `engine_name`, `kNamedEngines`, `kAutoOrder` в `src/runtime/engine_order.cpp`
    (после `Nvenc`, до программных);
  - регистрация в `RegisterFfmpegEngines` (`src/engine/common/engine_common.cpp`);
  - исходник в `roitrc/ta_roienc/CMakeLists.txt`.
- [ ] **Явно включать аппаратный режим.** У `h264_mf` опция `hw_encoding` по умолчанию 0
      (`mfenc.c`: программный MFT). Без `hw_encoding=1` кодировщик открывается и работает на
      процессоре — движок обязан выставлять `hw_encoding=1` и считать отказом
      (`DeviceUnavailable`), если аппаратный MFT не открылся или не может принимать кадры.
- [ ] **D3D11 и проверка реального GPU.** `mfenc.c` принимает `AV_PIX_FMT_D3D11` и берёт
      устройство из `frame->hw_frames_ctx` (сбрасывая DXGI device manager на него). Пометка
      `is_hardware()` в `video_srv` должна быть правдой: проверить, что MFT действительно
      аппаратный (не программный), какой адаптер он выбирает при нескольких GPU и совпадает ли
      он с D3D11-устройством, которое получает декодер, и что кадры не уходят в системную
      память (как в `transcode_device_test`).
- [ ] **Порядок и `is_hardware` в `video_srv`** (`writer/processors/hw_transcode_processor.cpp`):
      `MediaFoundation` после `IntelOneVpl` в `choice.selection.preferred` (NVENC и QSV умеют
      ROI, MF — нет), в `is_hardware`.
- [ ] **Тесты в `roitrc/ta_roienc`:** добавить в `transcode_device_test` сценарий HEVC Main →
      H.264 (сейчас тест только H.264 → H.264), проверить порядок кадров и
      `frames_uploaded == 0` / `frames_converted == 0`; подключить `Engine::MediaFoundation`.
      На машине без подходящего MFT тест пропускает движок с причиной.
- [ ] **Стенд:**
  - 192.168.1.100 (i5-750, GTX 1050 Ti): замеры `h264_mf` против NVENC на живом 1080p25
    HEVC→H.264 — задержка, загрузка CPU/GPU, удержание битрейта (rate control), один и
    несколько потоков; проверить, что MFT аппаратный.
  - 192.168.1.82 (Ivy Bridge, HD 2500): может ли MF дойти до legacy Intel MFT, где libvpl не
    нашёл runtime у QSV; проверить корректный отказ, если нет.
- [ ] **Документация:** `docs/architecture/roi-encoder-boundary.md` (порядок движков и
      Windows-путь), `../ta_install/windows/FINDINGS.md` по итогам замеров, запись в
      `docs/future_plans/` про AMF (без изменений) и `future_plans/README.md`.

## Вне этой работы

- **AMF (AMD)** — в `docs/future_plans/`, пока нет AMD-железа для проверки. Когда возьмутся:
  к `Setup-WindowsBuild.ps1` нужна фича `amf` у `ffmpeg` (сейчас
  `ffmpeg[gpl,x264,x265,opus,vpx,aom,openssl,nvcodec,qsv]`) и пересборка порта;
  `Engine::Amf`, D3D11 на адаптере `0x1002` (по образцу `nvenc_engine.cpp`), порядок после
  NVENC.
- **`transcode_device_test` на Windows с QSV** — на текущих стендах негде: 192.168.1.82 — Ivy
  Bridge без oneVPL runtime, 192.168.1.100 — без Intel GPU. Оставить как известный непроверенный
  пункт.
- **HEVC на QSV** открывается, но ничего не кодирует на Linux; `vms` кодирует только H.264.
- **Windows CI для C++-тестов `ta_roienc`:** `video_srv/CMakeLists.txt` выключает
  `TA_ROIENC_BUILD_TESTS`, а `windows.yml` C++-тесты не запускает; на раннере без GPU
  аппаратные тесты всё равно пропускаются, поэтому не обязательно.
