#!/usr/bin/env bash
# GH-6936: the actor cells. Every run starts from a clean rig schema (and, for RabbitMQ slots, deletes its per-run
# slot queues afterwards), and the arms of each comparison run in turns, ROUNDS times (default 3). Meant to run
# unattended: a configuration that fails is logged in rig-results/actors-<time>-failures.log and the script carries on.
#
#   ./cells-actors.sh                  # the priority cells: saga-vs-actor hot-actor hot-actor-split concurrency reminders
#   ./cells-actors.sh all              # the priority cells first, then transport-latency noisy-neighbour transport population
#   ./cells-actors.sh saga-vs-actor    # one cell: saga-vs-actor | hot-actor | hot-actor-split | concurrency |
#                                      #   reminders | transport-latency | noisy-neighbour | transport | population
#   ROUNDS=1 ./cells-actors.sh hot-actor
#
# Needs PostgreSQL (and RabbitMQ for the transport cell): docker compose up -d postgresql rabbitmq
# Results: rig-results/<cell>-<arm>-<store>-<round>-<time>/, summarised into rig-results/actors-<time>.tsv (and
# rig-results/actors-reminders-<time>.tsv), with the median and spread over the rounds in the matching *-aggregate.tsv
#
# Not here yet: cell 7 (graceful handover under load: stop the owning node of a two-node cluster mid-run and measure the
# gap until the next owner handles a message). TODO(GH-6936): a `handover` cell on the cluster() runner.

set -uo pipefail
cd "$(dirname "$0")"

SELECT="${1:-priority}"
ROUNDS="${ROUNDS:-3}"
STAMP="$(date +%Y%m%d-%H%M%S)"
SUMMARY="$(pwd)/rig-results/actors-${STAMP}.tsv"
REMINDERS="$(pwd)/rig-results/actors-reminders-${STAMP}.tsv"
FAILURES="$(pwd)/rig-results/actors-${STAMP}-failures.log"
mkdir -p rig-results

BIN="bin/Release/net10.0/KafkaPerfRig"
if [[ ! -x "$BIN" ]]; then
  MSBUILDDISABLENODEREUSE=1 dotnet build -c Release -f net10.0 --nologo -v q || { echo "build failed"; exit 1; }
fi

export RIG_PG_SCHEMA="actor_rig"
export RIG_WARMUP_S="${RIG_WARMUP_S:-10}"
export RIG_DURATION_S="${RIG_DURATION_S:-30}"
export RIG_DRAIN_S="${RIG_DRAIN_S:-10}"
export RIG_LARGE_RATE=0
export RIG_HANDLER_MS="${RIG_HANDLER_MS:-0}"

echo "[cells-actors] $(date) select=$SELECT rounds=$ROUNDS commit=$(git rev-parse --short HEAD 2>/dev/null)"

failed() {
  echo "$(date +%H:%M:%S) $1: $2" >>"$FAILURES"
  echo "[cells-actors] FAILED $1: $2"
}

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

# A run that never finishes must not stop the night: every process gets a hard limit
LIMIT_S="${RUN_LIMIT_S:-900}"
limited() {
  local seconds="$1"
  shift
  "$@" &
  local pid=$!
  ( sleep "$seconds" && kill -TERM "$pid" 2>/dev/null && sleep 10 && kill -KILL "$pid" 2>/dev/null ) &
  local watchdog=$!
  wait "$pid"
  local code=$?
  kill "$watchdog" 2>/dev/null
  wait "$watchdog" 2>/dev/null
  return $code
}

# One node: publishes to its own actors (the local shortcut). Usage: solo <cell> <arm> <store> <round> [RIG_X=..]...
solo() {
  local cell="$1" arm="$2" store="$3" round="$4"
  shift 4
  local run_id="${cell}-${arm}-${store}-${round}-$(date +%H%M%S)"
  local out="$(pwd)/rig-results/${run_id}"
  mkdir -p "$out"
  clean_schema
  (
    export RIG_RUN_ID="$run_id" RIG_OUT="$out" RIG_ACTOR_STORE="$store"
    for assignment in "$@"; do export "${assignment?}"; done
    env | grep '^RIG_' | sort >"$out/config.env"
    limited "$LIMIT_S" "$BIN" actor-solo >"$out/solo.log" 2>&1
  ) || failed "$run_id" "exited non-zero; see $out/solo.log"
  python3 actors-summary.py row "$SUMMARY" "$cell" "$arm" "$store" "$round" "$out" || failed "$run_id" "no summary"
  echo "[cells-actors] $run_id done"
}

