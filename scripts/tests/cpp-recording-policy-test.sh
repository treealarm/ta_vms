#!/usr/bin/env bash
# Pins the recording-policy precedence applied by video_srv (plan 47e §1 item 2). Reuses the
# configured video_srv/build tree (configure and build vms first).
#
#   scripts/tests/cpp-recording-policy-test.sh
set -euo pipefail

TA_VMS=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

VCP=${VCPKG_ROOT:-/mnt/wdblue/vcpkg}/installed/x64-linux
[[ -d $VCP/include ]] || VCP=/mnt/wdblue/vcpkg/installed/x64-linux
[[ -d $TA_VMS/video_srv/build ]] || { echo "FAIL: video_srv/build must exist (configure and build vms first)" >&2; exit 1; }

CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" \
  -c "$TA_VMS/video_srv/tests/recording_policy_test.cpp" -o "$WORK/recording_policy_test.o"

python3 - "$WORK" "$TA_VMS" "$VCP" <<'PY'
import re, shlex, subprocess, sys
work, root, vcp = sys.argv[1], sys.argv[2], sys.argv[3]
build = f"{root}/video_srv/build"
libs = re.search(r'^build vms: CXX_EXECUTABLE_LINKER__vms_Debug .*?\n((?:  .*\n)+)',
                 open(f"{build}/build.ninja").read(), re.M).group(1)
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', libs, re.M).group(1))
libs = [t for t in libs if not t.startswith('ta_roienc/') and not t.endswith('deployment_engines.cpp.o')]
objs = ['CMakeFiles/vms.dir/grpc_layer/proto_mapper.cpp.o',
        'CMakeFiles/vms.dir/vms_cfg.pb.cc.o',
        'CMakeFiles/vms.dir/vms_control.pb.cc.o']
cmd = ['g++', '-g', '-o', f'{work}/recording_policy_test', f'{work}/recording_policy_test.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

"$WORK/recording_policy_test"
