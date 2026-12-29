#!/usr/bin/env bash
# GH-6937. The actor scenario, unattended: runs the matrix of faults below over and over, each round with the next
# seed, until the hours are up. A run that is not clean does not stop the night: its seed, its logs and a dump of its
# ledger are kept, and it is listed in the summary written at the end.
#
#   actor-night.sh [hours] [first seed]          # 3 hours and seed 6937 by default
#
# Results go to CHAOS_NIGHT_DIR (default ~/durability-chaos-nights/<date>-<time>): one folder per run, results.tsv,
# and summary.md at the end (also when interrupted). CHAOS_NIGHT_CELLS="pg-kill pg-term" runs only those cells,
# CHAOS_NIGHT_NO_BUILD=1 skips the build, and CHAOS_NIGHT_SUMMARIZE=<folder of a night> only writes that night's
# summary.md again.
#
# Containers, all started beforehand: wolverine-postgresql-1 (required), wolverine-rabbitmq-1 (the rabbit-* cells) and
# wolverine-toxiproxy (the pg-net cell). The cells of a container that is not running are skipped and listed. The
# script starts and stops no container; it only unpauses one that a dbdown or brokerdown fault left paused.
# Nothing else should use those containers meanwhile: the faults pause them.
#
# CHAOS_ACTOR_ALLOW is "starting-event" unless it is set (set it to nothing to allow nothing): the finding of the first
# calm run, event-sourced actors whose stored state lacks the event of the message that started them, is counted in
# every run's result line and in the summary, and does not make a run unclean on its own.
#
# A PostgreSQL of the rig's own, when something else holds port 5433 (see README.md): export WOLVERINE_POSTGRES,
# CHAOS_DB_CONTAINER and CHAOS_TOXIPROXY_UPSTREAM before starting this.
set -u

hours=${1:-3}
seed0=${2:-6937}

here=$(cd "$(dirname "$0")" && pwd)
dll="$here/bin/Release/net10.0/DurabilityChaosRig.dll"
out=${CHAOS_NIGHT_SUMMARIZE:-${CHAOS_NIGHT_DIR:-$HOME/durability-chaos-nights/$(date +%Y%m%d-%H%M%S)}}
schema=${CHAOS_SCHEMA:-chaos}
allow=${CHAOS_ACTOR_ALLOW-starting-event}
database=${CHAOS_DB_CONTAINER:-wolverine-postgresql-1}
mkdir -p "$out"
results="$out/results.tsv"

# name | chaos seconds | workers | environment | what is already known about it
cells=(
  "pg-kill|120|3|CHAOS_FAULTS=kill:1 CHAOS_TARGETS=workers|"
  "pg-term|120|3|CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers|the graceful handover under load"
  "pg-pause-fenced|150|3|CHAOS_FAULTS=pause:1|"
  "pg-pause-unfenced|150|3|CHAOS_FAULTS=pause:1 CHAOS_FENCE=0|known to dead-letter with the fence off (#7056)"
  "pg-dbdown|120|3|CHAOS_FAULTS=dbdown:1|"
  "pg-net|120|3|CHAOS_TOXIPROXY=1 CHAOS_SHORT_TIMEOUTS=1 CHAOS_DB_RETRY=1 CHAOS_FAULTS=net:6,kill:1|known to leave an outbox row behind on a live node, and its hop lost (smoke runs of 2026-12-29, seed 15)"
  "pg-mixed|180|3|CHAOS_FAULTS=kill:6,term:2,pause:2,dbdown:1|"
  "pg-roll-5|180|5|CHAOS_FAULTS=roll:1 CHAOS_FAULT_GAP=5-10|"
  "pg-stubborn-term|120|3|CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers CHAOS_ACTOR_STUBBORN=1 CHAOS_DRAIN_SECONDS=2 CHAOS_ACTOR_STEP_PAGES=40|a handler still running when the drain gives up"
  "rabbit-kill|120|3|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=kill:1 CHAOS_TARGETS=workers|"
  "rabbit-term|120|3|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers|the graceful handover under load"
  "rabbit-pause|150|3|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=pause:1|"
  "rabbit-brokerdown|120|3|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=brokerdown:1|"
  "rabbit-dbdown|120|3|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=dbdown:1|"
  "rabbit-mixed|180|3|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=kill:6,term:2,pause:2,dbdown:1,brokerdown:1|"
  "rabbit-roll-5|180|5|CHAOS_TRANSPORT=rabbit CHAOS_FAULTS=roll:1 CHAOS_FAULT_GAP=5-10|"
  "default-timings-kill|420|3|CHAOS_TIMINGS=default CHAOS_FAULTS=kill:1 CHAOS_TARGETS=workers CHAOS_FAULT_GAP=95-110|Wolverine's own timings: about 70s without an owner"
  "default-timings-term|240|3|CHAOS_TIMINGS=default CHAOS_FAULTS=term:1 CHAOS_TARGETS=workers CHAOS_FAULT_GAP=30-40|Wolverine's own timings: about 10s or less without an owner"
)

