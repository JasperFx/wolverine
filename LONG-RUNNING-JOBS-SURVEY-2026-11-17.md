# Long-running jobs: survey of other tools, ideas, and sample scenarios

Date: 2026-11-17. Research only, no code changes.

Design under review (Wolverine): a job is a new kind of `IAgent`. The leader assigns it to exactly one
node and moves it if that node dies. Identity is a URI, `jobs://{type}/{name}[/v{version}]`. A job is
either discovered from code (inserted idempotently at startup, runs exactly once, completion persisted)
or requested at runtime (CritterWatch or app code). It reports status and "X of Y" progress and supports
pause, stop, restart and rewind. State lives in a baseline row in Wolverine storage (status, progress,
`Dictionary<string, object>` state, completion) and optionally in the job's own storage when the cursor
has to commit in the same transaction as the work.

Source quality note: most rows below were checked against the primary docs linked at the end. Items marked
"(from memory)" were not confirmed on a fetched page in this session and should be checked before they are
quoted in Wolverine docs. TickerQ and Coravel have thin coverage; see their sections.

---

## 1. Tool-by-tool

### MassTransit Job Consumers (Job Service)

- **Identity / run once.** `JobId` per submitted job (given at submission or taken from the request id);
  each run is an attempt with its own `AttemptId`, and `RetryAttempt > 0` on retries. There is no
  "completed once, never again" rule for ad hoc jobs: submitting a new `JobId` runs again. Recurring jobs
  are keyed by name (`AddOrUpdateRecurringJob(name, message, cron)`), and the next run is scheduled only
  after the current run finishes, which prevents overlap.
- **Checkpoint / cursor.** `SaveJobState(state)` stores consumer-specific state when the job is canceled
  or faults; `TryGetJobState(out state)` reads it on the next attempt. State lives in the job saga row
  (the saga repository: EF Core, Marten, Redis, etc.).
- **Progress.** `SetJobProgress(value, limit)`; last values come back as `LastProgressValue` /
  `LastProgressLimit` on retry. A job metadata explorer feeds a dashboard.
- **Pause / cancel / resume / restart / rewind.** `CancelJob` (cooperative, via `CancellationToken`;
  consumer calls `ThrowIfCancellationRequested()` at safe points), `RetryJob` for faulted or canceled jobs
  (resumes with saved state), `ScheduleJob` for a future start, `RunRecurringJob<T>(name)` to force a run.
  No pause. No rewind (other than the consumer interpreting saved state).
- **Completion / failure / retention.** Completed, Faulted, Canceled. Canceled and faulted jobs stay in the
  saga repository until `FinalizeJob` removes them.
- **Placement / node death.** Three sagas (job, job attempt, job type) run as one service per bus and
  allocate "job slots" per job type (`SetConcurrentJobLimit`). `IJobDistributionStrategy` picks an instance
  using `JobTypeProperties`, `InstanceProperties` and per-job `JobProperties`. Since v8.3, jobs canceled
  because their bus stopped are restarted by the next available instance. Instance liveness is tracked by
  the attempt saga checking attempt status on an interval (from memory: status-check / heartbeat settings
  on the job saga options; exact names not confirmed).

### Hangfire (core, Pro batches, Hangfire.Console)

- **Identity / run once.** Each enqueue gets a new job id; there is no built-in de-duplication of
  enqueues. Recurring jobs have a stable string id (`RecurringJob.AddOrUpdate(id, ...)`), which is the
  usual "idempotent registration at startup" pattern. `[DisableConcurrentExecution]` takes a distributed
  lock per method (from memory). Hangfire.Throttling (Pro/Ace) adds mutexes and semaphores (from memory).
- **Checkpoint / cursor.** None built in. Jobs are method calls with serialized arguments; resumability is
  up to the job (store your own cursor). Continuations (`ContinueJobWith`) and batches split work into
  many small jobs instead.
- **Progress.** Hangfire.Console: `WriteLine`, `WriteProgressBar()`, `bar.SetValue(n)`,
  `collection.WithProgress(bar)` (needs a count or an explicit one). The dashboard polls for console
  updates (`PollInterval`, default 1000 ms). Console data expires with the job by default
  (`FollowJobRetentionPolicy`) or after `ExpireIn` (24 h).
- **Pause / cancel / resume / restart / rewind.** Jobs can take a `CancellationToken`, signalled on server
  shutdown or when the job is deleted from the dashboard (from memory). "Requeue" in the dashboard reruns
  from the start. No pause, no resume point. Pro batches: `BatchJob.Cancel(id)` sets a flag that a filter
  checks to move jobs to Deleted; `BatchJob.Attach` adds jobs to an existing batch (a finished batch moves
  back to started).
