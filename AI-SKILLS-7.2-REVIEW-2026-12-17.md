# ai-skills PRs for Wolverine 7.2: morning review (12/17)

Six PRs are open on JasperFx/ai-skills. None is merged and nothing is released.

- **CI:** ai-skills runs no checks on pull requests. Each branch passed the repo's own checks instead: `node scripts/generate-docs.mjs`, and `npx skills add ./skills --list` (141 skills).
- **Conflicts:** a trial merge of all six branches onto main had no conflicts, and `docs:generate` changed nothing afterwards.

## The PRs

| PR | Topic | Main skills touched |
|---|---|---|
| [#608](https://github.com/JasperFx/ai-skills/pull/608) | Parent/child sagas (#5669, #6731) | wolverine-handlers-sagas (new `references/parent-child-sagas.md`), wolverine-handlers-efcore (`MapSagaLinks()`), critterwatch-sagas |
| [#610](https://github.com/JasperFx/ai-skills/pull/610) | DCB `.Of<>()`, `BoundaryDisagreement`, HotelManagement scaffold fixes | the four SDD skills, marten-advanced-dynamic-consistency-boundary, troubleshooting-build-diagnostics |
| [#607](https://github.com/JasperFx/ai-skills/pull/607) | Declarative query batching (#6729), `Stream*` JSON casing (#6716) | declarative-persistence, refactor-to-batched-loads, http-marten-integration, new-project-polecat |
| [#609](https://github.com/JasperFx/ai-skills/pull/609) | Bobcat 1.5.x and the 7.2 tracking APIs | bobcat-authoring, bobcat-troubleshooting, testing-integration, resiliency-policies |
| [#611](https://github.com/JasperFx/ai-skills/pull/611) | Serverless testing and AOT follow-ups. Closes #581, #582 | messaging-serverless, aot-and-trimming |
| [#612](https://github.com/JasperFx/ai-skills/pull/612) | Open issues from the sample reviews, plus current versions. Closes #580, #591; Refs #583 | many; includes "Landing on 7.2" in migration-v6-to-v7 |

**Merge order:** #612's issue closures rely on pieces that landed in #607 and #610, so merge those three together.

## Open issues

| Issue | Status |
|---|---|
| #580 | Covered by #607 and #612. Item 2 was already on main. |
| #581 | Covered by #611. |
| #582 | Covered by #611. The malformed-body probe expects **422** on 7.2, not the 400 the issue says. |
| #583 | Covered except the tutorial link. The jasperfx.net DCB tutorial doesn't exist yet (jasperfx-net-website#16), so the PR says "Refs", not "Closes". |
| #591 | Items 2 and 4 were already on main. The rest are in #610 and #612. `StreamAppend` shipped as `Storage.AppendEvents<T>`. |

## Decisions for Jeremy

1. **`DateTimeOffset now` vs `TimeProvider`.** Wolverine generates `now` as `DateTimeOffset.UtcNow`, so Bobcat's shared clock never reaches it. That conflicts with #583's advice to use `now` instead of `TimeProvider`.
   - **What the skills say now:** prefer `now` in pure handlers, and use `TimeProvider` when a spec controls the date.
   - **Question:** should Wolverine source `now` from `TimeProvider`? That would be a Wolverine feature, not yet filed.
2. **Tag-member mismatch.** My brief to the agent said a `ByTag<T>()` vs `ByTag<T>(nameof(...))` mismatch defeats the boundary comparison. The JasperFx 3.30 code says otherwise: the mismatch shows up as a role-`Reads` disagreement, and the event types are still compared. The skills follow the code, so **my brief was wrong**.
3. **Blanket retry removed.** The DCB skill on main suggested `opts.OnException<DcbConcurrencyException>().RetryTimes(3)`. #612 replaces it with "ask the user, and scope any retry to the deciding handler". This matches the no-blanket-retry rule.
4. **"Landing on 7.2" in the migration skill** lists the 7.1 and 7.2 defaults from the release notes. The agent didn't re-verify every 7.0 statement in that skill.
5. **Unreleased Polecat/Fisher fixes (#607).** polecat#1238 and fisher#778 are merged but not released, so the casing text says "after Polecat 6.2.0 / Fisher 2.1.0". Pin the real versions when they ship.
6. **Inferences in #608** that no Wolverine test confirms:
   - routing child reports to a partition with the closed generic `ChildSagaCompleted<X>`;
   - "nothing fails without `MapSagaLinks()`".
7. **#611:**
   - The AOT trim suppressions sit on a `runCommands` wrapper, which differs from the Wolverine AOT docs and sample.
   - The serverless reset uses `ClearAllWolverineStorageAsync()` rather than the issue's `ResetResourceState()`. #612 makes the same choice.
8. **Release notes.** The draft for the next release (probably 1.20.0) covers everything since V1.19.0, including #573–#606 and #607–#612:
   [RELEASE-NOTES-AI-SKILLS-NEXT-DRAFT.md](RELEASE-NOTES-AI-SKILLS-NEXT-DRAFT.md), next to this file.

   The PRs don't touch `docs/release-notes/1.20.0.md`, so that fragment gets written at release time from this draft.
