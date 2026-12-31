#!/usr/bin/env bash
# File-source regression for camera assignment revision changes (plan 47d review card 07):
# rev1 -> rev3 without an intermediate apply closes the old segment once with rev1 and starts
# rev3 segments even when the URL is unchanged. Requires the configured video_srv/build tree and
# ffmpeg (for the H.264 file source).
#
#   scripts/tests/cpp-assignment-tail-test.sh
set -euo pipefail

TA_VMS=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
VCP=${VCPKG_ROOT:-/mnt/wdblue/vcpkg}/installed/x64-linux
[[ -d $VCP/include ]] || VCP=/mnt/wdblue/vcpkg/installed/x64-linux
[[ -d $TA_VMS/video_srv/build ]] || fail "video_srv/build must exist (configure and build vms first)"
command -v ffmpeg >/dev/null || fail "ffmpeg is required to generate the file-source clip"

CLIP="$WORK/source.mp4"
ffmpeg -hide_banner -loglevel error -y \
  -f lavfi -i testsrc=size=160x120:rate=10:duration=2 \
  -c:v libx264 -pix_fmt yuv420p -g 10 -bf 0 -movflags +faststart "$CLIP"

CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/video_srv/tests/assignment_tail_test.cpp" -o "$WORK/assignment_tail_test.o"

PORT=$(python3 - <<'PY'
import socket
s = socket.socket(); s.bind(('127.0.0.1', 0)); print(s.getsockname()[1]); s.close()
PY
)

python3 - "$WORK" "$TA_VMS" "$VCP" <<'PY'
import re, shlex, subprocess, sys
work, root, vcp = sys.argv[1], sys.argv[2], sys.argv[3]
build = f"{root}/video_srv/build"
ninja = open(f"{build}/build.ninja").read()
link = re.search(r'^build vms: CXX_EXECUTABLE_LINKER__vms_Debug (.*?) \| (.*?)\n((?:  .*\n)+)',
                 ninja, re.M)
objs = [t for t in shlex.split(link.group(1)) if not t.endswith('main.cpp.o')]
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', link.group(0), re.M).group(1))
cmd = ['g++', '-g', '-o', f'{work}/assignment_tail_test', f'{work}/assignment_tail_test.o'] \
      + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

mkdir -p "$WORK/storage" "$WORK/logs"
VMS_LOG_PATH="$WORK/logs" "$WORK/assignment_tail_test" "$PORT" "$CLIP" "$WORK/storage"