- **Completion / failure / retention.** States Enqueued, Scheduled, Processing, Succeeded, Failed,
  Deleted, Awaiting. `AutomaticRetry` defaults to 10 attempts (from memory). Succeeded and deleted jobs
  expire after a day by default (from memory). Successful batches are kept for 7 days by default
  (`UseBatches(TimeSpan)` changes it). Batch continuations: `ContinueBatchWith`; nested batches.
- **Placement / node death.** Any server polls the storage queue. With SQL Server storage a fetched job
  is invisible to other servers; if the server dies, the job becomes visible again after the
  (sliding) invisibility timeout and is re-run from the start (from memory). At-least-once.

### Quartz.NET

- **Identity / run once.** `JobKey` = name + group; triggers have `TriggerKey`. Registration at startup is
  idempotent by key (`CheckExists`, or schedule with replace). A one-shot `SimpleTrigger` fires once;
  a non-durable job is deleted when it has no triggers left (from memory). No persisted "completed" marker
  for a job that has no trigger any more.
- **Checkpoint / cursor.** `JobDataMap` on the job detail. With `[PersistJobDataAfterExecution]` the map is
  written back after each execution, which is the usual place for a cursor between runs (from memory). Not
  updated mid-execution.
- **Progress.** None built in (listeners only).
- **Pause / cancel / resume / restart / rewind.** `PauseJob` / `PauseTrigger` / `ResumeJob` stop future
  firings, not a running execution. `Interrupt(JobKey)` signals the job's `CancellationToken` (from memory).
- **Completion / failure / retention.** No execution history table by default; misfire instructions
  decide what happens to missed firings.
- **Placement / node death.** With the ADO job store and clustering on, instances check in every
  `clusterCheckinInterval`; another instance recovers a dead instance's acquired triggers. A job with
  `RequestsRecovery` is re-executed after a crash and sees `context.Recovering == true` (from memory).
  `[DisallowConcurrentExecution]` keeps one execution per `JobKey` across the cluster (from memory).

### Spring Batch

- **Identity / run once.** The clearest model of the group. `JobInstance` = `Job` + identifying
  `JobParameters` (all parameters are identifying by default; non-identifying ones do not change identity).
  `JobExecution` = one attempt at an instance. An instance is complete only when one execution
  completes; starting a completed instance again is refused (`JobInstanceAlreadyCompleteException`), and
  two executions of one instance cannot run at once (`JobExecutionAlreadyRunningException`).
  `startNextInstance` uses an incrementer to make a new identity (e.g. `run.id`).
- **Checkpoint / cursor.** `ExecutionContext` at two scopes: step scope is saved at every chunk commit
  point, job scope between steps. Readers implement `ItemStream` and write their position (e.g. lines
  read) to the context; on restart of the same `JobInstance` they read it back. Chunk processing reads
  and processes N items, writes them, then commits the chunk and the step `ExecutionContext` in the same
  transaction, which is what makes restart exact for transactional writers.
- **Progress.** Counters on `StepExecution`: `readCount`, `writeCount`, `commitCount`, `rollbackCount`,
  `readSkipCount`, `processSkipCount`, `writeSkipCount`, `filterCount`. All in the `JobRepository` tables;
  UIs (Spring Cloud Data Flow, custom) read them.
- **Pause / cancel / resume / restart / rewind.** `JobOperator.stop` (cooperative, STOPPING then STOPPED
  at the next chunk boundary), `restart` (new `JobExecution` of the same instance, resumes from the saved
  context), `abandon` (ABANDONED, never restartable). Step options: `allowStartIfComplete` (rerun a
  completed step on restart), `startLimit` (cap on starts), job `restartable=false`. Fault tolerance per
  chunk: `faultTolerant().skip(...).skipLimit(n).retry(...).retryLimit(n)`, with skip listeners to record
  the bad items. No built-in rewind.
- **Completion / failure / retention.** `BatchStatus` (STARTING, STARTED, STOPPING, STOPPED, FAILED,
  COMPLETED, ABANDONED, UNKNOWN) plus a free-form `ExitStatus` (code and description). Metadata is kept
  until you delete it.
- **Placement / node death.** No cluster scheduler of its own; something else launches it. If the JVM
  dies the execution stays STARTED. Before 6.0 that needed a manual database edit; 6.0 added
  `JobOperator.recover(jobExecution)` to mark it so `restart` can run. Remote partitioning / chunking
  spread one job over workers.

### Rails 8.1 `ActiveJob::Continuable`

- **Identity / run once.** None: Active Job has no uniqueness. Solid Queue concurrency controls
  (`limits_concurrency`) or adapter features fill that gap.