# Two nodes of a Balanced cluster; the second publishes. About half the messages cross the slot transport
cluster() {
  local cell="$1" arm="$2" store="$3" round="$4"
  shift 4
  local run_id="${cell}-${arm}-${store}-${round}-$(date +%H%M%S)"
  local out="$(pwd)/rig-results/${run_id}"
  mkdir -p "$out"
  clean_schema
  (
    export RIG_RUN_ID="$run_id" RIG_OUT="$out" RIG_ACTOR_STORE="$store"
    for assignment in "$@"; do export "${assignment?}"; done
    env | grep '^RIG_' | sort >"$out/config.env"
    RIG_ACTOR_NODE=member RIG_ACTOR_PUBLISH=0 limited "$LIMIT_S" "$BIN" actor-node >"$out/member.log" 2>&1 &
    local member=$!
    sleep 3
    RIG_ACTOR_NODE=publisher RIG_ACTOR_PUBLISH=1 limited "$LIMIT_S" "$BIN" actor-node >"$out/publisher.log" 2>&1
    local code=$?
    wait "$member" || code=$?
    if [[ "${RIG_ACTOR_SLOTS:-postgresql}" == "rabbitmq" ]]; then clean_rabbit "$run_id"; fi
    exit $code
  ) || failed "$run_id" "exited non-zero; see $out"
  python3 actors-summary.py row "$SUMMARY" "$cell" "$arm" "$store" "$round" "$out" || failed "$run_id" "no summary"
  echo "[cells-actors] $run_id done"
}

# Cell 6: one reminders run. Usage: reminders_run <arm> <round> [RIG_X=..]...
reminders_run() {
  local arm="$1" round="$2"
  shift 2
  local run_id="reminders-${arm}-${round}-$(date +%H%M%S)"
  local out="$(pwd)/rig-results/${run_id}"
  mkdir -p "$out"
  clean_schema
  (
    export RIG_RUN_ID="$run_id" RIG_OUT="$out"
    for assignment in "$@"; do export "${assignment?}"; done
    env | grep '^RIG_' | sort >"$out/config.env"
    limited "$LIMIT_S" "$BIN" actor-reminders >"$out/reminders.log" 2>&1
  ) || failed "$run_id" "exited non-zero; see $out/reminders.log"
  python3 actors-summary.py reminders "$REMINDERS" reminders "$arm" "$round" "$out" || failed "$run_id" "no summary"
  echo "[cells-actors] $run_id done"
}

want() {
  [[ "$SELECT" == "$1" ]] && return 0
  [[ "$SELECT" == "all" ]] && return 0
  [[ "$SELECT" == "priority" ]] && [[ " saga-vs-actor hot-actor hot-actor-split concurrency reminders " == *" $1 "* ]]
}

STORES="${STORES:-lightweight marten}"

# ---------------------------------------------------------------- priority cells -------------------------------------

# Cell 1: the same counter as a plain saga on a global partitioned topology (loaded from storage for every message, in
# the slot's fixed lanes), as an actor reloaded for every message (ReloadOnEveryMessage), and as an actor kept in memory
if want saga-vs-actor; then
  for round in $(seq 1 "$ROUNDS"); do
    for store in $STORES; do
      for arm in saga reload actor; do
        case "$arm" in
          saga) knobs="RIG_ACTOR_AS_SAGA=1" ;;
          reload) knobs="RIG_ACTOR_RELOAD=1" ;;
          actor) knobs="RIG_ACTOR_RELOAD=0" ;;
        esac
        solo saga-vs-actor "$arm" "$store" "$round" RIG_ACTORS=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 $knobs
      done
    done
  done
fi

# Cell 2: one hot actor. "max" is the publishers' full rate (the mailbox grows: throughput is the figure, latency is
# backlog); "self" is the actor sending each next message to itself (one step at a time, no backlog)
if want hot-actor; then
  for round in $(seq 1 "$ROUNDS"); do
    for store in $STORES; do
      solo hot-actor max "$store" "$round" RIG_ACTORS=1 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=4
      solo hot-actor self "$store" "$round" RIG_ACTORS=1 RIG_ACTOR_SELF_SEND=1
    done
  done
fi

# Cell 2, the stage split: the same hot actor with RIG_ACTOR_TRACE=1 (see ActorStageTracer.cs), at the publishers' full
# rate, at a fixed rate the actor keeps up with (RIG_HOT_RATE, default 300/s), and self-sending. Tracing costs something,
# so cell 2's throughput comes from the untraced hot-actor runs above
if want hot-actor-split; then
  for round in $(seq 1 "$ROUNDS"); do
    for store in $STORES; do
      solo hot-actor-split max "$store" "$round" RIG_ACTORS=1 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=4 RIG_ACTOR_TRACE=1
      solo hot-actor-split "rate${RIG_HOT_RATE:-300}" "$store" "$round" RIG_ACTORS=1 \
        RIG_SMALL_RATE="${RIG_HOT_RATE:-300}" RIG_ACTOR_TRACE=1
      solo hot-actor-split self "$store" "$round" RIG_ACTORS=1 RIG_ACTOR_SELF_SEND=1 RIG_ACTOR_TRACE=1
    done
  done
fi

# Cell 3: many actors with even traffic, at each limit on actors running at once in a slot. "published" in the summary
# says whether the publishers kept ahead of the actors (if they did not, the cell measured the publishers)
if want concurrency; then
  for round in $(seq 1 "$ROUNDS"); do
    for population in 1000 10000; do
      for limit in 1 10 50 200; do
        solo concurrency "p${population}-cap${limit}" lightweight "$round" RIG_ACTORS="$population" RIG_SMALL_RATE=-1 \
          RIG_PUBLISHERS="${CONCURRENCY_PUBLISHERS:-8}" RIG_ACTOR_CAP="$limit"
      done
    done
  done
