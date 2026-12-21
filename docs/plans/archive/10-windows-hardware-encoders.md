# 10 — Аппаратное кодирование на Windows без NVIDIA

**Начат 2026-12-21. Закрыт 2026-12-21.** Перенесено из
`docs/future_plans/10-windows-hardware-encoders.md` 2026-12-21. Ветки `media-foundation-encoder`
и `media-foundation-intel-mft` в `ta_vms`, в сабмодуле `roitrc/ta_roienc` и в `../ta_install`
(запись замеров в `windows/FINDINGS.md`); обе смержены в `master`/`main` 2026-12-21.

Состояние на 2026-12-21: движок, тесты, Windows CI, стенд 192.168.1.100 и стенд 192.168.1.82
сделаны; ветки смержены.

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
- [x] **Новый движок `MediaFoundation` в `ta_roienc`** рядом с `nvenc_engine.cpp` /
      `vaapi_engine.cpp` (`src/engine/ffmpeg/media_foundation_engine.cpp`):
  - `Engine::MediaFoundation` в `include/ta_roienc/engine_order.h`;
  - имя `"mediafoundation"` в `engine_name`, `kNamedEngines`, `kAutoOrder` в
    `src/runtime/engine_order.cpp` (после `Nvenc`, до программных);
  - регистрация в `RegisterFfmpegEngines` (`src/engine/common/engine_common.cpp`);
  - исходник в `roitrc/ta_roienc/CMakeLists.txt`;
  - скорость/качество через `compression_level` из `Effort`
    (`media_foundation_quality_vs_speed` в `src/runtime/effort.cpp`).
- [x] **Явно включать аппаратный режим.** У `h264_mf` опция `hw_encoding` по умолчанию 0
      (`mfenc.c`: программный MFT). Движок выставляет `hw_encoding=1`; с ним libavcodec
      перечисляет только `MFT_ENUM_FLAG_HARDWARE` и требует async-разблокировки, так что
      программный MFT не выбирается вовсе. Нет аппаратного MFT или он не открылся —
      `avcodec_open2` падает и `Configure` отвечает `DeviceUnavailable`. MFT, который открылся,
      но не кодирует, отсекает `NeedsProbe()` (один кадр) — движок отклоняется в цепочке.
- [x] **D3D11 и проверка реального GPU.** Движок открывает D3D11VA-устройство (без vendor id:
      MFT — тот, что перечисляет система), кадры — `AV_PIX_FMT_D3D11` из его пула (`pool = 0`,
      как у NVENC); декодер получает то же устройство. Проверено 2026-12-21 на 192.168.1.100
      (GTX 1050 Ti): `transcode_device_test` пишет `MFT name: 'NVIDIA H.264 Encoder MFT'` и
      проходит H.264 → H.264 и HEVC Main → H.264 с `decoded on 'd3d11va'`, 0 uploaded,
      0 converted, 30 pictures right. Выбор адаптера при нескольких GPU на стендах не
      проверить (на .100 одна карта, на .82 одна iGPU) — остаётся непроверенным.
- [x] **Порядок и `is_hardware` в `video_srv`** (`writer/processors/hw_transcode_processor.cpp`):
      `MediaFoundation` после `IntelOneVpl` в `choice.selection.preferred` (Vaapi, Nvenc,
      IntelOneVpl, MediaFoundation) и в `is_hardware`.
- [x] **Тесты в `roitrc/ta_roienc`:** `transcode_device_test` теперь гоняет H.264 → H.264 и
      HEVC Main → H.264 на `qsv`, `vaapi`, `nvenc`, `mediafoundation`, проверяет порядок кадров
      (по картинке) и `frames_uploaded == 0` / `frames_converted == 0`; HEVC-поток делает
      `sample_stream::annex_b_hevc` через x265. На машине без подходящего MFT/адаптера движок
      пропускается с причиной. `windows.yml` теперь собирает `transcode_device_test` отдельным
      деревом, запускает его на раннере (все аппаратные движки там skip: нет D3D11-адаптера) и
      на не-master отдаёт артефактом `ta_roienc-windows-tests`; на 192.168.1.100 все четыре
      аппаратные строки (`nvenc`/`mediafoundation` × H.264/HEVC) прошли.
      Попутно: `windows.yml` падал с 2026-12-18 на конфигурации — в `Setup-WindowsBuild.ps1` не
      было порта `nlohmann-json`; добавлен.
