# AOT suppression audit (GH-4810)

**Measured 2026-10-04 against `main` at `e91c4a4d1`.** This is the measurement GH-4810 asked for before
any gate gets built:

> take the suppressions in `Wolverine` and the five relational stores, classify each one policy-time vs
> codegen-time by the #4765 rule, and count how many are wrong today. If the answer is "a handful", the
> cheap suppression-audit test is enough. If it is "many", the analyzer earns its keep.

**The answer is "many."** Of 284 `[UnconditionalSuppressMessage]` attributes in scope, 89 justify
themselves with a reachability claim, and roughly **62 of those 89 are false** — the member they sit on
does run in a native image. Across 26 files in 6 assemblies.

## The rule being applied

From GH-4765, measured rather than reasoned (see `reference_only_a_policy_placed_frame_needs_an_aot_root`):

> A reflectively-closed frame needs an AOT root **only** if a **policy** places it. A frame built during
> code generation is both unreachable in a native image and uncollectable by the `IAotRootSource` hook.

The dividing line is which side of this boundary the enclosing member is reached from:

| Side | Entry points | Runs in a native image? |
|---|---|---|
| **Codegen** | `ICodeFile.AssembleTypes` → `Chain.DetermineFrames`, `Frame.GenerateCode`, `IVariableSource.Create`, `Frame.FindVariables`, deferred `UseReturnAction` lambdas | **No.** `StaticTypeLoader.Initialize` calls only `AttachTypesSynchronously` and never `AssembleTypes`. |
| **Policy** | `IHandlerPolicy.Apply`, `IChainPolicy.Apply`, `IEndpointPolicy.Apply`, `ModifyChainAttribute.Modify`, `WolverineParameterAttribute.Modify`, `IPersistenceFrameProvider.ApplyTransactionSupport`, `Endpoint.Compile()` | **Yes.** `HandlerChain.cs:316-332` — `ICodeFile.AttachTypesSynchronously` calls `applyCustomizations`, so the Static attach path *is* the policy pass. |

A justification saying "codegen time only, so this never fires in a native image" is therefore **true on
the codegen side and false on the policy side**, and the two are frequently the same method reached from
two different callers. `SagaChain.cs` is the canonical near-miss: it calls `ApplyTransactionSupport` from
`DetermineFrames`, which is codegen-only, while `AutoApplyTransactions` calls the identical method from a
policy. Same method, opposite verdict, depending on the caller.

## Why the existing analyzers caught none of it

This is the crux, and it is why GH-4810 is a research task rather than a configuration change.

1. **The hazardous sites are deliberately suppressed**, and the suppression hides the true and the false
   cases identically. The analyzer cannot tell a policy-reached call from a codegen-reached one.
2. **ILC reports only an assembly-level rollup for dependencies** — `warning IL2104: Assembly 'Fisher'
   produced trim warnings`, naming no member. The runtime exception then advises inspecting warnings that
   point nowhere near the cause.
3. **The failures that matter are not warnings at all.** `[DynamicDependency]` over a value-type
   instantiation emits no diagnostic: the attribute is accepted, the root is emitted correctly, and ILC
   simply does not generate the code. A generic *virtual* method is the same — no warning, a hard
   `FailFast`.

## Scope and counts

Eight projects, all with trim analysis **on** (`IsAotCompatible=true`, which implies `EnableTrimAnalyzer`
+ `EnableAotAnalyzer`, and `Directory.Build.props` sets `TreatWarningsAsErrors`). There is no "suppression
in a project without analysis" category here — every one is live.

| Project | Suppressions |
|---|---|
| `src/Wolverine` | 202 |
| `Wolverine.EntityFrameworkCore` | 51 |
| `Wolverine.Postgresql` | 9 |
| `Wolverine.SqlServer` | 6 |
| `Wolverine.Sqlite` | 5 |
| `Wolverine.MySql` | 5 |
| `Wolverine.Oracle` | 4 |
| `Wolverine.RDBMS` | 2 |
| **Total** | **284** |

