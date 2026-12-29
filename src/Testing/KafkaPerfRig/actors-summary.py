#!/usr/bin/env python3
"""GH-6936: summarise the actor cells.

  actors-summary.py row <tsv> <cell> <arm> <store> <round> <run-dir>   append one row per node of a run
  actors-summary.py aggregate <tsv>                                     median and spread over the rounds
  actors-summary.py reminders <tsv> <cell> <arm> <round> <run-dir>     append one reminders row
"""
import json
import os
import statistics
import sys

COLUMNS = ["cell", "arm", "store", "round", "node", "consumed_per_sec", "published", "handled", "total_p50_ms",
           "total_p95_ms", "total_p99_ms", "total_max_ms", "mailbox_wait_p50_ms", "mailbox_wait_p99_ms",
           "execution_mean_ms", "execution_p50_ms", "execution_p99_ms", "handler_p50_ms", "to_pipeline_p50_ms",
           "before_handler_mean_ms", "after_handler_mean_ms", "after_handler_p50_ms", "after_handler_p99_ms",
           "pipeline_span_mean_ms", "db_after_handler_mean_ms", "statements_after_handler", "slow_total_p50_ms",
           "slow_total_p99_ms"]

REMINDER_COLUMNS = ["cell", "arm", "round", "actors", "seed_s", "start_ms", "reminders_loaded_ms", "cpu_ms_per_s",
                    "alloc_mb_per_s", "fired", "fired_per_s", "expected_per_s", "all_fired_after_start_ms",
                    "lateness_p50_ms", "lateness_p95_ms", "lateness_p99_ms", "lateness_max_ms", "delivery_p50_ms",
                    "delivery_p99_ms", "mailbox_wait_p50_ms", "mailbox_wait_p99_ms", "execution_mean_ms",
                    "execution_p50_ms", "execution_p99_ms", "since_start_p50_ms", "since_start_p99_ms",
                    "since_start_max_ms", "poll_takedue_ms", "poll_takedue_1pct_ms", "poll_nextdue_ms", "errors",
                    "dead_letters"]


def load(path):
    try:
        with open(path) as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def g(d, *keys):
    for k in keys:
        if not isinstance(d, dict) or k not in d:
            return ""
        d = d[k]
    return d


def header(path, columns):
    if not os.path.exists(path) or os.path.getsize(path) == 0:
        with open(path, "w") as f:
            f.write("\t".join(columns) + "\n")


def row(tsv, cell, arm, store, rnd, out):
    header(tsv, COLUMNS)
    for name in sorted(os.listdir(out)):
        if not (name.startswith("actor-") and name.endswith("-summary.json")):
            continue
        node = name[: -len("-summary.json")]
        s = load(os.path.join(out, name))
        m = load(os.path.join(out, f"{node}-actor-metrics.json"))
        t = load(os.path.join(out, f"{node}-stage-split.json"))
        small = s.get("small", {})
        slow = s.get("slow", {})
        statements = g(t, "statements_after_handler_per_message")
        statements = ";".join(f"{k}={v}" for k, v in statements.items()) if isinstance(statements, dict) else ""
        values = [cell, arm, store, rnd, node, g(small, "consumed_per_sec"), g(s, "scenario", "published"),
                  g(small, "count"), g(small, "total_ms", "p50"), g(small, "total_ms", "p95"),
                  g(small, "total_ms", "p99"), g(small, "total_ms", "max"), g(m, "mailbox_wait_ms", "p50"),
                  g(m, "mailbox_wait_ms", "p99"), g(m, "execution_ms", "mean"), g(m, "execution_ms", "p50"),
                  g(m, "execution_ms", "p99"), g(m, "handler_ms", "p50"), g(t, "to_pipeline_ms", "p50"),
                  g(t, "before_handler_ms", "mean"), g(t, "after_handler_ms", "mean"), g(t, "after_handler_ms", "p50"),
                  g(t, "after_handler_ms", "p99"), g(t, "pipeline_span_ms", "mean"),
                  g(t, "db_after_handler_ms", "mean"), statements, g(slow, "total_ms", "p50"),
                  g(slow, "total_ms", "p99")]
        with open(tsv, "a") as f:
            f.write("\t".join(str(v) for v in values) + "\n")


def reminders(tsv, cell, arm, rnd, out):
    header(tsv, REMINDER_COLUMNS)
    s = load(os.path.join(out, "actor-reminders-summary.json"))
    values = [cell, arm, rnd, g(s, "actors"), g(s, "seedSeconds"), g(s, "startAsyncMs"), g(s, "remindersLoadedMs"),
              g(s, "cpuMsPerSecond"), g(s, "allocatedMbPerSecond"), g(s, "fired") or g(s, "firedInWindow"),
              g(s, "firedPerSecond"), g(s, "expectedPerSecond"), g(s, "allFiredAfterStartMs"),
              g(s, "handlerLatenessMs", "p50"), g(s, "handlerLatenessMs", "p95"), g(s, "handlerLatenessMs", "p99"),
              g(s, "handlerLatenessMs", "max"), g(s, "deliveryLatenessMs", "p50"), g(s, "deliveryLatenessMs", "p99"),
              g(s, "mailboxWaitMs", "p50"), g(s, "mailboxWaitMs", "p99"), g(s, "executionMs", "mean"),
              g(s, "executionMs", "p50"), g(s, "executionMs", "p99"), g(s, "handledAfterNodeStartMs", "p50"),
              g(s, "handledAfterNodeStartMs", "p99"), g(s, "handledAfterNodeStartMs", "max"),
              g(s, "poll", "takeDueNothingDueMs"), g(s, "poll", "takeDueOnePercentDueMs"), g(s, "poll", "nextDueMs"),
              g(s, "errorsLogged"), g(s, "deadLetters")]
    with open(tsv, "a") as f:
        f.write("\t".join(str(v) for v in values) + "\n")


def aggregate(tsv):
    """Median, and min-max as the spread, of every numeric column over the rounds of one configuration"""
    with open(tsv) as f:
        lines = [l.rstrip("\n").split("\t") for l in f if l.strip()]
    if not lines:
        return
    cols = lines[0]
    rows = [dict(zip(cols, l)) for l in lines[1:]]
    keys = [c for c in ("cell", "arm", "store", "node") if c in cols]
    groups = {}
    for r in rows:
        groups.setdefault(tuple(r.get(k, "") for k in keys), []).append(r)

    numeric = [c for c in cols if c not in keys and c not in ("round", "statements_after_handler")]
    print("\t".join(keys + ["rounds"] + [f"{c} (median [min-max])" for c in numeric]))
    for key, members in groups.items():
        out = list(key) + [str(len(members))]
        for c in numeric:
            vals = []
            for r in members:
                try:
                    vals.append(float(r.get(c, "")))
                except ValueError:
                    pass
            if not vals:
                out.append("")
            elif len(vals) == 1:
                out.append(f"{vals[0]:g}")
            else:
                out.append(f"{statistics.median(vals):g} [{min(vals):g}-{max(vals):g}]")
        print("\t".join(out))


if __name__ == "__main__":
    command = sys.argv[1]
    if command == "row":
        row(*sys.argv[2:8])
    elif command == "reminders":
        reminders(*sys.argv[2:7])
    elif command == "aggregate":
        aggregate(sys.argv[2])
    else:
        sys.exit(__doc__)