- **Checkpoint / cursor.** `step :name do |step| ... end` (or a method name). Completed steps are skipped
  on resume; an in-progress step restarts from its cursor. `step.set!(value)`, `step.advance!` (calls
  `succ`; `from:` for non-contiguous ids), `step.checkpoint!`; arrays of cursors for nested iteration;
  `isolated: true` runs a step in its own execution so progress is saved before it starts. Progress is
  serialized into the job's own data under a `continuation` key.
- **Important detail.** A checkpoint is a place where the job checks `queue_adapter.stopping?` and, if so,
  raises `ActiveJob::Continuation::Interrupt` and re-enqueues itself with the progress in the job data.
  Progress is persisted only when the job is re-enqueued (interruption, or an error after it made
  progress). A hard kill loses progress made since the last enqueue.
- **Progress.** `instrumentation` exposes description, completed steps and current step; no X-of-Y.
- **Pause / cancel / resume / restart / rewind.** Resume only. `max_resumptions` (default unlimited),
  `resume_options` (default `wait: 5.seconds`), `resume_errors_after_advancing` (default true: an error
  after progress re-enqueues instead of losing progress). Errors include `ResumeLimitError`,
  `InvalidStepError`, `UnadvanceableCursorError`.
- **Completion / failure / retention.** Whatever the adapter does.
- **Placement / node death.** The queue adapter's.

### Shopify `job-iteration`

- **Identity / run once.** None of its own (Active Job).
- **Checkpoint / cursor.** `build_enumerator(params, cursor:)` returns an Enumerator that yields
  `[item, cursor]`; `each_iteration(item, params)` does one unit. Builders: `active_record_on_records`,
  `active_record_on_batches`, `active_record_on_batch_relations`, `csv`, `array`, `nested`,
  `parallel_active_record_on_records`. Cursor is stored in the re-enqueued job's arguments.
- **Interruption.** After the current `each_iteration` the job is re-enqueued with its cursor; an
  interruption does not count as a retry. Keep each iteration well under the worker shutdown window
  (about 25 s on Sidekiq). An exception follows normal retry rules and re-runs the failed iteration, so
  `each_iteration` has to tolerate a second run.
- **Other.** Throttling (`throttle_on` re-enqueues when a condition such as DB load holds), lifecycle
  callbacks (`on_start`, `on_shutdown`, `on_complete`; from memory). Exists mainly because Shopify deploys
  many times a day and jobs must survive restarts.

### Sidekiq Iterable jobs (7.3+) and Sidekiq Pro batches

- **Identity / run once.** Job id (`jid`). Uniqueness is a Sidekiq Enterprise feature
  (`unique_for`, from memory).
- **Checkpoint / cursor.** `Sidekiq::IterableJob` with `build_enumerator(*args, cursor:)` and
  `each_iteration`. Cursor must be JSON-serializable. Unlike Rails and job-iteration, Sidekiq persists the
  cursor to a Redis hash `it-#{jid}` (execution count, cursor, runtime) **every five seconds** and on error,
  not only on interruption. Data is deleted after `on_complete`, or expires after 30 days if the job dies.
- **Progress.** None beyond the cursor; batches give counts.
- **Pause / cancel / resume / restart / rewind.** `cancel!` from any process stops the job after the
  current iteration and counts as success (asynchronous). Callbacks `on_start`, `on_resume`, `on_stop`,
  `on_complete`, `on_cancel`. On shutdown the job saves state and raises `Sidekiq::Job::Interrupted`;
  retries ignore it, but batches count it as a failure.
- **Pro batches (from memory).** `Sidekiq::Batch` with a `bid`, `batch.jobs { ... }`, callbacks
  `on(:complete)`, `on(:success)`, `on(:death)`; `Sidekiq::Batch::Status` exposes total, pending and
  failures; jobs can add jobs to their own batch. Pro "super_fetch" recovers jobs held by a crashed
  process.
- **Placement / node death.** Any process pulls from Redis; with super_fetch a crashed process's
  in-flight jobs are pushed back and restart from the last saved cursor.

### Temporal (activities and workflows)

- **Identity / run once.** Workflow Id is the business identity; each run has a Run Id. Workflow Id reuse
  policy (`AllowDuplicate`, `AllowDuplicateFailedOnly`, `RejectDuplicate`) decides whether a closed id can
  start again, and a conflict policy (`Fail`, `UseExisting`, `TerminateExisting`) decides what to do when
  one is running (from memory).
