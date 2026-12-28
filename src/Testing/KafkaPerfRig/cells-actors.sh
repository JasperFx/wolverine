#!/usr/bin/env bash
# GH-6936: the actor cells. Every run starts from a clean rig schema (and, for RabbitMQ slots, deletes its per-run
# slot queues afterwards), and the arms of each comparison run in turns, more than once.
#
#   ./cells-actors.sh                  # every cell
#   ./cells-actors.sh saga-vs-actor    # one cell: saga-vs-actor | hot-actor | concurrency | transport | population
#
# Needs PostgreSQL (and RabbitMQ for the transport cell): docker compose up -d postgresql rabbitmq
# Results: rig-results/<cell>-<arm>-<round>-<time>/, summarised into rig-results/actors-<time>.tsv

set -euo pipefail
cd "$(dirname "$0")"

SELECT="${1:-all}"
STAMP="$(date +%Y%m%d-%H%M%S)"
SUMMARY="$(pwd)/rig-results/actors-${STAMP}.tsv"
mkdir -p rig-results
printf "cell\tarm\tround\tnode\tconsumed_per_sec\ttotal_p50_ms\ttotal_p99_ms\tmailbox_wait_p50_ms\tmailbox_wait_p99_ms\texecution_p50_ms\thandler_p50_ms\tsamples\n" >"$SUMMARY"

BIN="bin/Release/net10.0/KafkaPerfRig"
if [[ ! -x "$BIN" ]]; then
  MSBUILDDISABLENODEREUSE=1 dotnet build -c Release --nologo -v q
fi

export RIG_PG_SCHEMA="actor_rig"
export RIG_WARMUP_S="${RIG_WARMUP_S:-10}"
export RIG_DURATION_S="${RIG_DURATION_S:-30}"
export RIG_DRAIN_S="${RIG_DRAIN_S:-10}"
export RIG_LARGE_RATE=0
export RIG_HANDLER_MS="${RIG_HANDLER_MS:-0}"

clean_schema() {
  docker exec wolverine-postgresql-1 psql -U postgres -c "drop schema if exists actor_rig cascade" >/dev/null 2>&1 || true
  docker exec wolverine-postgresql-1 psql -U postgres -c "drop schema if exists actor_rig_queues cascade" >/dev/null 2>&1 || true
}

clean_rabbit() {
  local run_id="$1"
  for n in $(seq 1 "${RIG_ACTOR_SLOT_COUNT:-4}"); do
    docker exec wolverine-rabbitmq-1 rabbitmqctl delete_queue "rig-actors-${run_id}${n}" >/dev/null 2>&1 || true
  done
}

summarise() {
  local cell="$1" arm="$2" round="$3" out="$4"
  for summary in "$out"/actor-*-summary.json; do
    [[ -f "$summary" ]] || continue
    local node metrics
    node="$(basename "$summary" -summary.json)"
    metrics="$out/${node}-actor-metrics.json"
    python3 - "$summary" "$metrics" "$cell" "$arm" "$round" "$node" >>"$SUMMARY" <<'PY'
import json, sys
s = json.load(open(sys.argv[1]))
m = json.load(open(sys.argv[2])) if len(sys.argv) > 2 else {}
small = s.get("small", {})
def g(d, *keys):
    for k in keys:
        if not isinstance(d, dict) or k not in d: return ""
        d = d[k]
    return d
print("\t".join(str(x) for x in [sys.argv[3], sys.argv[4], sys.argv[5], sys.argv[6],
    g(small, "consumed_per_sec"), g(small, "total_ms", "p50"), g(small, "total_ms", "p99"),
    g(m, "mailbox_wait_ms", "p50"), g(m, "mailbox_wait_ms", "p99"), g(m, "execution_ms", "p50"),
    g(m, "handler_ms", "p50"), s.get("samples", "")]))
PY
  done
}

