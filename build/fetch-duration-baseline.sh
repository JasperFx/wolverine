#!/usr/bin/env bash
#
# Downloads the newest `test-ledger-run` artifact (aggregate.json + durations/) that a main run of
# tests.yml published, into the given directory, so runSupervised can feed Supervisor.KnownTestDurations
# — see build/TestDurations.cs for the whole loop. Best-effort by design: every failure path exits 0
# with nothing downloaded, and the build then balances lanes by test count exactly as before.
#
# It asks the artifacts API for the newest unexpired artifacts by NAME rather than walking the last few
# runs. The flakiness roll-up that publishes the artifact sits behind the CI_DIAGNOSTICS switch (see the
# top of tests.yml), and with it off no main run publishes one: walking the last few runs would find
# nothing after a handful of merges, while this keeps using the last baseline published before the switch
# went off until the artifact expires (90 days). A slightly older baseline beats none: a test it does not
# know is charged the median of the ones it does.
#
# Usage: fetch-duration-baseline.sh <dest-dir>
# Expects: GH_TOKEN (or a gh auth login), GITHUB_REPOSITORY; GITHUB_RUN_ID excluded when set.

set -uo pipefail

dest="${1:?usage: fetch-duration-baseline.sh <dest-dir>}"
repo="${GITHUB_REPOSITORY:-JasperFx/wolverine}"

# Newest first. A cancelled or partial run can publish an artifact without durations in it, hence
# several candidates rather than one.
candidates=$(gh api "repos/${repo}/actions/artifacts?name=test-ledger-run&per_page=30" \
  --jq '.artifacts[] | select(.expired == false and .workflow_run.head_branch == "main") | .workflow_run.id' \
  2>/dev/null | grep -v "^${GITHUB_RUN_ID:-none}$" | head -n 6)

for candidate in ${candidates}; do
  rm -rf "${dest}"
  if gh run download "${candidate}" --repo "${repo}" -n test-ledger-run -D "${dest}" >/dev/null 2>&1 \
     && find "${dest}" -name '*.durations.json' -type f 2>/dev/null | head -1 | grep -q .; then
    echo "duration baseline: run ${candidate}, $(find "${dest}" -name '*.durations.json' | wc -l | tr -d ' ') job file(s)"
    exit 0
  fi
done

rm -rf "${dest}"
echo "duration baseline: no unexpired test-ledger-run artifact from main — lanes will balance by count"
exit 0