- [ ] **Стенд:**
  - [x] 192.168.1.100 (i5-750, GTX 1050 Ti): замеры `h264_mf` против NVENC на живом 1080p25
    HEVC→H.264 (4 Мбит/с testsrc2, `transcode_hevc`, один headless-Chrome зритель на
    поток, CPU/GPU за 60 с): одиночный поток — vms 4.0 % против 5.5 % ядра, GPU enc/dec
    10 %/7 % против 10 %/8 %, битрейт 3.87–3.95 против 3.98–4.12 Мбит/с при цели 3.888,
    jitter 11–14 против 12–13 мс, потерь нет; 4 потока — vms 22.5 % против 21.0 %,
    GPU enc/dec 39 %/31 % против 36 %/30 %, каждый поток 26–27 fps против 24–25,
    битрейт 4.04–4.15 против 3.83–4.10 Мбит/с, jitter 10–18 против 19–27 мс, потерь нет.
    MFT точно аппаратный (`NVIDIA H.264 Encoder MFT`), `VMS_VIDEO_ENCODER=mediafoundation`
    даёт `decoding on d3d11va, encoding on 'h264_mf (Media Foundation, no regions)'`.
    Подробности — в `../ta_install/windows/FINDINGS.md`.
  - [x] 192.168.1.82 (Ivy Bridge, HD 2500): MF доходит до legacy Intel MFT
    `Intel® Quick Sync Video H.264 Encoder MFT` (Intel Media SDK 6.15.6.2): H.264 → H.264
    декодируется на `d3d11va` и кодируется с 0 uploaded / 0 converted, 30 из 30 картинок
    (100 прогонов `transcode_device_test` подряд без сбоя). HEVC Main → H.264: у HD 2500 нет
    аппаратного HEVC-декодера, декодер уходит на CPU, 30 uploaded / 30 converted, 30 из 30
    картинок; тест теперь показывает эту строку как skip с причиной, а не FAIL (zero-copy пути
    без аппаратного декодера нет, но кодировщик работает). По дороге найдены и исправлены две
    ошибки в `ta_roienc` (ветка `media-foundation-intel-mft`): асинхронный MFT читал текстуру
    после того, как `mfenc` отпускал AVFrame (кадр теперь держится до его пакета), и чтение MFT
    не было упорядочено с асинхронной записью декодера в D3D11 — на переиспользованной
    поверхности MFT иногда кодировал кадр, который был в ней 4 кадра назад (перед подачей в MFT
    теперь ждётся event query на общем D3D11-контексте). Исправлен и отчёт декодера: при откате
    с `d3d11va` на CPU он больше не называет себя аппаратным. `vms` с этой сборки выбирает
    `h264_mf` на порядке по умолчанию (`vaapi -> nvenc -> qsv -> mediafoundation`): на живом
    1080p25 HEVC 4 Мбит/с с `transcode_hevc` в логе
    `decoding on the CPU, encoding on 'h264_mf (Media Foundation, no regions)'`, MediaMTX отдаёт
    H.264 1920x1080 25 fps. Подробности — в `../ta_install/windows/FINDINGS.md`.
- [x] **Документация:** `docs/architecture/roi-encoder-boundary.md` (порядок движков и
      Windows-путь), `../ta_install/windows/FINDINGS.md` по итогам замеров; AMF не делался
      (AMD-железа нет; Media Foundation покрывает карты AMD своим MFT).

## Вне этой работы

- **AMF (AMD)** — не планируется: AMD-железа для проверки нет, а карты AMD покрывает
  Media Foundation через их собственный аппаратный MFT. Файл `future_plans/10-amf-encoder.md`
  удалён 2026-12-21 по решению оператора. Если когда-нибудь понадобится AMF-специфичный путь:
  к `Setup-WindowsBuild.ps1` нужна фича `amf` у `ffmpeg` (сейчас
  `ffmpeg[gpl,x264,x265,opus,vpx,aom,openssl,nvcodec,qsv]`) и пересборка порта;
  `Engine::Amf`, D3D11 на адаптере `0x1002` (по образцу `nvenc_engine.cpp`), порядок после
  NVENC.
- **`transcode_device_test` на Windows с QSV** — на текущих стендах негде: 192.168.1.82 — Ivy
  Bridge без oneVPL runtime, 192.168.1.100 — без Intel GPU. Оставить как известный непроверенный
  пункт.
- **HEVC на QSV** открывается, но ничего не кодирует на Linux; `vms` кодирует только H.264.
- **Выбор адаптера Media Foundation при нескольких GPU** — не проверен: на стендах по одной
  карте (.100 — GTX 1050 Ti, .82 — одна iGPU). MFT выбирает система; явного выбора адаптера в
  движке нет.