running() { docker ps --format '{{.Names}}' | grep -qx "$1"; }

# Every process under a pid, deepest first, so a run that hangs is taken down without touching anything else
tree() {
  local child
  for child in $(pgrep -P "$1"); do tree "$child"; done
  echo "$1"
}

driver=
stop_driver() {
  [[ -n "$driver" ]] || return 0
  local pids
  pids=$(tree "$driver")
  kill -CONT $pids 2>/dev/null
  kill -KILL $pids 2>/dev/null
  driver=
}

# A fault that was cut short can leave the database or the broker paused
unpause() {
  local container
  for container in "$database" wolverine-rabbitmq-1; do
    [[ "$(docker inspect -f '{{.State.Paused}}' "$container" 2>/dev/null)" == "true" ]] && docker unpause "$container" > /dev/null
  done
  return 0
}

percentiles() {   # sorted numbers on stdin
  awk '{ v[NR] = $1 } END {
    if (NR == 0) { print "-|-|-|0"; exit }
    p50 = v[int(NR * 0.5) + 1 > NR ? NR : int(NR * 0.5) + 1]
    p95 = v[int(NR * 0.95) + 1 > NR ? NR : int(NR * 0.95) + 1]
    printf "%.1f|%.1f|%.1f|%d\n", p50, p95, v[NR], NR }'
}

summarize() {
  local summary="$out/summary.md" total clean
  total=$(($(wc -l < "$results") - 1))
  clean=$(awk -F'\t' 'NR > 1 && $4 == 0' "$results" | wc -l | tr -d ' ')
  {
    echo "# Actor chaos night (wolverine#6937)"
    echo
    echo "- Started $started, ended $(date -u +%Y-%m-%dT%H:%M:%SZ), budget ${hours}h, first seed $seed0"
    echo "- Rig at $(git -C "$here" rev-parse --short HEAD 2>/dev/null) on $(git -C "$here" rev-parse --abbrev-ref HEAD 2>/dev/null), $(uname -srm)"
    echo "- $total runs, $clean clean, $((total - clean)) not clean or aborted"
    [[ -n "$skipped" ]] && echo "- Skipped, their container was not running:$skipped"
    if [[ -n "$allow" ]]; then
      echo "- Known and not held against a run (CHAOS_ACTOR_ALLOW=$allow): event-sourced actors whose stored state lacks the event of the message that started them. Seen in $(awk -F'\t' 'NR > 1 && $6 ~ /missing their starting event [1-9]/' "$results" | wc -l | tr -d ' ') of $total runs"
    fi
    echo
    echo "## Runs that were not clean"
    echo
    if [[ $((total - clean)) -eq 0 ]]; then
      echo "None."
    else
      awk -F'\t' 'NR > 1 && $4 != 0' "$results" | while IFS=$'\t' read -r cell seed workers code seconds line vars known dir; do
        [[ "$known" == "-" ]] && known=
        echo "### $cell, seed $seed (exit $code)${known:+: $known}"
        echo
        echo "- Again: \`CHAOS_ACTORS=1 ${allow:+CHAOS_ACTOR_ALLOW=$allow }$vars dotnet DurabilityChaosRig.dll driver $seconds $workers $seed\`"
        echo "- Logs, schedule.log, report.txt and ledger.sql.gz: \`$dir\`"
        echo
        echo '```'
        if [[ -f "$dir/report.txt" ]]; then head -n 60 "$dir/report.txt"; else tail -n 20 "$dir/driver.log"; fi
        echo '```'
        echo
      done
    fi
    echo
    echo "## Time without an owner"
    echo
    echo "A handover: from an actor's last committed message on the old owner to its first on the next, over every handover"
    echo "of the night. Expected from the settings: a killed or frozen node about StaleNodeTimeout + HealthCheckPollingTime"
    echo "(12s with the rig's timings, 70s with Wolverine's defaults), a stopped node about HealthCheckPollingTime or less"
    echo "(2s, 10s). A stall: the actor kept its owner through the fault and committed nothing for a second or more."
    echo
    echo "| Timings | Slots | What | Fault behind it | Count | p50 | p95 | max |"
    echo "|---|---|---|---|---|---|---|---|"
    # group <tab> seconds, from every run's handovers.csv
    : > "$out/handovers.tsv"
    awk -F'\t' 'NR > 1' "$results" | while IFS=$'\t' read -r cell seed workers code seconds line vars known dir; do
      [[ -f "$dir/handovers.csv" ]] || continue
      timings=rig; slots=postgresql
      [[ "$vars" == *CHAOS_TIMINGS=default* ]] && timings=default
      [[ "$vars" == *CHAOS_TRANSPORT=rabbit* ]] && slots=rabbitmq
      awk -F, -v g="$timings|$slots" 'NR > 1 { print g "|" $1 "|" $2 "\t" $8 }' "$dir/handovers.csv" >> "$out/handovers.tsv"
    done
    cut -f1 "$out/handovers.tsv" | sort -u | while read -r group; do
      echo "| ${group//|/ | } | $(awk -F'\t' -v g="$group" '$1 == g { print $2 }' "$out/handovers.tsv" | sort -n | percentiles |
        awk -F'|' '{ print $4 " | " $1 "s | " $2 "s | " $3 "s" }') |"
    done
    echo
    echo "## Every run"
    echo
    echo "| Cell | Seed | Exit | Result |"
    echo "|---|---|---|---|"
    awk -F'\t' 'NR > 1 { print "| " $1 " | " $2 " | " $4 " | " $6 " |" }' "$results"
  } > "$summary"
  echo "$(date +%H:%M:%S) summary: $summary"
}