- **Checkpoint / cursor.** Workflows: the event history is the checkpoint; replay rebuilds state on any
  worker. Long loops use continue-as-new to cap history. Activities: heartbeats carry a progress payload,
  and the next attempt reads the last recorded details (Go `activity.GetHeartbeatDetails`; .NET
  `ActivityExecutionContext.Current.Heartbeat(details)` and the attempt's heartbeat details on `Info`,
  from memory).
- **Progress.** Heartbeat details (shown on pending activities in the UI), workflow queries, custom search
  attributes, and memo.
- **Pause / cancel / resume / restart / rewind.** Cancel (cooperative, delivered to activities only when
  they heartbeat), terminate, signal, reset (rewind a workflow to an earlier point in its history and
  re-run from there; from memory). Heartbeats are throttled to roughly `min(0.8 x heartbeatTimeout,
  maxHeartbeatThrottleInterval)`; the final heartbeat on failure is not throttled.
- **Completion / failure / retention.** Completed, Failed, Canceled, Terminated, TimedOut,
  ContinuedAsNew. Closed workflows are kept for the namespace retention period.
- **Placement / node death.** Workers poll task queues. The server does not detect a crashed worker
  directly; it relies on Start-To-Close and Heartbeat timeouts to retry the activity elsewhere, which then
  resumes from the last heartbeat details. Schedule-To-Start detects no workers at all.

### Azure Durable Functions / Durable Task

- **Identity / run once.** Instance id. A fixed instance id gives a singleton; check status before
  starting to avoid replacing a running one.
- **Checkpoint / cursor.** Orchestration history (event-sourced replay); activities are at-least-once.
  Eternal orchestrations call `ContinueAsNew(input)` to restart with the same instance id, a new internal
  execution id, and truncated history; the input carries state forward (a cursor). Unprocessed external
  events can be kept across continue-as-new.
- **Progress.** `SetCustomStatus(object)` (small JSON payload) readable through the status query API and
  the HTTP status endpoint; the Go SDK sample sets it to a cycle counter.
- **Pause / cancel / resume / restart / rewind.** Suspend / resume, terminate, raise event, rewind of a
  failed orchestration, restart, purge history (from memory for everything except terminate).
- **Completion / failure / retention.** Running, Completed, ContinuedAsNew, Failed, Terminated, Suspended,
  Pending. History kept until purged.
- **Placement / node death.** Partitions/leases in the storage backend; another worker takes the lease
  and replays. The doc's argument for eternal orchestrations over CRON: the next iteration waits for the
  previous one, so runs never overlap.

### AWS Step Functions Distributed Map

- **Identity / run once.** Execution name is unique per state machine for a retention window; starting
  the same name with the same input is idempotent (from memory). A Map Run gets its own ARN with an
  optional `Label`.
- **Checkpoint / cursor.** No cursor; the dataset is partitioned up front. `ItemReader` (S3 CSV, JSON,
  object listing, inventory), `ItemBatcher` (items per child), `MaxConcurrency` (default 10,000 children).
  Each child workflow has its own history.
- **Progress.** Map Run counts by status (pending, running, succeeded, failed, timed out, aborted,
  total) from `DescribeMapRun` and the console's Map Run page; CloudWatch metrics per child.
- **Failure tolerance.** `ToleratedFailurePercentage` / `ToleratedFailureCount`; beyond the threshold the
  Map Run fails with `States.ExceedToleratedFailureThreshold` (children may keep running briefly).
  `ResultWriter` writes child results to S3, grouped by status. A `Retry` on the Map state creates a new
  Map Run; redrive re-runs only unsuccessful children (from memory).
- **Pause / cancel.** Stop execution; no pause.
- **Placement / node death.** Managed service; children are retried per their own retry policies.

### Laravel job batches

- **Identity / run once.** Batch id (UUID), optional `name()`. `ShouldBeUnique` with `uniqueId()` and
  `uniqueFor` blocks duplicate queued instances but does not apply inside batches. `WithoutOverlapping`
  middleware for per-key mutual exclusion (`releaseAfter`, `expireAfter`, `shared`).
- **Checkpoint / cursor.** None; work is many small jobs. A loader job can call
  `$this->batch()->add(...)` to add jobs to its own batch in chunks (the documented pattern for large
  imports).
- **Progress.** `job_batches` row: `totalJobs`, `pendingJobs`, `failedJobs`, `processedJobs()`,
  `progress()` (0-100), `finished()`, `cancelled()`. `Bus::findBatch($id)` is JSON-serializable, so an
  HTTP route can return it for a UI to poll. Callbacks `before`, `progress`, `then`, `catch` (first
  failure only), `finally`.
