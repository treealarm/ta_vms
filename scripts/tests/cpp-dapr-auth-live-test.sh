#!/usr/bin/env bash
# Live check of the C++ Dapr token boundary: real video_srv/grpc_layer clients (state, pub/sub,
# invocation) and roitrc's publisher through real daprd sidecars, plus gRPC app callbacks with and
# without APP_API_TOKEN. Reuses the configured video_srv/build and roitrc/build trees.
#
#   scripts/tests/cpp-dapr-auth-live-test.sh
set -euo pipefail

TA_VMS=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PIDS=()
cleanup() {
  for pid in "${PIDS[@]:-}"; do kill "$pid" >/dev/null 2>&1 || true; done
  for pid in "${PIDS[@]:-}"; do wait "$pid" >/dev/null 2>&1 || true; done
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

VCP=${VCPKG_ROOT:-/mnt/wdblue/vcpkg}/installed/x64-linux
[[ -d $VCP/include ]] || VCP=/mnt/wdblue/vcpkg/installed/x64-linux
DAPRD=$(command -v daprd || true)
[[ -n $DAPRD ]] || DAPRD="$HOME/.dapr/bin/daprd"
[[ -x $DAPRD ]] || fail "daprd not found"
[[ -d $TA_VMS/video_srv/build && -d $TA_VMS/roitrc/build ]] \
  || fail "video_srv/build and roitrc/build must exist (configure and build vms and roitrc first)"

# Build the test clients from the real source files, reusing the already compiled proto objects.
CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/video_srv/tests/dapr_auth_live_test.cpp" -o "$WORK/vms_test.o"
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/roitrc/service" -I "$TA_VMS/roitrc/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/roitrc/tests/dapr_publisher_live_test.cpp" -o "$WORK/roi_test.o"
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/roitrc/service" -I "$TA_VMS/roitrc/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/roitrc/service/grpc/dapr_publisher.cpp" -o "$WORK/roi_pub.o"

python3 - "$WORK" "$TA_VMS" "$VCP" <<'PY'
import re, shlex, subprocess, sys
work, root, vcp = sys.argv[1], sys.argv[2], sys.argv[3]
build = f"{root}/video_srv/build"
libs = re.search(r'^build vms: CXX_EXECUTABLE_LINKER__vms_Debug .*?\n((?:  .*\n)+)',
                 open(f"{build}/build.ninja").read(), re.M).group(1)
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', libs, re.M).group(1))
libs = [t for t in libs if not t.startswith('ta_roienc/') and not t.endswith('deployment_engines.cpp.o')]
objs = ['CMakeFiles/vms.dir/grpc_layer/dapr_publisher.cpp.o',
        'CMakeFiles/vms.dir/grpc_layer/state_store_client.cpp.o',
        'CMakeFiles/vms.dir/grpc_layer/cfg_client.cpp.o',
        'CMakeFiles/vms.dir/logger/logger.cpp.o',
        'CMakeFiles/vms.dir/logger.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/dapr.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/dapr.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/appcallback.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/runtime/v1/appcallback.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/common/v1/common.pb.cc.o',
        'CMakeFiles/vms.dir/dapr/proto/common/v1/common.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/vms_cfg.pb.cc.o',
        'CMakeFiles/vms.dir/vms_cfg.grpc.pb.cc.o']
cmd = ['g++', '-g', '-o', f'{work}/dapr_auth_live_test', f'{work}/vms_test.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)

build = f"{root}/roitrc/build"
libs = re.search(r'^build roitrc: CXX_EXECUTABLE_LINKER__roitrc_Debug .*?\n((?:  .*\n)+)',
                 open(f"{build}/build.ninja").read(), re.M).group(1)
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', libs, re.M).group(1))
libs = [t for t in libs if not t.startswith('ta_roienc/') and not t.endswith('deployment_engines.cpp.o')]
objs = ['CMakeFiles/roitrc.dir/dapr/dapr_runtime.pb.cc.o',
        'CMakeFiles/roitrc.dir/dapr/dapr_runtime.grpc.pb.cc.o']
cmd = ['g++', '-g', '-o', f'{work}/roi_dapr_publisher_test', f'{work}/roi_test.o', f'{work}/roi_pub.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

free_port() {
  python3 - <<'PY'
import socket
s = socket.socket(); s.bind(('127.0.0.1', 0)); print(s.getsockname()[1]); s.close()
PY
}

mkdir -p "$WORK/comp"
cat > "$WORK/comp/state.yaml" <<'EOF'
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: statestore
spec:
  type: state.in-memory
  version: v1
EOF
cat > "$WORK/comp/pubsub.yaml" <<'EOF'
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: orderpubsub
spec:
  type: pubsub.in-memory
  version: v1
EOF

APP_PORT=$(free_port); HTTP=$(free_port); GRPC=$(free_port); INTERNAL=$(free_port); METRICS=$(free_port)
REC="$WORK/record.txt"
APP_PORT=$APP_PORT APP_API_TOKEN=app-token PUBSUB_NAME=orderpubsub PROBE_TOPIC=probe-topic \
  RECORD_FILE=$REC "$WORK/dapr_auth_live_test" server > "$WORK/server.log" 2>&1 &
PIDS+=("$!")
sleep 0.5
DAPR_API_TOKEN=dapr-token APP_API_TOKEN=app-token DAPR_HOST_IP=127.0.0.1 "$DAPRD" \
  --app-id vms --app-port "$APP_PORT" --app-protocol grpc \
  --dapr-http-port "$HTTP" --dapr-grpc-port "$GRPC" --dapr-internal-grpc-port "$INTERNAL" \
  --dapr-internal-grpc-listen-address 127.0.0.1 --dapr-listen-addresses 127.0.0.1 \
  --metrics-port "$METRICS" --metrics-listen-address 127.0.0.1 \
  --resources-path "$WORK/comp" --log-level warn > "$WORK/daprd.log" 2>&1 &
PIDS+=("$!")
ready=0
for _ in $(seq 1 60); do
  if curl -fsS -H 'dapr-api-token: dapr-token' "http://127.0.0.1:$HTTP/v1.0/healthz/outbound" >/dev/null 2>&1; then
    ready=1; break
  fi
  sleep 0.5
done
[[ $ready == 1 ]] || { tail -40 "$WORK/daprd.log" >&2 || true; fail "daprd did not start"; }
ok "daprd ready with DAPR_API_TOKEN/APP_API_TOKEN"

CLIENT_ENV=(DAPR_GRPC_PORT=$GRPC DAPR_API_TOKEN=dapr-token APP_ID=vms DAPR_CFG_APP_ID=vms
  DAPR_STATE_STORE_NAME=statestore PUBSUB_NAME=orderpubsub PROBE_TOPIC=probe-topic)
env "${CLIENT_ENV[@]}" "$WORK/dapr_auth_live_test" client \
  || fail "video_srv C++ clients were refused by the sidecar/callback"
ok "video_srv state, pub/sub and invocation carried tokens"
env DAPR_GRPC_PORT=$GRPC DAPR_API_TOKEN=dapr-token PUBSUB_NAME=orderpubsub \
  "$WORK/roi_dapr_publisher_test" publish probe-topic cpp-roi-event \
  || fail "roitrc publisher was refused"
ok "roitrc publisher carried DAPR_API_TOKEN"

for _ in $(seq 1 30); do
  grep -q 'cpp-vms-event' "$REC" 2>/dev/null && grep -q 'cpp-roi-event' "$REC" 2>/dev/null && break
  sleep 0.3
done
grep -q 'event:"cpp-vms-event"' "$REC" || fail "video_srv pub/sub event did not reach the app callback: $(cat "$REC")"
grep -q 'event:"cpp-roi-event"' "$REC" || fail "roitrc event did not reach the app callback: $(cat "$REC")"
grep -q 'list-devices-ok' "$REC" || fail "gRPC invocation callback was not reached with the app token"
! grep -q 'denied-' "$REC" || fail "a callback without the app token reached the app"
ok "gRPC topic callbacks and invocation carried APP_API_TOKEN"

env DAPR_GRPC_PORT=$GRPC DAPR_API_TOKEN=wrong APP_ID=vms DAPR_CFG_APP_ID=vms \
  DAPR_STATE_STORE_NAME=statestore PUBSUB_NAME=orderpubsub PROBE_TOPIC=probe-topic \
  "$WORK/dapr_auth_live_test" denied \
  || fail "a wrong DAPR_API_TOKEN was accepted"
env DAPR_GRPC_PORT=$GRPC DAPR_API_TOKEN=wrong PUBSUB_NAME=orderpubsub \
  "$WORK/roi_dapr_publisher_test" publish probe-topic denied-event >/dev/null 2>&1 \
  && fail "roitrc publisher was accepted with a wrong token"
ok "rights are refused without the Dapr API token"

APP_PORT=$APP_PORT APP_API_TOKEN=app-token "$WORK/dapr_auth_live_test" callback-check \
  || fail "direct gRPC callbacks were accepted without APP_API_TOKEN"
ok "direct gRPC callbacks refuse requests without APP_API_TOKEN"
echo "all checks passed"
