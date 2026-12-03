#!/bin/bash
# Runs the repro several times in fresh processes and counts how they ended (Linux).
#
# usage: scripts/count.sh <start|loop> <runs> [tfm] [repro options...]
#   scripts/count.sh start 40                           # 40 cold starts on net11.0
#   scripts/count.sh start 40 net10.0
#   BUSY=3 scripts/count.sh loop 10 net11.0 --seconds 120
#
# Environment:
#   DOTNET  the dotnet executable (default: dotnet), e.g. fix-check's patched runtime copy
#   CPUS    the CPUs the processes run on, for taskset (default: 0,1)
#   BUSY    busy loops to run on the same CPUs meanwhile (default: 0), so that the thread that
#           starts the listener is preempted more often
#
# Exit codes of the repro:
#   start  0 = Start() returned, 1 = Start() threw ArgumentNullException
#   loop   134 = the process ended (the exception on a thread-pool thread),
#          1 = still running at the end, but Start() threw at least once, 0 = neither
set -u

if [ $# -lt 2 ]; then
  echo "usage: scripts/count.sh <start|loop> <runs> [tfm] [repro options...]" >&2
  exit 2
fi
MODE=$1
RUNS=$2
TFM=${3:-net11.0}
shift $(( $# < 3 ? $# : 3 ))
DOTNET=${DOTNET:-dotnet}
CPUS=${CPUS:-0,1}
BUSY=${BUSY:-0}
APP=$(cd "$(dirname "$0")/.." && pwd)/src/HttpListenerStartRace/bin/Release/$TFM/HttpListenerStartRace.dll
[ -f "$APP" ] || { echo "build first: dotnet build src/HttpListenerStartRace -c Release" >&2; exit 2; }

busy=()
for _ in $(seq 1 "$BUSY"); do
  taskset -c "$CPUS" sh -c 'while :; do :; done' &
  busy+=($!)
done
trap '[ ${#busy[@]} -gt 0 ] && kill "${busy[@]}" 2>/dev/null' EXIT

declare -A ends
banner=
for run in $(seq 1 "$RUNS"); do
  # prlimit --core=1: no core dump when the process ends from the unhandled exception
  output=$(prlimit --core=1:1 taskset -c "$CPUS" "$DOTNET" "$APP" "$MODE" "$@" 2>&1)
  code=$?
  ends[$code]=$(( ${ends[$code]:-0} + 1 ))
  banner=${banner:-$(echo "$output" | head -1)}
  echo "run $run: exit $code: $(echo "$output" | grep -m1 -E 'Start\(\) (threw|returned)|^Unhandled|still running')"
done
echo "$RUNS runs of '$MODE' ($banner, $BUSY busy loops):"
for code in $(echo "${!ends[@]}" | tr ' ' '\n' | sort -n); do
  echo "  exit $code: ${ends[$code]}"
done