- **Pause / cancel / resume / restart.** `cancel()`; jobs check `cancelled()` or use
  `SkipIfBatchCancelled`. By default a failure cancels the batch; `allowFailures()` keeps going.
  `queue:retry-batch {id}` retries only the failed jobs. `queue:prune-batches` removes old batch rows
  (options for unfinished and cancelled batches, from memory).

### Elsa Workflows 3

- **Identity.** Workflow definition + workflow instance id; correlation id.
- **Checkpoint.** Instances persist at wait points (bookmarks). Resume by stimulus, bookmark id, or a
  token-protected HTTP endpoint. `WorkflowResumer` takes a distributed lock (Medallion
  `IDistributedLockProvider`) before resuming; `UseDistributedRuntime()` turns this on.
- **Progress / status.** Instance status and sub-status, plus incidents recorded on the instance state.
- **Node death.** Instances marked `Running` + `Interrupted` are requeued when a shell activates;
  `RestartInterruptedWorkflowsTask` restarts `Running` instances inactive longer than
  `RuntimeOptions.InactivityThreshold` (default 5 minutes). Bookmark queue items are purged by a recurring
  task.
- Elsa is a workflow engine; its relevance here is the inactivity-threshold recovery and the
  lock-before-resume rule, not a job model.

### TickerQ and Coravel

- **TickerQ.** Source-generated scheduler with `TimeTicker` (one-off) and `CronTicker` (recurring)
  entities persisted with EF Core, retries with intervals, and a dashboard with live status and history.
  Third-party pages describe EF-mode locking so one node runs a ticker, with locks released on restart or
  timeout, and a nodes page in newer versions. No checkpoint or progress model was found. Sources were
  inconsistent across versions; not used for ideas below.
- **Coravel.** In-process scheduler and queue; `PreventOverlapping("key")` uses an in-memory mutex, and
  there is no persistence of job state. Not relevant beyond naming (skipped).

### Kubernetes Jobs (brief)

- **Identity.** Job name, unique in a namespace; creating it again fails while it exists.
- **Checkpoint.** None; the container's business.
- **Progress.** `status.succeeded` / `failed` / `active` counts toward `spec.completions`; conditions
  `Complete` and `Failed`.
- **Controls.** `parallelism`, `completions`, `completionMode: Indexed` (each pod gets
  `JOB_COMPLETION_INDEX`), `backoffLimit` (default 6) and `backoffLimitPerIndex`, `activeDeadlineSeconds`,
  `podFailurePolicy` (e.g. ignore disruptions so node drains do not count against `backoffLimit`),
  `suspend: true` (pause; running pods are terminated, resumed later), `ttlSecondsAfterFinished` for
  cleanup.
- **Node death.** Pod is replaced; whether that counts as a failure depends on `podFailurePolicy`.

---

## 2. Comparison at a glance

| Tool | Identity / run-once | Where the cursor lives | When the cursor is saved | Progress shape | Pause | Rewind | Node death |
|---|---|---|---|---|---|---|---|
| MassTransit | `JobId`; attempts; recurring by name | Job saga row | On cancel / fault (`SaveJobState`) | `value, limit` | No | No | Attempt faulted and retried on another instance |
| Hangfire | Job id; recurring id | Your own storage | Your code | Console text + progress bars | No | No | Re-run from start after invisibility timeout |
| Quartz.NET | `JobKey` | `JobDataMap` | After each execution | None | Future firings only | No | Cluster check-in; `RequestsRecovery` re-runs |
| Spring Batch | Job + identifying params; completed instance refused | `ExecutionContext` in `JobRepository` | Every chunk commit, same transaction as writes | Read/write/skip/commit counters | Stop + restart | No | Execution stuck STARTED; 6.0 `recover()` |
| Rails Continuable | None | Job payload | Only when re-enqueued | Steps completed / current step | No | No | Lost since last enqueue |
| job-iteration | None | Job arguments | Only when re-enqueued | None | No (throttle) | No | Lost since last enqueue |
| Sidekiq Iterable | `jid` | Redis hash | Every 5 s and on error | None (batches: counts) | No | No | super_fetch requeue, resume from cursor |
| Temporal | Workflow Id + reuse policy | History / heartbeat details | Every heartbeat (throttled) | Free-form heartbeat payload, queries | Activity/workflow controls vary | Reset | Timeout, retry with last heartbeat |
| Durable Functions | Instance id | History / continue-as-new input | Each await / generation | `SetCustomStatus` JSON | Suspend | Rewind (failed) | Lease moves, replay |
| Step Functions DMap | Execution name | None (pre-partitioned) | Per child | Counts by status | No | Redrive failed only | Child retry |
| Laravel batches | Batch id | None (many jobs) | Per job | total / pending / failed / % | No | Retry failed only | Queue redelivery |
| Kubernetes Job | Job name | None | n/a | succeeded / failed counts | `suspend` | No | Pod replaced |

