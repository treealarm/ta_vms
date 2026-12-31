#!/usr/bin/env bash
# Live check of the video_srv -> VmsFs ingest outbox durability (plan 47d §3):
#   - a closed segment whose ingest fails is written to .fs_ingest_outbox.jsonl;
#   - killing video_srv while the record is queued or in flight leaves it on disk;
#   - the next start retries the exact same request (same clip file path) and removes the record
#     only after VmsFs answers;
#   - a permanent failure is moved to .fs_ingest_permanent_failures.jsonl and leaves the outbox.
# Reuses the configured video_srv/build tree (configure and build vms first).
#
#   scripts/tests/cpp-fs-outbox-test.sh
set -euo pipefail

TA_VMS=$(cd "$(dirname "$0")/../.." && pwd)
WORK=$(mktemp -d)
PIDS=()
cleanup() {
  for pid in "${PIDS[@]:-}"; do kill -9 "$pid" >/dev/null 2>&1 || true; done
  for pid in "${PIDS[@]:-}"; do wait "$pid" >/dev/null 2>&1 || true; done
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok   $*"; }
check() { local what=$1; shift; if "$@"; then ok "$what"; else fail "$what"; fi; }

VCP=${VCPKG_ROOT:-/mnt/wdblue/vcpkg}/installed/x64-linux
[[ -d $VCP/include ]] || VCP=/mnt/wdblue/vcpkg/installed/x64-linux
[[ -d $TA_VMS/video_srv/build ]] || fail "video_srv/build must exist (configure and build vms first)"

CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/video_srv/tests/fs_client_outbox_test.cpp" -o "$WORK/outbox_test.o"

python3 - "$WORK" "$TA_VMS" "$VCP" <<'PY'
import re, shlex, subprocess, sys
work, root, vcp = sys.argv[1], sys.argv[2], sys.argv[3]
build = f"{root}/video_srv/build"
libs = re.search(r'^build vms: CXX_EXECUTABLE_LINKER__vms_Debug .*?\n((?:  .*\n)+)',
                 open(f"{build}/build.ninja").read(), re.M).group(1)
libs = shlex.split(re.search(r'^  LINK_LIBRARIES = (.*)$', libs, re.M).group(1))
libs = [t for t in libs if not t.startswith('ta_roienc/') and not t.endswith('deployment_engines.cpp.o')]
objs = ['CMakeFiles/vms.dir/grpc_layer/fs_client.cpp.o',
        'CMakeFiles/vms.dir/file_system/recording_storage.cpp.o',
        'CMakeFiles/vms.dir/logger/logger.cpp.o',
        'CMakeFiles/vms.dir/vms_fs.pb.cc.o',
        'CMakeFiles/vms.dir/vms_fs.grpc.pb.cc.o',
        'CMakeFiles/vms.dir/logger.pb.cc.o',
        'CMakeFiles/vms.dir/logger.grpc.pb.cc.o']
cmd = ['g++', '-g', '-o', f'{work}/fs_outbox_test', f'{work}/outbox_test.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

free_port() {
  python3 - <<'PY'
import socket
s = socket.socket(); s.bind(('127.0.0.1', 0)); print(s.getsockname()[1]); s.close()
PY
}

PORT=$(free_port)
STORAGE="$WORK/storage"
LOGS="$WORK/logs"
mkdir -p "$STORAGE" "$LOGS"
MODE="$WORK/mode"
RECORD="$WORK/record.jsonl"
OUTBOX="$STORAGE/.fs_ingest_outbox.jsonl"
PERMANENT="$STORAGE/.fs_ingest_permanent_failures.jsonl"
CLIP_PATH="camera-1/20261231/segment-0001.mp4"
echo success > "$MODE"

"$WORK/fs_outbox_test" server "$PORT" "$MODE" "$RECORD" >"$WORK/server.log" 2>&1 &
SERVER_PID=$!
PIDS+=("$SERVER_PID")
sleep 0.5

start_client() {
  env DAPR_GRPC_PORT="$PORT" VMS_STORAGE_BASE_PATH="$STORAGE" VMS_LOG_PATH="$LOGS" \
    "$WORK/fs_outbox_test" client "$@" >"$WORK/client.log" 2>&1 &
  CLIENT_PID=$!
  PIDS+=("$CLIENT_PID")
}

outbox_lines() {
  if [[ -f $OUTBOX ]]; then grep -c 'segment-0001' "$OUTBOX" || true; else echo 0; fi
}

wait_for() {
  local what=$1 ticks=$2
  shift 2
  for _ in $(seq 1 "$ticks"); do
    if "$@"; then return 0; fi
    sleep 0.1
  done
  fail "timed out waiting for $what"
}

# 1. A failed close ingest is persisted and survives a kill of the writer process.
echo retryable > "$MODE"
start_client enqueue
wait_for "outbox record after retryable failure" 60 bash -c "[[ -f '$OUTBOX' ]] && grep -q '$CLIP_PATH' '$OUTBOX'"
kill -9 "$CLIENT_PID" 2>/dev/null || true
wait "$CLIENT_PID" 2>/dev/null || true
check "outbox still has the unacknowledged record after kill" test "$(outbox_lines)" -eq 1
FIRST_REQUEST=$(head -n 1 "$RECORD")
check "the failed attempt carried the closed clip path" bash -c "grep -q '$CLIP_PATH' <<<'$FIRST_REQUEST'"
check "the failed attempt carried the closed clip size" bash -c "grep -Eq '\"sizeBytes\": ?\"?123456' <<<'$FIRST_REQUEST'"

# 2. A new process retries the same path and removes the record only after VmsFs accepts it.
echo success > "$MODE"
: > "$RECORD"
start_client
wait_for "outbox drained after success" 60 bash -c "[[ ! -s '$OUTBOX' ]] || ! grep -q '$CLIP_PATH' '$OUTBOX'"
RETRY_REQUEST=$(head -n 1 "$RECORD")
check "retry repeated the identical clip path and size" test "$FIRST_REQUEST" = "$RETRY_REQUEST"
kill -9 "$CLIENT_PID" 2>/dev/null || true
wait "$CLIENT_PID" 2>/dev/null || true

# 3. Kill while an ingest is in flight: the record is still on disk before any acknowledgement.
echo hang > "$MODE"
: > "$RECORD"
start_client enqueue
wait_for "in-flight request reaches VmsFs" 60 bash -c "grep -q '$CLIP_PATH' '$RECORD'"
check "record is on disk while the ingest is in flight" test "$(outbox_lines)" -eq 1
kill -9 "$CLIENT_PID" 2>/dev/null || true
wait "$CLIENT_PID" 2>/dev/null || true
check "record remains after kill during in-flight ingest" test "$(outbox_lines)" -eq 1

echo success > "$MODE"
: > "$RECORD"
start_client
wait_for "in-flight record drained after restart" 60 bash -c "[[ ! -s '$OUTBOX' ]] || ! grep -q '$CLIP_PATH' '$OUTBOX'"
check "restart retried the same request path" bash -c "grep -q '$CLIP_PATH' '$RECORD'"
kill -9 "$CLIENT_PID" 2>/dev/null || true
wait "$CLIENT_PID" 2>/dev/null || true

# 4. Permanent failure is journaled separately and removed from the retry outbox.
echo retryable > "$MODE"
START_TS=$((RANDOM + 1000))
env DAPR_GRPC_PORT="$PORT" VMS_STORAGE_BASE_PATH="$STORAGE" VMS_LOG_PATH="$LOGS" \
  "$WORK/fs_outbox_test" client enqueue >"$WORK/client.log" 2>&1 &
CLIENT_PID=$!
PIDS+=("$CLIENT_PID")
wait_for "outbox record before permanent failure" 60 bash -c "[[ -f '$OUTBOX' ]] && grep -q '$CLIP_PATH' '$OUTBOX'"
kill -9 "$CLIENT_PID" 2>/dev/null || true
wait "$CLIENT_PID" 2>/dev/null || true
echo permanent > "$MODE"
start_client
wait_for "permanent failure journaled" 60 bash -c "[[ -f '$PERMANENT' ]] && grep -q '$CLIP_PATH' '$PERMANENT'"
wait_for "outbox cleared after permanent failure" 60 bash -c "[[ ! -s '$OUTBOX' ]] || ! grep -q '$CLIP_PATH' '$OUTBOX'"
kill -9 "$CLIENT_PID" 2>/dev/null || true
wait "$CLIENT_PID" 2>/dev/null || true

echo "all checks passed"