fi

# Cell 6: 100k interval reminders in one slot. none / idle: the cost of holding them; firing: every 100 s (1,000/s) and
# every 20 s (5,000/s); overdue: all of them due when the slot starts
if want reminders; then
  population="${REMINDER_ACTORS:-100000}"
  for round in $(seq 1 "$ROUNDS"); do
    reminders_run none "$round" RIG_ACTORS="$population" RIG_REMINDER_MODE=none
    reminders_run idle "$round" RIG_ACTORS="$population" RIG_REMINDER_MODE=idle
    reminders_run firing-100s "$round" RIG_ACTORS="$population" RIG_REMINDER_MODE=firing RIG_REMINDER_INTERVAL_S=100 \
      RIG_DURATION_S=60
    reminders_run firing-20s "$round" RIG_ACTORS="$population" RIG_REMINDER_MODE=firing RIG_REMINDER_INTERVAL_S=20 \
      RIG_DURATION_S=60
    reminders_run overdue "$round" RIG_ACTORS="$population" RIG_REMINDER_MODE=overdue
  done
fi

# ---------------------------------------------------------------- second tier ----------------------------------------

# The slot transport at a rate both nodes keep up with: a two-node cluster on PostgreSQL queues polled and with
# EnableQueueNotifications, in turns. The receiving node's latency is the transport's
if want transport-latency; then
  for round in $(seq 1 "$ROUNDS"); do
    for slots in postgresql postgresql-notify; do
      cluster transport-latency "$slots" lightweight "$round" RIG_ACTORS=100 RIG_SMALL_RATE="${RIG_TRANSPORT_RATE:-500}" \
        RIG_ACTOR_SLOTS="$slots"
    done
  done
fi

# Cell 4: one flooded actor (RIG_ACTOR_HOT of the traffic) and one slow one (RIG_ACTOR_SLOW_MS, recorded as kind
# "slow") among 1,000 quiet actors, at a fixed rate; "quiet" is the same traffic with neither
if want noisy-neighbour; then
  for round in $(seq 1 "$ROUNDS"); do
    solo noisy-neighbour quiet lightweight "$round" RIG_ACTORS=1000 RIG_SMALL_RATE="${RIG_NOISY_RATE:-1000}"
    solo noisy-neighbour noisy lightweight "$round" RIG_ACTORS=1000 RIG_SMALL_RATE="${RIG_NOISY_RATE:-1000}" \
      RIG_ACTOR_HOT="${RIG_NOISY_HOT:-0.5}" RIG_ACTOR_SLOW_MS="${RIG_NOISY_SLOW_MS:-50}"
  done
fi

# The slot transports at saturation: a two-node cluster on PostgreSQL queues and on RabbitMQ queues, in turns. Skipped
# when RabbitMQ is not running
if want transport; then
  if docker exec wolverine-rabbitmq-1 rabbitmqctl status >/dev/null 2>&1; then
    for round in $(seq 1 "$ROUNDS"); do
      cluster transport postgresql lightweight "$round" RIG_ACTORS=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 RIG_ACTOR_SLOTS=postgresql
      cluster transport rabbitmq lightweight "$round" RIG_ACTORS=100 RIG_SMALL_RATE=-1 RIG_PUBLISHERS=8 RIG_ACTOR_SLOTS=rabbitmq
    done
  else
    failed transport "RabbitMQ is not running (wolverine-rabbitmq-1); cell skipped"
  fi
fi

# Cell 5: a large population of registered actors, then a fresh node: how long its slots take to load them, the heap
# they take, and how long until a message to one of them is handled. RIG_POPULATIONS overrides the sizes
if want population; then
  for population in ${RIG_POPULATIONS:-10000 100000}; do
    run_id="population-p${population}-$(date +%H%M%S)"
    out="$(pwd)/rig-results/${run_id}"
    mkdir -p "$out"
    clean_schema
    RIG_RUN_ID="$run_id" RIG_OUT="$out" RIG_ACTORS="$population" limited 1800 "$BIN" actor-population \
      >"$out/population.log" 2>&1 || failed "$run_id" "exited non-zero; see $out/population.log"
    cat "$out/actor-population-summary.json" 2>/dev/null || true
    echo "[cells-actors] $run_id done"
  done
fi

clean_schema
for tsv in "$SUMMARY" "$REMINDERS"; do
  [[ -f "$tsv" ]] || continue
  python3 actors-summary.py aggregate "$tsv" >"${tsv%.tsv}-aggregate.tsv" || true
  echo "[cells-actors] summary: $tsv"
  echo "[cells-actors] median and spread: ${tsv%.tsv}-aggregate.tsv"
done
[[ -f "$FAILURES" ]] && echo "[cells-actors] failures: $FAILURES"
echo "[cells-actors] $(date) finished"
