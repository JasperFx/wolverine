# Demo readiness: Wednesday 2026-12-02

Draft storyline and what each part needs before Wednesday. Every segment can run today from source and local
builds; only the "install it from NuGet" moments depend on releases. Ordered by the loop a viewer follows.

## Storyline (about 30 to 40 minutes)

| # | Segment | Shows | Vehicle | Ready? |
|---|---|---|---|---|
| 1 | **The board** | An eventmodelers.ai board (K9CRUSH) as the starting point; Example Mapping rules and questions | the K9CRUSH export in `CritterCrush/models` | Yes |
| 2 | **Import** | `critterstack import-event-model` writes stub records and one `EventModelDefinition` per chapter; `--json` callouts; `.Inferred()` hints | a fresh chapter of CritterCrush (19 remain unbuilt, so a real one is available) | From source: yes. From NuGet: needs critterstack 0.5.0 |
| 3 | **Specs from the model** | `dotnet run -- write-specs` turns board examples into Bobcat specs; unpassable examples come out marked | same chapter | Needs Wolverine #6081 (merge, then a local pack or rc.3) to avoid the hand workarounds |
| 4 | **Scaffold and implement** | `wolverine scaffold`, then an agent implements the slice with the `critterstack-sdd-*` skills until the specs pass | same chapter | Yes on rc.2 + Bobcat 1.2.4; cleaner with Bobcat 1.2.5 (#888–#892) |
| 5 | **The model in code** | `describe-event-model` (declared vs derived, hotspots, specs with bodies), the Mermaid and EM Spec exports | CritterCrush, 9 chapters | Yes |
| 6 | **A plan from the model** | `critterstack model plan`: one node per slice, gates per chapter, a review node; the plan page with Done folded and the table view | a demo critterstack instance | Yes, on a demo instance (see below) |
| 7 | **Watching agents work** | Bobcat runs tied to plan nodes and agent sessions; the run console; spec evidence turning nodes green | demo instance + a Claude session pointed at it | Needs a dry run (hooks must point at the demo port) |
| 8 | **The supervisor stream** | `await_events` / SSE: CI, package, node and session facts; an asserted observation confirmed by a sweep | demo instance | Needs a dry run |
| 9 | **Production view (optional)** | CritterWatch's declared-vs-observed Event Model | CritterWatch dev fleet | Only if you want it; not touched in this round |

## The demo critterstack instance

Your installed Stoat 0.6.x keeps 5526, and critterstack refuses to start while a Stoat answers there if it shares the
`~/.stoat` move. Run the demo instance the way `build/measure/measure.sh` does: its own `HOME` (a throwaway folder, so
no `~/.stoat` or `~/.critterstack` is touched) and its own port (not 5525–5527). The agent hooks and the
`critterstack` CLI then need that URL. A dry run settles the exact commands.

## Must happen before Wednesday

| Item | Owner | State |
|---|---|---|
| Bobcat 1.2.5 published | Bobcat session | in flight (#885/#887 left, then release) |
| Wolverine #6081 merged | your Wolverine agent | CI cancelled with the queue; needs a rerun |
| A Wolverine with #6081 the demo can use | you | rc.3, or a local pack for the demo machine only |
| **End-to-end dry run** of segments 2–8 on a fresh CritterCrush chapter against a demo instance, with a written runbook and every rough edge fixed or noted | a session (not started) | the biggest unknown; nothing has run all segments together yet |
| Docs a viewer may open (critterstack guide, Wolverine Event Modeling tutorial) read in your voice | you | about 30 markers across those two |

## Nice to have

- critterstack 0.5.0 on NuGet, so segment 2 can start with `dotnet tool install -g critterstack` (needs the
  trusted-publishing policy and a mark; the Bobcat forwarder already prints that install line).
- ai-skills 1.19.0 published, so the skills the agent uses in segment 4 are the released ones.
- A burst measurement on a quiet box for the performance slide (#21 / #22 numbers).
- The `SqliteException` waves traced (they show up as noise in any profiler shown live).

## Risks

- The org's GitHub Actions backlog: Bobcat's publish and any Wolverine release wait in it.
- Segment 7 depends on agent hooks reaching a non-default port; untested.
- CritterCrush's next chapters will hit the defects being fixed now; build the demo chapter on Bobcat 1.2.5 and a
  Wolverine with #6081, or pick a chapter the dry run shows is clean.
