# TreeAlarm VMS

<p align="center">
  <img src="docs/images/video-wall.jpg" alt="A video wall of four cameras in synchronised playback, with the timeline of what each one recorded" width="100%">
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg?style=flat-square" alt="MIT"></a>
  <a href="https://treealarm.dev/"><img src="https://img.shields.io/badge/website-treealarm.dev-2e7d32?style=flat-square" alt="Website"></a>
  <a href="https://github.com/treealarm/ta_install"><img src="https://img.shields.io/badge/install-ta__install-2496ED?style=flat-square&logo=docker&logoColor=white" alt="Install"></a>
  <a href="https://github.com/sponsors/treealarm"><img src="https://img.shields.io/badge/sponsor-%E2%99%A5-ea4aaa?style=flat-square&logo=githubsponsors&logoColor=white" alt="Sponsor"></a>
</p>

**A video management system you can run yourself.** TreeAlarm VMS records, stores and plays back
video from IP cameras. It talks ONVIF and RTSP to the cameras, writes the archive as fragmented MP4,
streams live video to the browser over WebRTC, and runs OpenVINO detection on top. It is a set of
small services that come up together with one `docker compose up`, on your own hardware, with no
cloud account and no per-camera licence.

## What it does

- **Video walls with synchronised playback.** Several cameras on one screen and one playhead for all
  of them, over a timeline that shows exactly what was recorded. Each tile picks the stream that
  fits its size.
- **Recording on a schedule and on alarm.** Continuous or pre-alarm, with pre- and post-record
  windows, so the seconds before an event are kept too. When a camera's link drops, the gap is
  filled afterwards from the camera's own SD card.
- **Detection with a review gallery.** People, faces and vehicles, each event with crops, and boxes
  drawn over live video. Search by appearance finds the same person or vehicle across cameras.
- **Full ONVIF control.** Discovery, PTZ with presets, encoder and image settings, relays and digital
  inputs, device time and reboot.
- **PTZ auto-tracking.** Click an object and the camera keeps it in frame, or let it pick targets
  itself. A fixed camera can drive a PTZ through the map: the PTZ is aimed at where on the ground the
  fixed camera sees someone.
- **Maps and floor plans.** Cameras where they really stand, their fields of view, and live
  detections on the ground.
- **Archive re-compression.** Finished clips are re-encoded later with the detected objects kept
  sharp, so the archive takes less space while plates and faces stay readable.