The split that matters most for Wolverine: Rails and job-iteration save the cursor only on a graceful
interrupt, Sidekiq saves it on a timer, and Spring Batch saves it in the same transaction as the work. The
two-layer design (baseline row plus optional transactional cursor in the job's own storage) is the Spring
Batch model, and it is the only one of these that can give exactly-once effects for a transactional
target without per-item idempotency.

---

## 3. Ideas worth taking

1. **Separate the job identity from its executions (Spring Batch `JobInstance` / `JobExecution`).** The URI
   is the instance; each assignment of the agent to a node is an execution (attempt number, node,
   started/ended, outcome, error). "Restart" makes a new execution of the same identity; "run a completed
   discovered job again" requires a new identity, which is what `/v{version}` already is (the equivalent of
   an identifying parameter). Keep a small execution history so CritterWatch can show "attempt 3 on node 2,
   previous attempt died on node 5".
2. **An explicit reuse policy for runtime-requested jobs (Temporal reuse/conflict policies, Spring Batch
   `JobInstanceAlreadyCompleteException`).** When a request names a URI that already exists: reject if
   completed, allow if failed or stopped, return the existing one if running. Discovered jobs are fixed at
   "reject if completed". The completion marker for a discovered job must never be purged by retention,
   or it re-runs; retention should only trim execution history and detail.
3. **Cursor API modeled on enumerators plus steps (job-iteration / Sidekiq `build_enumerator(cursor)` +
   `each_iteration`, Rails `step` + `set!` / `advance!` / `checkpoint!`).** A job yields `(item, cursor)`
   pairs; Wolverine owns the loop, the checkpoint cadence, cancellation checks and progress counting.
   Named steps with "skip completed steps on resume" cover multi-phase jobs (scan, then rewrite, then
   verify). Rails' `isolated: true` maps to "checkpoint before this step starts".
