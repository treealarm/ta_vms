#!/usr/bin/env bash
# Live check of the video_srv Node write gate (plan 47d §3): real cfg_client and
# config_subscriber against a fake local CfgService. Requires the configured video_srv/build tree
# (configure and build vms first).
#
#   scripts/tests/cpp-node-write-gate-test.sh
set -euo pipefail

TA_VMS=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

VCP=${VCPKG_ROOT:-/mnt/wdblue/vcpkg}/installed/x64-linux
[[ -d $VCP/include ]] || VCP=/mnt/wdblue/vcpkg/installed/x64-linux
[[ -d $TA_VMS/video_srv/build ]] || { echo "FAIL: video_srv/build must exist (configure and build vms first)" >&2; exit 1; }

CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/video_srv/tests/node_write_gate_test.cpp" -o "$WORK/node_write_gate_test.o"

python3 - "$WORK" "$TA_VMS" "$VCP" <<'PY'
import re, shlex, subprocess, sys
work, root, vcp = sys.argv[1], sys.argv[2], sys.argv[3]
build = f"{root}/video_srv/build"
libs = re.search(r'^build vms: CXX_EXECUTABLE_LINKER__vms_Debug .*?\n((?:  .*\n)+)',
                 open(f"{build}/build.ninja").read(), re.M).group(1)
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', libs, re.M).group(1))
libs = [t for t in libs if not t.startswith('ta_roienc/') and not t.endswith('deployment_engines.cpp.o')]
objs = ['CMakeFiles/vms.dir/config_subscriber.cpp.o',
        'CMakeFiles/vms.dir/grpc_layer/cfg_client.cpp.o',
        'CMakeFiles/vms.dir/grpc_layer/proto_mapper.cpp.o',
        'CMakeFiles/vms.dir/grpc_layer/camera_control_service.cpp.o',
        'CMakeFiles/vms.dir/vms_control.pb.cc.o',
        'CMakeFiles/vms.dir/vms_control.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/grpc_layer/fs_client.cpp.o',
        'CMakeFiles/vms.dir/grpc_layer/state_store_client.cpp.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/dapr.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/dapr.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/file_system/recording_storage.cpp.o',
        'CMakeFiles/vms.dir/logger/logger.cpp.o',
        'CMakeFiles/vms.dir/vms_cfg.pb.cc.o',
        'CMakeFiles/vms.dir/vms_cfg.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/vms_fs.pb.cc.o',
        'CMakeFiles/vms.dir/vms_fs.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/logger.pb.cc.o',
        'CMakeFiles/vms.dir/logger.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/appcallback.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/appcallback.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/common/v1/common.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/common/v1/common.grpc.pb.cc.o']
cmd = ['g++', '-g', '-o', f'{work}/node_write_gate_test', f'{work}/node_write_gate_test.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

"$WORK/node_write_gate_test"
