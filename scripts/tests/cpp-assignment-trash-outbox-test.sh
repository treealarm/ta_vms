#!/usr/bin/env bash
# Trash/outbox regression with a file source (plan 47d review card 07): an open rev1 segment is
# closed when the camera is removed while VmsFs answers retryable; the closed fact survives a
# video_srv process restart in the durable outbox and is ingested with the same old revision once
# VmsFs returns.
#
#   scripts/tests/cpp-assignment-trash-outbox-test.sh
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
command -v ffmpeg >/dev/null || fail "ffmpeg is required to generate the file-source clip"

CLIP="$WORK/source.mp4"
ffmpeg -hide_banner -loglevel error -y \
  -f lavfi -i testsrc=size=160x120:rate=10:duration=2 \
  -c:v libx264 -pix_fmt yuv420p -g 10 -bf 0 -movflags +faststart "$CLIP"

CXXFLAGS=(-std=gnu++20 -DSPDLOG_COMPILED_LIB -DSPDLOG_FMT_EXTERNAL -isystem "$VCP/include")
g++ "${CXXFLAGS[@]}" -I "$TA_VMS/video_srv" -I "$TA_VMS/video_srv/build" -I "$TA_VMS/shared/cpp" \
  -c "$TA_VMS/video_srv/tests/assignment_trash_outbox_test.cpp" -o "$WORK/assignment_trash_outbox_test.o"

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
cmd = ['g++', '-g', '-o', f'{work}/assignment_trash_outbox_test',
       f'{work}/assignment_trash_outbox_test.o'] + objs + [f'-L{vcp}/lib'] + libs
subprocess.run(cmd, cwd=build, check=True)
PY

STORAGE="$WORK/storage"
LOGS="$WORK/logs"
MODE="$WORK/mode"
RECORD="$WORK/record.tsv"
OUTBOX="$STORAGE/.fs_ingest_outbox.jsonl"
mkdir -p "$STORAGE" "$LOGS"
echo retryable > "$MODE"

VMS_STORAGE_BASE_PATH="$STORAGE" VMS_LOG_PATH="$LOGS" \
  "$WORK/assignment_trash_outbox_test" server "$PORT" "$MODE" "$RECORD" "$STORAGE" \
  >"$WORK/server.log" 2>&1 &
SERVER_PID=$!
PIDS+=("$SERVER_PID")
sleep 0.3

# 1. Open segment, trash/remove while VmsFs retries, close fact lands in the durable outbox.
VMS_STORAGE_BASE_PATH="$STORAGE" VMS_LOG_PATH="$LOGS" \
  "$WORK/assignment_trash_outbox_test" record "$PORT" "$CLIP" "$STORAGE" \
  >"$WORK/record.log" 2>&1 || { cat "$WORK/record.log" >&2; fail "record phase failed"; }
check "closed rev1 clip fact persisted to the outbox" \
  bash -c "[[ -s '$OUTBOX' ]] && grep -q '22222222-2222-2222-2222-222222222222' '$OUTBOX'"
RETRY_CLOSED=$(awk -F '\t' '$1=="retryable" && $4=="1" && $5=="closed" {count++} END {print count+0}' "$RECORD")
check "close attempt carried the old revision 1" test "$RETRY_CLOSED" -ge 1

# 2. Restart: a new video_srv process loads the outbox; FsService now answers success.
echo success > "$MODE"
: > "$RECORD"
VMS_STORAGE_BASE_PATH="$STORAGE" VMS_LOG_PATH="$LOGS" \
  "$WORK/assignment_trash_outbox_test" retry "$PORT" "$STORAGE" \
  >"$WORK/retry.log" 2>&1 || { cat "$WORK/retry.log" >&2; fail "retry phase failed"; }
check "FS returned and the persisted outbox record drained" \
  bash -c "[[ ! -s '$OUTBOX' ]] || ! grep -q '22222222-2222-2222-2222-222222222222' '$OUTBOX'"
SUCCESS_CLOSED=$(awk -F '\t' '$1=="success" && $4=="1" && $5=="closed" {count++} END {print count+0}' "$RECORD")
COUNT_CLOSED=$(awk -F '\t' '$4=="1" && $5=="closed" {count++} END {print count+0}' "$RECORD")
check "the old clip was ingested exactly once" test "$SUCCESS_CLOSED" -eq 1
check "the retry repeated the old revision and closed fact only once" test "$COUNT_CLOSED" -eq 1

kill "$SERVER_PID" 2>/dev/null || true
wait "$SERVER_PID" 2>/dev/null || true