By rule: IL3050 ×86, IL2026 ×82, IL2070 ×28, IL2072 ×21, IL2067 ×20, IL2075 ×18, IL2060 ×5, then a tail
of single digits.

Not counted above but the same bug class, worth a second pass: `Wolverine.Marten/GlobalSuppressions.cs`
(14), `Wolverine.Polecat` (10), `Wolverine.Fisher` (10), `Wolverine.RavenDb` (11), `Wolverine.CosmosDb`.

## The classification

89 suppressions make a reachability claim. Grouped by cluster, with the caller that decides the verdict:

### POLICY-REACHABLE — the justification is false (~62)

| Cluster | Count | Reached from | Claim made |
|---|---|---|---|
| `AggregateHandling.cs` | 14 | `WriteModelAttribute.cs:183`, inside `Modify` | "this is the dynamic codegen path" |
| `HandlerChain.cs` | 7 | `AttachTypesSynchronously` (`:316`) and `HandlerGraph.cs:305` | "AOT consumers run pre-generated handlers via `TypeLoadMode.Static` so the reflective close never fires" |
| `EFCorePersistenceFrameProvider.cs` + its 4 frames | 8 | `ApplyTransactionSupport`, and `AllAttribute` / `QueryableAttribute` / `FromQuerySpecificationAttribute` `Modify` | "Dynamic-mode codegen path" |
| `WriteModelAttribute` / `DcbModelAttribute` / `FromQuerySpecificationAttribute` / `ReadModelAttribute` / `DeciderFunctionAttribute` | 14 | their own `Modify` overrides | "at codegen time" |
| The 4 store `SagaSchemaFor` sites (SqlServer, Postgresql, Sqlite, MySql) | 4 | `LightweightSagaPersistenceFrameProvider.cs:53`, inside `ApplyTransactionSupport` (`:31`) | "Called at codegen time under the JIT, so it does not execute in a native image at all" |
| `LightweightSagaPersistenceFrameProvider.cs` | 3 | `ApplyTransactionSupport`, `CanPersist` | "during Dynamic codegen" |
| `Chain.cs` | 3 | the `HandlerChain` constructor, and `applyCustomizations` | "member walk fires at codegen time only" |
| `ISideEffect.cs` + `EfCoreOpFrames.cs` | 5 | `SideEffectPolicy.Apply` | "the closure fires only at codegen time" |
| `ApplyAncillaryStoreFrame.cs`, `FlushOutgoingMessages.cs`, `HandlerCall.cs`, `DeclarativeLoadDependencies.cs`, `InMemoryPersistenceFrameProvider.cs:56` | 5 | `ApplyTransactionSupport`, `EntityAttribute.Modify`, startup inbox routing | various |

Two of these are contradicted by prose **in the same file**, which is the signature of a defect class that
regenerates faster than review catches it:

- `ApplyAncillaryStoreFrame.cs:7-8` — *"AOT consumers pre-generate via `TypeLoadMode.Static` so the
  reflective close never fires"* — sitting eleven lines above its own XML doc: *"That still happens at
  startup under `TypeLoadMode.Static`, generated code or not."*
- `HandlerChain.cs:314` — *"AOT consumers run pre-generated handlers via `TypeLoadMode.Static` so the
  reflective close never fires"* — decorating `ICodeFile.AttachTypesSynchronously`, which **is** the
  `TypeLoadMode.Static` path.

### CODEGEN-ONLY — the justification is correct (~22)

`SagaStorageVariableSource` and `LoggerVariableSource` (`IVariableSource.Create`); `LoadSagaOperation` and
`SagaOperation` (`FindVariables`); `EventCaptureFrames` and `BoundaryEventCaptureFrames`
(`IReturnVariableAction.Frames()`); `InMemoryPersistenceFrameProvider:74,103,134,136` (deferred
`UseReturnAction` lambdas and `SagaChain.DetermineFrames`); `HandlerDiscovery:181` and
`HandlerRegistry:208` (both guarded by `DynamicCodeBuilder.WithinCodegenCommand`);
`EnrollAndFetchSagaStorageFrame:39` (policy-reachable and correctly says so, citing its own root);
`HandlerGraph.PreBuiltTypes.cs:108`; `RegisterEventsFrame:46`.

