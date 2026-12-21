#!/usr/bin/env bash
# GH-6779 / GH-6789. Interleaved before/after runs of the recovery bench (`recover` role, see README.md).
#
#   recover-bench.sh <results.jsonl> <pairs> <labelA>=<rig bin dir A> <labelB>=<rig bin dir B> -- "<cell>" ["<cell>" ...]
#
# Each cell is a set of BENCH_* assignments, e.g. "BENCH_MODE=outbox BENCH_BACKLOG=10000". Every cell runs <pairs>
# pairs, A then B on odd pairs and B then A on even ones. Each run appends one JSON line to <results.jsonl>; the
# medians per cell and label are printed at the end. Build each side independently first:
#
#   MSBUILDDISABLENODEREUSE=1 dotnet build src/Testing/DurabilityChaosRig -c Release
set -euo pipefail

results=$1; pairs=$2; a=$3; b=$4; shift 4
[[ "$1" == "--" ]] && shift

labelA=${a%%=*}; dirA=${a#*=}
labelB=${b%%=*}; dirB=${b#*=}
logs=${BENCH_LOGS:-$(dirname "$results")/runs}
mkdir -p "$logs"

run() {
  local label=$1 dir=$2 cell=$3 n=$4
  local slug
  slug=$(echo "$cell" | tr ' =' '_-')
  echo "$(date +%H:%M:%S) $label pair $n: $cell"
  (cd "$dir" && env $cell BENCH_LABEL="$label" BENCH_RESULTS="$results" CHAOS_DIR="$logs/$slug-$label-$n" \
    dotnet DurabilityChaosRig.dll recover > "$logs/$slug-$label-$n.log" 2>&1) || true
  tail -n 1 "$logs/$slug-$label-$n.log"
}

for cell in "$@"; do
  for ((i = 1; i <= pairs; i++)); do
    if (( i % 2 == 1 )); then
      run "$labelA" "$dirA" "$cell" "$i"; run "$labelB" "$dirB" "$cell" "$i"
    else
      run "$labelB" "$dirB" "$cell" "$i"; run "$labelA" "$dirA" "$cell" "$i"
    fi
  done
done

python3 - "$results" <<'EOF'
import json, statistics, sys
from collections import defaultdict
runs = defaultdict(list)
for line in open(sys.argv[1]):
    r = json.loads(line)
    key = (r["mode"], r["backlog"], r["rate"], r.get("sender"), r.get("handler_ms"), r["settings"], r["label"])
    runs[key].append(r)
print("mode | backlog | rate | sender | handler ms | settings | build | runs | msg/s median (range) | drain s | peak owned | peak depth | peak heap MB | dup | lost | timed out")
for key, rs in sorted(runs.items(), key=lambda kv: str(kv[0])):
    rates = [r["msg_per_s"] for r in rs]
    print(" | ".join(str(x) for x in key[:6]) + f" | {key[6]} | {len(rs)} | {statistics.median(rates)} ({min(rates)}-{max(rates)})"
          f" | {statistics.median(r['drain_s'] for r in rs)} | {max(r['peak_outbox_owned'] for r in rs)}"
          f" | {max(r['peak_agent_depth'] for r in rs)} | {max(r['peak_heap_mb'] for r in rs)}"
          f" | {sum(r['duplicates'] for r in rs)} | {sum(r['lost'] for r in rs if not r['timed_out'])} | {sum(1 for r in rs if r['timed_out'])}")
EOF