# One node: publishes to its own actors (the local shortcut)
solo() {
  local cell="$1" arm="$2" round="$3"
  shift 3
  local run_id="${cell}-${arm}-${round}-$(date +%H%M%S)"
  local out="$(pwd)/rig-results/${run_id}"
  mkdir -p "$out"
  clean_schema
  (
    export RIG_RUN_ID="$run_id" RIG_OUT="$out"
    for assignment in "$@"; do export "${assignment?}"; done
    env | grep '^RIG_' | sort >"$out/config.env"
    "$BIN" actor-solo >"$out/solo.log" 2>&1
  ) || echo "[cells-actors] $run_id exited non-zero; see $out/solo.log"
  summarise "$cell" "$arm" "$round" "$out"
  echo "[cells-actors] $run_id done"
}

# Two nodes of a Balanced cluster; the second publishes. About half the messages cross the slot transport
cluster() {
  local cell="$1" arm="$2" round="$3"
  shift 3
  local run_id="${cell}-${arm}-${round}-$(date +%H%M%S)"
  local out="$(pwd)/rig-results/${run_id}"
  mkdir -p "$out"
  clean_schema
  (
    export RIG_RUN_ID="$run_id" RIG_OUT="$out"
    for assignment in "$@"; do export "${assignment?}"; done
    env | grep '^RIG_' | sort >"$out/config.env"
    RIG_ACTOR_NODE=member RIG_ACTOR_PUBLISH=0 "$BIN" actor-node >"$out/member.log" 2>&1 &
    local member=$!
    sleep 3
    RIG_ACTOR_NODE=publisher RIG_ACTOR_PUBLISH=1 "$BIN" actor-node >"$out/publisher.log" 2>&1 || true
    wait "$member" || true
    if [[ "${RIG_ACTOR_SLOTS:-postgresql}" == "rabbitmq" ]]; then clean_rabbit "$run_id"; fi
  ) || echo "[cells-actors] $run_id exited non-zero; see $out"
  summarise "$cell" "$arm" "$round" "$out"
  echo "[cells-actors] $run_id done"
}

want() { [[ "$SELECT" == "all" || "$SELECT" == "$1" ]]; }

# Cell 1: the same work as a saga (reloaded from storage for every message) and as an actor kept in memory
if want saga-vs-actor; then
  for round in 1 2; do
    solo saga-vs-actor actor "$round" RIG_GAMES=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 RIG_ACTOR_RELOAD=0
    solo saga-vs-actor reload "$round" RIG_GAMES=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 RIG_ACTOR_RELOAD=1
  done
fi

# Cell 2: one hot actor at the publisher's full rate; where its time goes
if want hot-actor; then
  for round in 1 2; do
    solo hot-actor one "$round" RIG_GAMES=1 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=4
  done
fi

# Cell 4: many actors with even traffic, at each limit on actors running at once in a slot
if want concurrency; then
  for population in 1000 10000; do
    for limit in 1 10 50 200; do
      solo concurrency "p${population}-l${limit}" 1 RIG_GAMES="$population" RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 \
        RIG_ACTOR_MAX_CONCURRENT="$limit"
    done
  done
fi

# The slot transports: a two-node cluster on PostgreSQL queues and on RabbitMQ queues, in turns
if want transport; then
  for round in 1 2; do
    cluster transport postgresql "$round" RIG_GAMES=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 RIG_ACTOR_SLOTS=postgresql
    cluster transport rabbitmq "$round" RIG_GAMES=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 RIG_ACTOR_SLOTS=rabbitmq
  done
fi

# Cell 5: a large population of registered actors, then a fresh node: how long its slots take to load them, the heap
# they take, and how long until a message to one of them is handled. RIG_POPULATIONS overrides the sizes
if want population; then
  for population in ${RIG_POPULATIONS:-10000 100000}; do
    run_id="population-p${population}-$(date +%H%M%S)"
    out="$(pwd)/rig-results/${run_id}"
    mkdir -p "$out"
    clean_schema
    RIG_RUN_ID="$run_id" RIG_OUT="$out" RIG_GAMES="$population" "$BIN" actor-population >"$out/population.log" 2>&1 \
      || echo "[cells-actors] $run_id exited non-zero; see $out/population.log"
    cat "$out/actor-population-summary.json" 2>/dev/null || true
    echo "[cells-actors] $run_id done"
  done
fi

clean_schema
echo "[cells-actors] summary: $SUMMARY"
column -t -s $'\t' "$SUMMARY"