The full list, with screenshots, is at [treealarm.dev](https://treealarm.dev/en/features/).

<p align="center">
  <img src="docs/images/maps-plan.jpg" alt="A floor plan with two cameras, the PTZ's field of view drawn on it, and its live picture beside the map" width="100%">
</p>

<table>
  <tr>
    <td width="50%"><img src="docs/images/camera-setup.jpg" alt="Camera setup: name, server, address and credentials, storage and recording schedules, with a live preview of both streams"></td>
    <td width="50%"><img src="docs/images/analytics.jpg" alt="Video analytics on a camera: the classes to detect, minimum confidence, sampling rate and how long recording continues after the last detection"></td>
  </tr>
</table>

## Install

Prebuilt images and one compose file; no source checkout is needed to run it:

```sh
git clone https://github.com/treealarm/ta_install
cd ta_install
docker compose --env-file .env up -d
```

The web interface comes up on port `5134`. [ta_install](https://github.com/treealarm/ta_install)
says which defaults to replace before a real deployment, and how to give the encoders an Intel
iGPU.

On Windows there is an installer that needs no Docker, without the analytics worker:
[ta_vms-setup-x64.exe](https://github.com/treealarm/ta_install/releases/latest/download/ta_vms-setup-x64.exe).
Every way to install is on the [releases page](https://github.com/treealarm/ta_install/releases).

## How it is built

Each service does one job and talks to the others over [Dapr](https://dapr.io/), with PostgreSQL
for state and RabbitMQ as the message bus.

| Part | What it does |
|---|---|
| `video_srv/` (C++20) | Pulls RTSP from the cameras, writes the archive, transcodes HEVC to H.264 for browsers |
| `dotnet/web/web_srv.Server` | The gateway the browser talks to: REST, WebRTC (WHEP) and archive HLS |
| `dotnet/web/web_srv.client` | The web interface (React, TypeScript, Vite) |
| `dotnet/core/VmsCfg` | Every piece of configuration: cameras, storages, profiles, maps |
| `dotnet/video/VmsFs` | The archive on disk: clips, retention, filling gaps from camera SD cards |
| `dotnet/integrations/VmsOnvif`, `VmsOnvifActors` | ONVIF: discovery, events, PTZ, device settings |
| `dotnet/video/VmsPtzTrackingSingleton` | PTZ tracking and aiming one camera from another through the map |
| `dotnet/video/VmsAnalyticsSingleton` | Hands cameras to the analytics workers and keeps their detections |
| `roitrc/` (C++) | Re-compresses finished clips, keeping detected objects sharp |
| `dotnet/video/VmsUtils`, `VmsLogger`, `VmsSingleton` | MediaMTX control, logs, system-wide jobs |

Live video reaches the browser through [MediaMTX](https://github.com/bluenviron/mediamtx). Detection
runs in a separate worker, [video_a](https://github.com/treealarm/video_a).

## Building from source

Development runs on Linux with Docker, the .NET 10 SDK, Node.js, and GCC 13 or newer with vcpkg
for the C++ services; [docs/windows-build.md](docs/windows-build.md) covers Windows.
[docs/docker-bringup.md](docs/docker-bringup.md) is the runbook for building the images and
bringing the stack up, and the debug configurations in `.vscode/` start every service under the
debugger at once.

The hardware encoding library is a submodule, `roitrc/ta_roienc`
([roi_transcode](https://github.com/treealarm/roi_transcode)), so clone with `--recursive` or run
`git submodule update --init --recursive`. Without it everything still builds, with a CMake
warning: `video_srv` re-encodes HEVC for WebRTC viewers on the CPU instead of the GPU, and the
`roitrc` clip re-compression service is skipped.

## Testing without cameras

[OnvifSim](https://github.com/treealarm/OnvifSim) simulates ONVIF cameras, fixed and PTZ, looking at
a 3D world. `tests/onvifsim` uses it as a bench for the PTZ calibration and aiming: it hangs the
cameras every way real ones are hung (upside down, leaning, axes counted backwards) and measures
where the head really points against the simulator's ground truth.

The same cameras stand in the optional demo world: with `DEMO_CONFIG=umd-datacenter`, or with
**Install demo** at the foot of Admin → Deployment, a fresh installation is filled with a fictional
data centre — a campus map, the first floor as a plan, the racks and switches drawn as a diagram
family, two master/slave camera pairs and a camera on a car — that closes the loop between
configuration, the map and an alarm. Without the simulator the world installs without cameras and
says which ones it is missing. See [docs/maps/demo.md](docs/maps/demo.md).

Whatever the demo seeds, an administrator can build from the GUI: `tests/demo/gui` assembles an
equivalent world through the browser, compares its configuration with the demo's own and exercises
it on the simulator ([tests/demo/gui/README.md](tests/demo/gui/README.md)).

## Related repositories

| Repository | |
|---|---|
| [ta_install](https://github.com/treealarm/ta_install) | The product: prebuilt images and the compose file |
| [video_a](https://github.com/treealarm/video_a) | The detection worker (OpenVINO) |
| [OnvifSim](https://github.com/treealarm/OnvifSim) | ONVIF camera simulator, used to test PTZ without hardware |
| [OnvifLib](https://github.com/treealarm/OnvifLib) | The ONVIF client library the services use, taken as the `OnvifLib` NuGet package |
| [roi_transcode](https://github.com/treealarm/roi_transcode) | The hardware video encoding library, the `roitrc/ta_roienc` submodule |

## Support the project

TreeAlarm VMS is free. If it is useful to you, [sponsoring it on GitHub](https://github.com/sponsors/treealarm)
helps keep it going. Bug reports and feature requests are welcome in
[Issues](https://github.com/treealarm/ta_vms/issues).

## License

[MIT](LICENSE). The images bundle third-party software under its own licences, among them FFmpeg,
which in these builds includes GPL-licensed encoders. The analytics worker,
[video_a](https://github.com/treealarm/video_a), is AGPL-3.0, because the YOLO models it runs are.