started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
skipped=

if [[ -n "${CHAOS_NIGHT_SUMMARIZE:-}" ]]; then
  [[ -f "$results" ]] || { echo "no results.tsv in $out" >&2; exit 2; }
  summarize
  exit 0
fi

trap 'echo "interrupted"; stop_driver; unpause; summarize; exit 130' INT TERM

printf 'cell\tseed\tworkers\texit\tseconds\tresult\tenv\tknown\tdir\n' > "$results"

if ! running "$database"; then
  echo "$database is not running: docker start $database" >&2
  exit 2
fi

if [[ "${CHAOS_NIGHT_NO_BUILD:-}" != "1" ]]; then
  MSBUILDDISABLENODEREUSE=1 dotnet build "$here" -c Release > "$out/build.log" 2>&1 || { echo "the build failed, see $out/build.log" >&2; exit 2; }
fi

deadline=$(($(date +%s) + $(awk -v h="$hours" 'BEGIN { printf "%d", h * 3600 }')))
round=0

while [[ $(date +%s) -lt $deadline ]]; do
  seed=$((seed0 + round))
  ran=0
  for cell in "${cells[@]}"; do
    [[ $(date +%s) -lt $deadline ]] || break
    IFS='|' read -r name seconds workers vars known <<< "$cell"

    if [[ -n "${CHAOS_NIGHT_CELLS:-}" && " $CHAOS_NIGHT_CELLS " != *" $name "* ]]; then continue; fi

    need=
    [[ "$vars" == *CHAOS_TRANSPORT=rabbit* ]] && need=wolverine-rabbitmq-1
    [[ "$vars" == *CHAOS_TOXIPROXY=1* ]] && need=wolverine-toxiproxy
    if [[ -n "$need" ]] && ! running "$need"; then
      [[ "$skipped" == *" $name"* ]] || skipped="$skipped $name"
      continue
    fi

    dir="$out/$name-$seed"
    mkdir -p "$dir"
    unpause
    echo "$(date +%H:%M:%S) $name, seed $seed: $vars"
    ran=$((ran + 1))

    env CHAOS_ACTORS=1 CHAOS_ACTOR_ALLOW="$allow" CHAOS_SCHEMA="$schema" CHAOS_DIR="$dir" $vars \
      dotnet "$dll" driver "$seconds" "$workers" "$seed" > "$dir/driver.log" 2>&1 &
    driver=$!

    # The chaos, the settling (which gives up after three minutes without progress) and room to spare
    limit=$(($(date +%s) + seconds + 900))
    while kill -0 "$driver" 2>/dev/null && [[ $(date +%s) -lt $limit ]]; do sleep 5; done

    if kill -0 "$driver" 2>/dev/null; then
      stop_driver
      code=124
      line="HUNG: the driver was still running $((seconds + 900))s after it started"
    else
      wait "$driver"
      code=$?
      driver=
      line=$(head -n 1 "$dir/report.txt" 2>/dev/null)
      [[ -n "$line" ]] || line=$(grep -m 1 'ABORTED' "$dir/driver.log" || echo "no report, see driver.log")
    fi

    unpause

    # The next run drops the schema, so a run that is not clean keeps its ledger
    if [[ $code -ne 0 ]]; then
      docker exec "$database" pg_dump -U postgres -n "$schema" -n "${schema}_queues" postgres 2>/dev/null |
        gzip > "$dir/ledger.sql.gz"
    fi

    # No field is ever empty: read would fold two tabs into one
    printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$name" "$seed" "$workers" "$code" "$seconds" "$line" "$vars" "${known:--}" "$dir" >> "$results"
    echo "$(date +%H:%M:%S)   exit $code: $line"
  done
  round=$((round + 1))

  # Every cell filtered out or skipped: nothing to wait for
  [[ $ran -gt 0 ]] || break
done

summarize
