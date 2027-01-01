#!/usr/bin/env bash
# Stop barrier regression (plan 47d review card 08): a running edge import worker with an open
# segment and an empty ingest queue must not let the node confirm the assignment stop before the
# worker exits and VmsFs answers the final clip fact; a departed camera keeps its import ban and a
# late old-revision command creates no file.
#
#   scripts/tests/cpp-edge-import-stop-barrier-test.sh
set -euo pipefail

TA_VMS=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

VCP=${VCPKG_ROOT:-/mnt/wdblue/vcpkg}/installed/x64-linux
[[ -d $VCP/include ]] || VCP=/mnt/wdblue/vcpkg/installed/x64-linux
[[ -d $TA_VMS/video_srv/build ]] || { echo "FAIL: video_srv/build must exist (configure and build vms first)" >&2; exit 1; }
command -v ffmpeg >/dev/null || { echo "FAIL: ffmpeg is required to generate the replay source" >&2; exit 1; }

SOURCE="$WORK/source.h264"
ffmpeg -hide_banner -loglevel error -y \
  -f lavfi -i testsrc=size=160x120:rate=10:duration=1 \
  -c:v libx264 -pix_fmt yuv420p -g 10 -bf 0 -x264-params repeat-headers=1 -f h264 "$SOURCE"

CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/video_srv/tests/edge_import_stop_barrier_test.cpp" -o "$WORK/edge_import_stop_barrier_test.o"

python3 - "$WORK" "$TA_VMS" "$VCP" <<'PY'
import re, shlex, subprocess, sys
work, root, vcp = sys.argv[1], sys.argv[2], sys.argv[3]
build = f"{root}/video_srv/build"
ninja = open(f"{build}/build.ninja").read()
link = re.search(r'^build vms: CXX_EXECUTABLE_LINKER__vms_Debug (.*?) \| (.*?)\n((?:  .*\n)+)',
                 ninja, re.M)
objs = [t for t in shlex.split(link.group(1)) if not t.endswith('main.cpp.o')]
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', link.group(0), re.M).group(1))
cmd = ['g++', '-g', '-o', f'{work}/edge_import_stop_barrier_test',
       f'{work}/edge_import_stop_barrier_test.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

"$WORK/edge_import_stop_barrier_test" "$SOURCE"