4. **Make checkpoints durable, not interrupt-only, and say so.** Rails and job-iteration lose progress on a
   hard kill because they only persist when re-enqueued; Sidekiq persists every 5 s; Spring Batch persists
   at every chunk commit. For the baseline row, write progress on a throttle (Temporal's
   `0.8 x timeout` rule, Sidekiq's 5 s) plus always on stop/pause/fail. For layer-two jobs, commit the cursor
   with the chunk. Document the guarantee per layer: baseline-only jobs are at-least-once per chunk since
   the last checkpoint; transactional-cursor jobs are exactly-once for the target store.
5. **Progress shape: `(processed, total?)` plus counters plus free-form status.** Combine MassTransit
   `(value, limit)`, Spring Batch's read/write/skip counters, Laravel/Step Functions per-status counts, and
   Durable Functions `SetCustomStatus`. Suggested baseline columns: `processed`, `total` (nullable, for
   unknown or estimated totals, with a flag for "estimated"), `skipped`, `failed`, current step name,
   short status message, `last_checkpoint_at`. Keep the `Dictionary<string, object>` for job-specific state,
   not for the numbers the console needs to render.
6. **Tolerated per-item failure with a recorded failure list (Step Functions `ToleratedFailurePercentage`
   / `Count`, Spring Batch `skipLimit` + skip listener, Laravel `allowFailures` + `retry-batch`).** A job
   decides per item: retry, skip and record, or fail the job. Record skipped item keys (bounded) so an
   operator can run "retry only the failed items" as a follow-up job.
7. **Define the control verbs precisely, all cooperative at checkpoints.** Pause: keep the cursor, release
   the agent, the leader does not reassign it until resumed (Kubernetes `suspend`). Stop: terminal, keeps
   the cursor for inspection (Spring Batch STOPPED, restartable). Cancel-as-success is a Sidekiq choice
   worth not copying silently; state which terminal status a stop produces. Restart: new execution from a
   cleared cursor. Rewind: set the cursor to an operator-supplied value (Temporal reset is the precedent).
   Cancellation must reach the job only through the token checked between items (Temporal delivers cancel
   only on heartbeat; same constraint here).
8. **Graceful shutdown is not a failure (job-iteration, Sidekiq `Interrupted`, MassTransit 8.3).** When a
   node stops or the leader rebalances, checkpoint, release, and let another node resume without bumping
   the failure counter. Only an execution that dies without a checkpoint or throws counts against a start
   limit.
9. **Bound restarts of a job that keeps killing its node (Spring Batch `startLimit`, Rails
   `max_resumptions`, Kubernetes `backoffLimit`, Quartz `context.Recovering`).** Pass a `Recovering` /
   attempt number into the job so it can verify its target before resuming, and move it to Failed after N
   unclean restarts instead of bouncing it around the cluster.
10. **Detect stuck executions explicitly (Spring Batch 6 `recover`, Elsa `InactivityThreshold`).** A job
    whose `last_checkpoint_at` is older than a threshold while its node is alive is "stalled", which is a
    different alert from "node died". Give CritterWatch a recover action for an execution left Running
    by a node that no longer exists, even though leader reassignment normally handles it.

---

## 4. Sample applications and use cases

Each scenario lists: what the job does; what X of Y means; what a crash mid-way should do; why it makes a
good test.

1. **CSV customer import with per-row validation.**
   Reads an uploaded CSV (stored as a blob or file), validates each row, inserts customers, writes rejected
   rows to a reject report.
   X of Y: rows processed of rows in the file (Y from a pre-scan; or bytes read of file size if the
   pre-scan is too expensive, flagged as estimated).
   Crash: resume from the last committed row offset; the cursor commits with the inserted rows.
   Test value: give the customer table a unique constraint on a source row number and kill the node
   between chunks; any duplicate insert fails the test. Add a tolerated-failure threshold (for example 5
   percent invalid rows) and a file that exceeds it.

2. **Event store rewrite (the first real user).**
   Rewrites stored events in place up to a high-water sequence captured when the job starts (upcast a
   payload shape, redact a field).
   X of Y: events rewritten of events with sequence <= the captured high water.
   Crash: resume from the last committed sequence; cursor in the event store's transaction.
   Test value: make the transformation non-idempotent (append a marker to a string, or increment a
   counter in the payload) so a second application is visible. Assert each event carries exactly one
   marker after a mid-run kill and resume. Assert events appended after the job started are untouched.

3. **Projection backfill of a new member (the second real user).**
   Adds a new field to existing projected documents by replaying or computing it, up to a fixed sequence;
   the live projection handles everything after.
   X of Y: documents updated of documents existing at start (or events processed up to the fixed
   sequence).
   Crash: resume from the last committed document id or sequence.
   Test value: run live traffic during the backfill and assert no document is overwritten with an older
   value; the boundary between backfill and live projection is where bugs will be.

4. **One-time reference data seeding discovered from code (`jobs://seed/countries/v2`).**
   Inserts or corrects reference rows once per version.
   X of Y: rows applied of rows in the seed set.
   Crash: resume; or simply re-run since the job is small, but completion must be persisted.
   Test value: the run-once contract. Start the host, let it complete, restart the host (and a second
   node), assert it did not run again. Bump to `/v3`, assert it runs once more. Delete execution history
   via retention, assert it still does not re-run.

5. **Bulk notification campaign with a non-idempotent external side effect.**
   Sends an email (or webhook) to each recipient in a list.
   X of Y: recipients processed of recipients in the campaign.
   Crash: the cursor and an outbox message per recipient commit in the same transaction, so a crash
   cannot both advance past a recipient and lose its message, or send twice.
   Test value: a fake sender that counts calls per recipient; kill mid-run; assert each recipient got
   exactly one send. Shows why the transactional cursor plus Wolverine's outbox matter.

6. **Monthly invoice run with identifying parameters (`jobs://invoice-run/2026-10`).**
   Computes and stores invoices for every active account for one period.
   X of Y: accounts invoiced of accounts active at period close.
   Crash: resume; an account invoiced twice is a real-money bug.
   Test value: identity semantics. Requesting the same period twice while running returns the running
   job; requesting it after completion is refused; a failed run can be restarted and resumes. A different
   period is a different job.

7. **Paginated partner API sync with an opaque cursor and unknown total.**
   Pulls all orders from an external API that returns a continuation token per page; upserts locally.
   X of Y: pages or orders fetched; Y unknown, or taken from a total-count header when provided.
   Crash: resume from the stored continuation token.
   Test value: exercises a non-numeric cursor and a nullable total, plus pause/resume while a rate limit
   is in effect (a fake API that returns 429 until a time passes).

8. **Search reindex with operator rewind.**
   Reads all documents and writes them to a search index.
   X of Y: documents indexed of documents in the source.
   Crash: resume from the last indexed id (the index write is idempotent by id).
   Test value: rewind. Mid-run, an operator rewinds the cursor to zero after an index mapping change;
   assert the job continues from zero in the same identity with a new execution recorded, and progress
   resets.

9. **Archive and purge of old data in bounded batches.**
   Deletes or moves rows older than a cutoff, 1,000 per transaction.
   X of Y: rows purged of rows matching the cutoff at start (estimated; the set can grow).
   Crash: naturally restartable (the predicate finds what is left), cursor optional.
   Test value: cancel (stop) mid-way and assert the data is consistent at a batch boundary; show a job
   that needs no cursor, only progress, which keeps the simple path simple.

10. **Large export to a file (CSV or Parquet) for download.**
    Writes a result set to blob storage and publishes a link when done.
    X of Y: rows written of rows matched.
    Crash: either restart from scratch (truncate the partial file), or resume using a multipart upload
    where completed parts are part of the job state.
    Test value: a job whose correct crash behavior is "restart, do not resume". Tests that the job
    controls its resume policy and that the partial output is not mistaken for success.

11. **GDPR erasure across stores (multi-step).**
    Step 1 finds a subject's event streams and documents; step 2 archives or crypto-shreds them; step 3
    deletes derived documents; step 4 writes an audit record.
    X of Y: items handled of items found in step 1, with the current step name shown.
    Crash: completed steps are skipped; the current step resumes from its cursor.
    Test value: exercises named steps and the "skip completed steps" rule, and an audit record that must
    exist exactly once.

12. **Poison item and restart limit.**
    Any of the above with an item that throws every time (for example row 37 has an encoding the parser
    rejects), and a variant that crashes the process (stack overflow, out of memory).
    X of Y: unchanged.
    Crash: the throwing item follows the job's skip/retry policy; the process-killing item must not bounce
    the job across the cluster forever.
    Test value: proves the start limit, the skipped-item list, and the Failed terminal state with the
    error and the cursor recorded.

13. **Node failover chaos test.**
    A counter job that processes N items, each inserting into a table with a unique key.
    X of Y: items processed of N.
    Crash: kill the owning node at random points (between items, mid-chunk, during checkpoint write);
    the leader reassigns; the new node resumes.
    Test value: the core guarantee. Assert exactly N rows and that the execution history shows the
    reassignment. Fits the existing durability chaos rig.

14. **Graceful deploy / rebalance does not count as failure.**
    Any long job running while nodes are stopped one at a time (rolling deploy) or the leader rebalances
    agents.
    Crash: none; each stop checkpoints and releases.
    Test value: assert the job finishes, the failure/attempt counter did not increase, and no item was
    processed twice.

15. **Tenant data copy between databases.**
    Copies one tenant's documents and events from a shared database to a dedicated one.
    X of Y: documents and events copied of those at start.
    Crash: the cursor lives in the target database and commits with each chunk.
    Test value: the cursor is in the job's own storage, which is not Wolverine's storage; tests the
    two-layer state where the baseline row may lag the real cursor and must be reconciled on resume.

---

## 5. Primary sources

- MassTransit job consumers: https://masstransit.massient.com/documentation/patterns/job-consumers
  (older docs: https://masstransit.io/advanced/job-consumers)
- Hangfire Pro batches: https://docs.hangfire.io/en/latest/background-methods/using-batches.html
- Hangfire.Console: https://github.com/pieceofsummer/Hangfire.Console
- Quartz.NET jobs and triggers: https://www.quartz-scheduler.net/documentation/quartz-3.x/tutorial/jobs-and-triggers.html
- Spring Batch domain: https://docs.spring.io/spring-batch/reference/domain.html
- Spring Batch 6 what's new (`recover`): https://docs.spring.io/spring-batch/reference/whatsnew.html
- Spring Batch advanced metadata: https://docs.spring.io/spring-batch/reference/6.1/job/advanced-meta-data.html
- Rails `ActiveJob::Continuable`: https://api.rubyonrails.org/classes/ActiveJob/Continuable.html
- Rails `ActiveJob::Continuation`: https://api.rubyonrails.org/classes/ActiveJob/Continuation.html
- Shopify job-iteration: https://github.com/Shopify/job-iteration
- Sidekiq iteration: https://github.com/sidekiq/sidekiq/wiki/Iteration
- Temporal activity failure detection and heartbeats: https://docs.temporal.io/encyclopedia/detecting-activity-failures
- Durable Functions eternal orchestrations: https://learn.microsoft.com/en-us/azure/azure-functions/durable/durable-functions-eternal-orchestrations
- Step Functions Distributed Map: https://docs.aws.amazon.com/step-functions/latest/dg/state-map-distributed.html
- Laravel job batching: https://laravel.com/docs/12.x/queues#job-batching
- Elsa long-running workflows: https://docs.elsaworkflows.io/guides/running-workflows/long-running-workflows
- TickerQ dashboard: https://www.tickerq.arcenox.com/intro/dashboard-overview.html
- Kubernetes Jobs: https://kubernetes.io/docs/concepts/workloads/controllers/job/ (from memory, not fetched)