### UNCLEAR (~11)

Members that genuinely do run in a native image, but whose justification is a **rooting** claim ("known by
construction", "the constructors are emitted by codegen and preserved") rather than an unreachability
claim — sloppy phrasing, where "at codegen time" means "when the type became known". A naive gate would
flag these; a well-tuned one should not. `HandlerDiscovery:306,309`, `HandlerRegistry:226`,
`HandlerChain:308,310,312,624`, `EfCoreStorageActionApplier:19,21`.

Also dead rather than unclear: `BatchedLoadEntityFrame:24` is constructed only from tests, and
`ConnectionSource.cs:42`'s `ConnectionFrame<T>` has no construction site anywhere in `src/`.

## The asymmetry worth staring at

**~62 false "never runs in a native image" justifications, against 3 production `IAotRootSource`
implementations** (`ApplyAncillaryStoreFrame<T>`, `EnrollAndFetchSagaStorageFrame`,
`CreateTenantedDbContext<T>`). If even a fraction of the 62 are genuinely missing roots rather than merely
mis-worded, the hook is under-populated by an order of magnitude.

That said: a false justification is **not** the same as a live bug. Most of the 62 are reached from policy
*and* happen to be safe, either because the instantiation is over a reference type (canonical sharing
carries it) or because generated code names the closed type statically. The measurement says the *stated
reason* is wrong, which is what made this class invisible — not that there are 62 crashes waiting.

## Recommendation

**Build the analyzer, not the suppression-audit test** — the measurement is what decides this, per the
issue's own gate. At 62 wrong out of 89, a baseline-and-ratchet test would be freezing a mostly-wrong
corpus as "known good" and would still not tell anyone which entries are dangerous.

Ordered by expected value per unit of effort:

1. **A Roslyn analyzer encoding the policy-vs-codegen rule.** The reachability test is mechanical:
   `ICodeFile.AssembleTypes` on one side versus `IHandlerPolicy` / `ModifyChainAttribute` /
   `IPersistenceFrameProvider.ApplyTransactionSupport` on the other. Flagging a
   `CloseAndBuildAs`/`MakeGenericType` reachable from the policy side **without** a corresponding
   `IAotRootSource` contribution would have caught #4803 and #4805 blocker 2 at compile time. Cost: a new
   analyzer project to ship and maintain.

2. **A "root was emitted but not generated" check.** For each type named in the emitted rooting block,
   assert it survives in a published native image. This is the only candidate that could have caught
   #4805 blocker 1a, because that failure produces no diagnostic at any earlier stage. Needs a published
   image, so it is a smoke refinement rather than a static gate — but a *generic* one, driven by the
   rooting block instead of by hand-written scenarios.

3. **Give `CIAotSmoke` teeth.** Unrelated to static analysis, and nearly free: the target is
   `.ProceedAfterFailure()`, so every lane in it — including the store-backed one added in #4809 — reports
   red without blocking a merge.

4. **Correct the ~62 justifications.** Mechanical, near-zero-risk (comment and attribute strings only),
   and it stops the code asserting something untrue. Worth doing whether or not an analyzer lands, but it
   buys no enforcement on its own.

Prefer de-genericizing over rooting wherever the generic buys only a typed delegate. GH-4805 did it for
the saga frame and GH-4811 for the partitioning and deduplication accessors; in both cases the hazard was
deleted rather than worked around. GH-4848 did it for `MessageRouter<T>` / `EmptyMessageRouter<T>`,
which had been the canonical "rooted per message type" example since GH-4287: the routers take the message
`Type` as an argument now, the per-message router roots and the `_frameworkRouterFactories` table are gone,
and the suppressions on `RoutingFor` / `PrepopulateRoutingCache` were deleted rather than reworded. The
value-type case (a handler returning `Guid`) was the one no root could ever have reached.

## Reproducing the counts

```bash
rg -n -U --glob '*.cs' '\[UnconditionalSuppressMessage\((?s:.*?)\)\]' \
  src/Wolverine src/Persistence/Wolverine.RDBMS src/Persistence/Wolverine.SqlServer \
  src/Persistence/Wolverine.Postgresql src/Persistence/Wolverine.Sqlite \
  src/Persistence/MySql/Wolverine.MySql src/Persistence/Oracle/Wolverine.Oracle \
  src/Persistence/Wolverine.EntityFrameworkCore
```

The 284/89 split came from a bracket-balancing walk over those roots (gather lines from each
`UnconditionalSuppressMessage` hit until paren depth returns to zero, then match the justification against
the phrases *codegen time*, *never fires*, *does not execute in a native image*, *pre-generated frames*,
*TypeLoadMode.Static*, *dynamic codegen*). The policy-vs-codegen verdict per cluster was traced by hand;
the largest clusters (`AggregateHandling`, `HandlerChain`, the four store `SagaSchemaFor` sites,
`ApplyAncillaryStoreFrame`, `LightweightSagaPersistenceFrameProvider`) were re-verified directly against
their callers.

## The rules these bugs reduced to

All measured in real native images with `Generating native code` asserted — every one of them passes under
the JIT, so a CoreCLR probe proves nothing.

- A reflectively-closed frame needs an AOT root **only** if a policy places it; a frame built during code
  generation is both unreachable in a native image and uncollectable by the hook.
- `[DynamicDependency]` preserves **metadata**, not **code** — a root over a value-type instantiation is
  silently ineffective. The roots that appear to work (`MessageRouter<T>`, `Applier<T>`) survive via
  reference-type canonical sharing.
- A generic **virtual** method cannot be rooted at all; the fix is a factory supplied by generated code. A
  generic method on a *non-generic interface* is fine.
- ILC substitutes `RuntimeFeature.IsDynamicCodeSupported` with `false` and removes the guarded branch, and
  the IL3050 analyzer honours the same guard — so guarding a reflective close with it both fixes the
  native image and lets the suppression be deleted rather than reworded (GH-4811).

## Which gate: the candidates measured (2026-12-12, `main` at `d8ee2632c`)

The second half of GH-4810: given the audit above, which CI-time gate would actually have caught this
class? Every candidate below was measured or prototyped on current `main`, and every one is judged
against the same historical list. The constraint throughout: no design may infer runtime behaviour by
reading method bodies (IL, decompilation, or Roslyn body analysis). A gate may check **declared**
structure, such as attributes, interfaces and call sites, or **observe** what actually ran.

### Where each historical failure actually ran

This table is what decides the analyzer question, and it comes straight from the stack traces in the
issues, not from reasoning.

| Bug | Failing operation | Entered from | In the issue's "policy" entry set? |
|---|---|---|---|
| #4752 | `CloseAndBuildAs` → `RegisterEventsFrame<T>` (constructor trimmed) | `AggregateHandling.Apply`, then a lambda passed to `UseReturnAction` and invoked synchronously | yes, but only if the analyzer knows when `UseReturnAction` calls its lambda |
| #4778 site 1 | `CloseAndBuildAs` → `Applier<UpdatedAggregate>` | **`HttpChain` constructor** → `applyAttributesAndConfigureMethods` | **no** |
| #4778 site 2 | `CloseAndBuildAs` → `FetchLatestByGuid<T>` | `IResponseAware.ConfigureResponse`, from the same constructor | **no** |
| #4803 | `CloseAndBuildAs` → `ApplyAncillaryStoreFrame<T>`, `CreateTenantedDbContext<T>` | `IPersistenceFrameProvider.ApplyTransactionSupport` | yes |
| #4805 blocker 1 | `EnrollAndFetchSagaStorageFrame<Guid, TSaga>`: value type, root inert | `SagaPersistenceChainPolicy.Apply` → a frame provider through its interface | yes, through interface dispatch |
| #4805 blocker 2 | generic **virtual** method `SagaSchemaFor<TSaga, TId>`: not a reflective close at all | message handling, not startup | no |
| fisher#384 | identity member trimmed; `MakeGenericMethod` → `BuildTypedProvider<TDoc, TId>` | Fisher's `StorageFor<T>`, another repository | no |
| #4847 | `CloseAndBuildAs` → `EmptyMessageRouter<IAotFisherMarkerOp>` (interface argument, no `typeof` token) | **`WolverineRuntime.StartAsync`** → `PrepopulateRoutingCache` | **no** |
| #4848 | `CloseAndBuildAs` → `EmptyMessageRouter<Guid>` (value type) | **`WolverineRuntime.StartAsync`** → `PrepopulateRoutingCache` | **no** |

**The dividing line is not "policy versus codegen". It is "codegen versus everything else."** Four of
the nine failures entered from a chain constructor or from runtime startup, which neither the issue's
entry set nor the audit's includes. An analyzer built on "reachable from policy" would have missed them
by definition. The codegen side is the small, well-bounded one: `ICodeFile.AssembleTypes` and what it
alone reaches. Everything else runs in a native image, whatever its name.

### The candidates

#### 1. Roslyn analyzer: policy-reachable close without a root (issue sketch 1)

- **Would have caught:** #4803 directly, and #4752 only with knowledge of when `UseReturnAction`
  invokes its lambda: 2 of 9. #4805 blocker 1 passes the rule as written, because its close **had** an
  `IAotRootSource` contribution; the root simply generated nothing. Flagging it would also mean knowing
  whether the saga id is a value type, and at that call site it is a runtime `Type`. The rule misses
  #4778, #4847 and #4848 by entry point, and #4805 blocker 2 and fisher#384 by kind.
- **False positives today:** about 60. The audit's 62 policy-reachable "codegen-only" claims are mostly
  safe (reference-type canonical sharing, or a closed type named in generated code). The analyzer flags
  each one, because whether a site is safe depends on facts the analyzer cannot see.
- **Cost:** high. It needs an interprocedural call graph across 6+ assemblies, through interface
  dispatch and delegates, plus a maintained entry-point list, plus the class/interface/value-type rule
  from the measurement comment.
- **Body inference:** **yes**. Reachability through lambdas and interface dispatch is exactly "what a
  method does at runtime". The same helper is on both sides of the line: the audit's table classes
  "deferred `UseReturnAction` lambdas" as codegen, and #4752's stack shows one running inside a policy.
- **Verdict:** not recommended. It is expensive, it can't see three of the four shapes that reached
  users or CI, and it breaks the no-inference rule.

#### 2. Suppression-claims test (issue sketch 2)

- **Measured:** the corpus is growing. In the same eight projects as the audit, using the same phrase
  list and walk, there were 290 suppressions and 90 reachability claims at `e91c4a4d1` (2026-10-04).
  Today there are **448 and 101**, across 45 files. A text test can enforce the *wording* of a claim but
  cannot check whether it is *true*: that needs candidate 1's reachability, or a runtime observation.
- **Would have caught:** none on its own. Each historical site would have passed by using different
  wording.
- **Verdict:** not a gate. Correcting the false claims (recommendation 4 above) is still worth doing.

#### 3. "Root emitted but not generated": `RootedTypes()` (issue sketch 3, as revised in its comments)

- **Would have caught:** #4805 blocker 1, whose root existed and was inert. For the interface-argument
  shape of #4847 it prevents rather than catches: it puts a `typeof` token on every rooted type. It
  cannot see an **unrooted** close, and none of #4752, #4778, #4803, #4847 or #4848 was in the rooting
  block when it failed.
- **Cost:** moderate: both registry emitters, a shared verification helper, the five native smokes, and
  regenerating the drift-gated pre-gen. **CI time:** seconds, inside the native lanes that already run.
  **Body inference:** none.
- **Verdict:** a sound complement to whatever gate is chosen, not the gate. Its design is already
  settled in the issue comments.

#### 4. Inert-root check over the emitted rooting block (new, static)

Rule 1a says a `[DynamicDependency]` over a value-type instantiation generates nothing, so a check could
refuse one at `codegen write` time.

- **Measured:** the 18 committed generated files that carry rooting attributes name 9 generic
  instantiations. Exactly one has a
  value-type argument: `DatabaseSagaSchema<AotSaga, System.Guid>` in `Wolverine.AotSmoke.Saga`. That
  root is inert, as rule 1a predicts, but harmless: the generated saga handlers name the same type in a
  `new` expression, and that static reference is what ILC compiles. So a naive check has **one false
  positive today**.
- **Would have caught:** #4805 blocker 1 only. **Cost:** tiny. **Body inference:** none; it reads only
  the emitted root list.
- **Verdict:** too narrow to be the gate.

#### 5. Close census: the JIT smokes run under an EventPipe type-load trace (new; prototyped)

The bug class is a runtime fact: a generic is closed reflectively while a native image runs. So observe
it, in a JIT run, which costs seconds where ILC costs minutes. The CoreCLR runtime emits
`TypeLoadStart/Stop` events, and EventPipe records a managed stack for each one. A closed generic whose
**first** load sits directly under `RuntimeType.MakeGenericType` or `MakeGenericMethod` was closed
reflectively, and the stack names the calling member. The gate is a checked-in census of the known
(open generic definition, calling member) pairs, each with a declared reason, such as "rooted by the
registry (GH-4778)" or "named statically in generated code (GH-4805)". A new pair fails the gate. No
source annotation is needed, nothing reads a method body, and nothing changes at runtime.

- **Baseline today:** the five container-free smokes (Saga, Http, Fisher, Static, Publish) produce
  **four Wolverine-owned pairs and one Fisher-owned pair**, after filtering BCL comparer creation
  (`IEquatable<T>` / `IComparable<T>`) and DI, options and logging closes:

  | Open generic | Closed at | Why it is safe today |
  |---|---|---|
  | `Applier<T>` | `Chain<,>.tryApplyResponseAware` | rooted by the handler and HTTP registries (GH-4778) |
  | `HttpChain.Applier<T>` | `HttpChain.tryApplyAsEndpointMetadataProvider` | rooted by the HTTP registry (GH-4825, GH-4841) |
  | `ISagaStorage<>`, `ISagaStorage<,>` | `LightweightSagaPersistenceFrameProvider.CanPersist` | a `Type` lookup only; the generated handler names the closed interface |
  | `DatabaseSagaSchema<,>`, `IDatabaseSagaSchema<>`, `IDatabaseSagaSchema<,>` | `SqliteMessageStore.SagaSchemaCodegenFor` | named in generated code (GH-4805) |
  | `Event<>`, `IEvent<>` (Fisher) | `FisherEventType.CompileWrapper` | Fisher's own, at append time |

- **Proven on a reverted fix:** with GH-4805's fix reverted (the saga frame closed with `CloseAndBuildAs`
  in the frame provider again, under its original "codegen time" suppression), the Saga smoke still
  **passes** on CoreCLR. The census then reports a new pair,
  `EnrollAndFetchSagaStorageFrame<System.Guid, AotSaga>` closed at startup from the frame provider,
  in a two-second run. That is the exact failure the native lane needed an ILC publish to show.
- **Would have caught,** given the shape in a JIT smoke: #4752, #4778 (both sites), #4803, #4805 blocker
  1, #4847, #4848 and #4825's `HttpChain.Applier<Results<…>>`, whatever entered them, because the
  census does not care whether the caller is a policy, a constructor or `StartAsync`. **It misses**
  #4805 blocker 2 (a generic virtual method is not a reflective close), metadata-only trimming (#4825's
  `findMethod` and `Envelope.Id`, fisher#384 stage 1), and #4825's globalization failure. Those stay
  with the native lanes. `MakeGenericMethod` closes that never load a new *type* (fisher#384 stage 2)
  would need the JIT keyword's method-load events as well, which were not measured.
- **What it adds over the native lanes, which run the same scenarios:** every close is reported at
  once, rather than one crash per publish. A close that passes natively only by luck, such as a
  reference type carried by canonical sharing, is flagged before the luck runs out. Most important, a
  new **shape** costs a handler in a JIT app instead of a native lane. That removes the issue's own
  objection: "adding a lane per shape does not scale, and ILC takes minutes per lane."
- **Cost:** a small trace reader (about 80 lines with `Microsoft.Diagnostics.Tracing.TraceEvent`), the
  census file, and wiring into `CIAotSmoke`'s JIT section. **CI time:** about 1 s to collect and under
  1 s to read per smoke on a developer Mac, on top of builds the JIT lanes already do.
  **Body inference:** none. It observes what ran and checks it against a declared list.
- **Known blind spot:** first-load attribution. A reflective close of a type that something else already
  loaded fires no event. That is mostly the safe case, because a static reference means ILC compiles the
  type too, but it is a blind spot.

#### 6. A declared codegen-only guard, exercised on CoreCLR (new; switch measured)

Write the codegen-only claim as code instead of a suppression: a site that truly runs only during code
generation is guarded by `RuntimeFeature.IsDynamicCodeSupported` (the GH-4811 shape) and throws a named
exception otherwise. ILC strips the branch, the analyzer honours the guard so the suppression is deleted,
and a false claim becomes a test failure in a JIT run with dynamic code switched off.

- **Measured:** CoreCLR honours
  `System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported=false` from `runtimeconfig.json`
  (`MakeGenericType` still works), and the Fisher, Saga and Http JIT smokes all **pass** with it off.
  So the check is runnable today, without ILC.
- **Would have caught:** false codegen-only claims at sites a smoke reaches: #4752 and #4803, both of
  which carried one. It would not catch #4805 blocker 1, whose suppression made a rooting claim, or
  #4778, #4847 and #4848, which made no codegen-only claim.
- **Risk, and why it is a design call:** guarding a site whose claim is **false** but whose shape no
  smoke covers turns today's "works by canonical sharing" into a named crash in a user's native image.
  So the 101 claims must be split into true (guard) and false (reword as a rooting claim) **before**
  any guard lands, which is the audit's ~62/~22/~11 split done per site.

#### 7. A generic-virtual-method rule (new; measured, rejected)

Aimed at #4805 blocker 2. The shipping assemblies declare **49** generic virtual or interface methods
(41 in `Wolverine.dll`). Almost all are public API: `IMessageBus.InvokeAsync<T>`, `IPolicies`, `IChain`.
A GVM fails only when it is dispatched from a context ILC cannot see, which no declaration shows.
Not a gate; this shape stays with the native lanes.

### Recommendation

**The close census (5) is the gate, with `RootedTypes()` (3) as its complement.** The census is the only
candidate that is indifferent to *where* a close is entered, needs no source annotation and no
body inference, and runs in seconds. It is proven against a reverted historical fix and has a
five-entry baseline today. `RootedTypes()` covers the half the census cannot judge, whether a root
that does exist actually generates code, and it is already designed.

**Not built here, because it needs these decisions from Jeremy:**

1. **Accept an observed gate in place of a static one.** The census runs the smokes; it is not static
   analysis. It is a CI-time check that needs no native image.
2. **Tooling.** Either in-process EventPipe (`Microsoft.Diagnostics.NETCore.Client` plus `TraceEvent` as
   build dependencies, a session on the smoke's own process) or the `dotnet-trace` global tool in CI.
3. **The census file.** Its location (for example `build/aot-startup-closes.txt`), its key (open generic
   definition plus calling member, as prototyped), one reason per entry, and whether the noise filter
   for BCL comparers and `Microsoft.Extensions` DI/options/logging closes is hard-coded or listed.
4. **Scope.** Run it on the five container-free smokes only, or also add a JIT-only "shape zoo" smoke,
   which is where the coverage gain is. The zoo shapes no native lane has today: an `[AggregateHandler]`
   / decider chain, an EF Core multi-tenanted `DbContext`, value-type and `IAsyncEnumerable<T>` returns,
   and `int`/`long`/`string` saga ids.
5. **Blocking or advisory,** and in which target. `CIAotSmoke`'s JIT section is the natural home.

### Built (GH-4810, after the decisions above were made)

All five were decided as recommended and are on the PR that follows this section:

- **The census:** `build/StartupCloseCensus.cs`, an in-process EventPipe session on each smoke, started
  suspended so the trace sees the host from its first type load. The checked-in list is
  `build/aot-startup-closes.txt`. It runs blocking in `CIAotSmoke`'s JIT section, and `./build.sh
  AotCloseCensus` runs it alone in about 25 s. Noise is decided by which library made the reflective call:
  the BCL and `Microsoft.Extensions` closing for themselves (DI, reflection-mode System.Text.Json,
  compiled `Regex`, comparer creation) are not Wolverine's to list.
- **The zoo:** `src/Testing/Wolverine.AotSmoke.Zoo`, JIT-only and drift-gated. It confirmed the
  `AggregateVersioning<TCommand>` prediction below on CoreCLR, and a native publish confirmed it (GH-6478). A handler returning `int` or `long` is not a
  shape at all: discovery has always excluded a method returning a primitive.
- **`RootedTypes()`:** on both generated registries, emitted from the same list as the
  `[DynamicDependency]` companion. The native smokes check it with `AotRootVerification.Verify`.
- **Proven:** with GH-4805's fix reverted, every smoke still exits 0 and the census fails on
  `EnrollAndFetchSagaStorageFrame<Guid, …>` in both the Saga smoke and the zoo.

### Found along the way

- **Confirmed and filed as GH-6478** (it started as the prediction below): with an `[AggregateHandler]` chain added
  to the Fisher native lane, a **reference-type** command crashed the image at startup with
  `MissingMethodException` on `AggregateVersioning<TCommand>`'s constructor, and the publish reported no
  warnings. It is worse than predicted: canonical sharing does not save it, because the constructor itself
  is trimmed. The census lists the close against the issue until it is fixed. The original prediction:
  `DeciderFunctionAttribute.Modify` →
  `AggregateHandling.DetermineAggregateIdAndVersion` → `DetermineVersionMember` closes JasperFx's
  `AggregateVersioning<T>` over the **command** type with `CloseAndBuildAs`. That happens during attribute
  application, so at startup under `TypeLoadMode.Static`. Its suppressions say "at codegen time" and
  "codegen time only". **No native lane has an aggregate-handler chain**, so this close has never run in
  a native image in CI. A reference-type command most likely survives through canonical sharing; a
  `record struct` command would have no template. It is not filed, because it has not been measured in
  a native image. It is the first shape a zoo smoke should carry.
- The `DatabaseSagaSchema<AotSaga, System.Guid>` root in the Saga lane's rooting block is inert (rule 1a)
  and redundant. The generated handler's `new` expression is what keeps that instantiation alive.

### Reproducing the census

```bash
# one smoke; repeat per project. The smoke must already be built (Release, net10.0).
dotnet-trace collect --providers "Microsoft-Windows-DotNETRuntime:0x8000000000:5" -o smoke.nettrace \
  -- dotnet src/Testing/Wolverine.AotSmoke.Saga/bin/Release/net10.0/Wolverine.AotSmoke.Saga.dll
```

Then read it with `TraceLog.CreateFromEventPipeDataFile`. For every `TypeLoad/Stop` event whose
`TypeName` is a generic instantiation, walk `CallStack()`. Keep the event only if a `MakeGenericType` or
`MakeGenericMethod` frame appears with nothing but runtime or `System.*` frames above it, so the load was
caused *by* the reflective call. Then report the first frame below it that is not `System.*`,
`Microsoft.Extensions.*` or `JasperFx.Core.Reflection`. An `AssembleTypes` frame anywhere on the stack
marks the close as codegen-time.
