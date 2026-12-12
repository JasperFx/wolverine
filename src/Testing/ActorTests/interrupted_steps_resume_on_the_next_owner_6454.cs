using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6454. The actor runtime never completes the message of a long-running step that was interrupted (the application
// stopping, or this node giving the slot up once the drain gave up on the step), however its handler returned. Nothing
// the message did is committed, its inbox row is handed to the slot's next owner without counting an attempt, and the
// step runs again there from its own checkpoints. IActorRegistry.CancelStepAsync() still completes the message, and
// every other failure, an explicit [MessageTimeout] included, still goes through the error policies
public abstract class interrupted_steps_resume_on_the_next_owner_6454<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6454");

    private readonly List<IHost> _hosts = [];
    private readonly RecordingProgressObserver _observer = new();

    public ValueTask InitializeAsync()
    {
        ResumableStepActor.Reset();
        RetriedStepActor.Reset();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts.ToArray())
        {
            await stopAsync(host);
        }
    }

    private async Task<IHost> startHostAsync(bool resetState = true)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Short on purpose: every step below outlives both
                opts.DefaultExecutionTimeout = 1.Seconds();
                opts.Durability.DrainTimeout = 1.Seconds();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<ResumableStepActor>()
                    .IncludeType<RetriedStepActor>();

                // A second host must find what the first one left in the inbox
                Backend.PersistMessages(opts, Schema, autoPurgeQueues: resetState);
                opts.AddSagaType<ResumableStepActor>();
                opts.AddSagaType<RetriedStepActor>();

                // Before GH-6454 an interrupted step that threw went through these like any failure, and counted an attempt
                opts.OnException<OperationCanceledException>().Requeue(5);
                opts.OnException<StepFailedException>().Requeue(5);
                opts.OnException<TimeoutException>().Requeue(5);

                opts.Services.AddSingleton<IActorProgressObserver>(_observer);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "resumable", 2));
                });
            }).StartAsync();

        if (resetState) await host.ResetResourceState();

        _hosts.Add(host);
        return host;
    }

    private async Task stopAsync(IHost host)
    {
        _hosts.Remove(host);
        await host.StopAsync();
        host.Dispose();
    }

    private ActorProgressTransition[] transitionsOf(Guid id, string alias) =>
        _observer.Seen.Where(x => x.ActorUri == $"actor://{alias}/{id}").Select(x => x.Transition).ToArray();

    private Task waitForAnEndAsync(Guid id, string alias, ActorProgressTransition transition) =>
        Poll.UntilAsync(() => transitionsOf(id, alias).Contains(transition), 60.Seconds());

    private static async Task<Guid> startStepAsync(IHost host, int pages, bool throwsWhenCancelled = false)
    {
        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartResumableStep(id));

        await host.MessageBus().SendAsync(new RunResumableStep(id, pages, throwsWhenCancelled));

        // A few pages in, well past the 1 second execution timeout
        await Poll.UntilAsync(() => ResumableStepActor.Checkpoints.GetValueOrDefault(id) >= 12, 30.Seconds());
        return id;
    }

    private static async Task<string?> inboxStatusOfAsync(Guid envelopeId)
    {
        return (await Backend.ScalarAsync(
            $"select status from {Schema}.{DatabaseConstants.IncomingTable} where id = @id", ("id", envelopeId)))?.ToString();
    }

    private static async Task<int?> inboxOwnerOfAsync(Guid envelopeId)
    {
        var owner = await Backend.ScalarAsync(
            $"select owner_id from {Schema}.{DatabaseConstants.IncomingTable} where id = @id", ("id", envelopeId));
        return owner == null ? null : Convert.ToInt32(owner);
    }

    private static ActorSlot slotOf(IHost host, Guid id)
    {
        var actors = host.GetRuntime().ActorRuntime()!;
        var identity = $"actor://resumable-step/{id}";
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant);
    }

    private static void theStepResumedFromItsCheckpoint(Guid id)
    {
        var runs = ResumableStepActor.Runs.Where(x => x.Id == id).ToArray();
        runs.Length.ShouldBe(2);

        // The second run picked up from the step's own checkpoint, not from the start
        runs[0].FromPage.ShouldBe(0);
        runs[1].FromPage.ShouldBeGreaterThanOrEqualTo(12);

        // The interrupted run was not counted as an attempt
        runs.Select(x => x.Attempt).ShouldBe([1, 1]);

        ResumableStepActor.Finished[id].ShouldBe(300);
    }

    [Fact]
    public async Task the_application_stopping_leaves_a_quietly_returning_step_for_the_next_host()
    {
        var first = await startHostAsync();
        var id = await startStepAsync(first, 300);

        await stopAsync(first);
        await waitForAnEndAsync(id, "resumable-step", ActorProgressTransition.Interrupted);

        // The handler returned quietly, but nothing it did was committed: its message was not completed
        var envelopeId = ResumableStepActor.EnvelopeIds[id];
        (await inboxStatusOfAsync(envelopeId)).ShouldBe(EnvelopeStatus.Incoming.ToString());
        ResumableStepActor.Finished.ContainsKey(id).ShouldBeFalse();

        // The next host to own the slot runs the step again, from its checkpoint, to the end
        ResumableStepActor.PageMilliseconds = 5;
        await startHostAsync(resetState: false);

        await Poll.UntilAsync(() => ResumableStepActor.Finished.ContainsKey(id), 90.Seconds());
        theStepResumedFromItsCheckpoint(id);
    }

    [Fact]
    public async Task a_handover_leaves_a_quietly_returning_step_for_the_slots_next_owner()
    {
        var host = await startHostAsync();
        var id = await startStepAsync(host, 300);
        var slot = slotOf(host, id);

        // The drain waits out its 1 second for the running step, then the slot is released and the step interrupted
        await host.GetRuntime().Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await waitForAnEndAsync(id, "resumable-step", ActorProgressTransition.Interrupted);

        // Not completed, and handed back to any node
        var envelopeId = ResumableStepActor.EnvelopeIds[id];
        await Poll.UntilAsync(async () => await inboxOwnerOfAsync(envelopeId) == 0, 30.Seconds());
        (await inboxStatusOfAsync(envelopeId)).ShouldBe(EnvelopeStatus.Incoming.ToString());

        // The slot's next owner runs the step again, from its checkpoint, to the end
        ResumableStepActor.PageMilliseconds = 5;
        await host.GetRuntime().Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await Poll.UntilAsync(() => ResumableStepActor.Finished.ContainsKey(id), 60.Seconds());
        theStepResumedFromItsCheckpoint(id);
    }

    [Fact]
    public async Task a_handover_leaves_a_step_that_throws_on_its_cancellation_without_counting_an_attempt()
    {
        var host = await startHostAsync();
        var id = await startStepAsync(host, 300, throwsWhenCancelled: true);
        var slot = slotOf(host, id);

        await host.GetRuntime().Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await waitForAnEndAsync(id, "resumable-step", ActorProgressTransition.Interrupted);

        var envelopeId = ResumableStepActor.EnvelopeIds[id];
        await Poll.UntilAsync(async () => await inboxOwnerOfAsync(envelopeId) == 0, 30.Seconds());

        // The OperationCanceledException never reached the error policies, whose requeue would have counted an attempt
        ResumableStepActor.PageMilliseconds = 5;
        await host.GetRuntime().Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await Poll.UntilAsync(() => ResumableStepActor.Finished.ContainsKey(id), 60.Seconds());
        theStepResumedFromItsCheckpoint(id);
    }

    [Fact]
    public async Task cancel_step_still_completes_the_message()
    {
        var host = await startHostAsync();
        var id = await startStepAsync(host, 300);

        var registry = host.Services.GetRequiredService<IActorRegistry>();
        (await registry.CancelStepAsync(new Uri($"actor://resumable-step/{id}"), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ActorControlOutcome.Accepted);

        await waitForAnEndAsync(id, "resumable-step", ActorProgressTransition.Cancelled);

        var envelopeId = ResumableStepActor.EnvelopeIds[id];
        await Poll.UntilAsync(async () => await inboxStatusOfAsync(envelopeId) == EnvelopeStatus.Handled.ToString(),
            30.Seconds());

        // The cancelled step is over: nothing runs it again
        ResumableStepActor.Runs.Count(x => x.Id == id).ShouldBe(1);
        ResumableStepActor.Finished.ContainsKey(id).ShouldBeFalse();
        transitionsOf(id, "resumable-step").ShouldNotContain(ActorProgressTransition.Interrupted);
    }

    [Fact]
    public async Task a_step_that_fails_still_goes_through_the_error_policies_and_counts_its_attempts()
    {
        var host = await startHostAsync();
        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartRetriedStep(id));

        await host.MessageBus().SendAsync(new FailingStep(id));

        await Poll.UntilAsync(() => RetriedStepActor.Succeeded.ContainsKey(id), 60.Seconds());

        // Set by the handler before its commit, so wait for the step's end to be published too
        await waitForAnEndAsync(id, "retried-step", ActorProgressTransition.Completed);

        // Requeued by the error policy twice, counting an attempt each time
        RetriedStepActor.Attempts.Where(x => x.Id == id).Select(x => x.Attempt).ShouldBe([1, 2, 3]);
        transitionsOf(id, "retried-step").Where(x => x is not (ActorProgressTransition.Started or ActorProgressTransition.Progressed))
            .ShouldBe([ActorProgressTransition.Failed, ActorProgressTransition.Failed, ActorProgressTransition.Completed]);
    }

    [Fact]
    public async Task a_step_past_its_explicit_message_timeout_still_goes_through_the_error_policies_and_counts_its_attempts()
    {
        var host = await startHostAsync();
        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartRetriedStep(id));

        await host.MessageBus().SendAsync(new TimedOutStep(id));

        await Poll.UntilAsync(() => RetriedStepActor.Succeeded.ContainsKey(id), 60.Seconds());

        // Set by the handler before its commit, so wait for the step's end to be published too
        await waitForAnEndAsync(id, "retried-step", ActorProgressTransition.Completed);

        RetriedStepActor.Attempts.Where(x => x.Id == id).Select(x => x.Attempt).ShouldBe([1, 2, 3]);

        var ends = _observer.Seen.Where(x => x.ActorUri == $"actor://retried-step/{id}")
            .Where(x => x.Transition is not (ActorProgressTransition.Started or ActorProgressTransition.Progressed))
            .ToArray();
        ends.Select(x => x.Transition)
            .ShouldBe([ActorProgressTransition.Failed, ActorProgressTransition.Failed, ActorProgressTransition.Completed]);
        ends[0].ExceptionType.ShouldBe(typeof(TimeoutException).FullName);
    }

    [Fact]
    public async Task a_step_retried_inline_gets_a_step_of_its_own_for_each_run()
    {
        var host = await startHostAsync();
        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartRetriedStep(id));

        await host.MessageBus().SendAsync(new InlineRetriedTimedOutStep(id));

        await Poll.UntilAsync(() => RetriedStepActor.Succeeded.ContainsKey(id), 60.Seconds());

        // Set by the handler before its commit, so wait for the step's end to be published too
        await waitForAnEndAsync(id, "retried-step", ActorProgressTransition.Completed);

        // Every run started with a live token, not the one the earlier run's timeout cancelled
        var runs = RetriedStepActor.InlineRuns.Where(x => x.Id == id).ToArray();
        runs.Select(x => x.Attempt).ShouldBe([1, 2, 3]);
        runs.ShouldAllBe(x => !x.AlreadyCancelled);

        transitionsOf(id, "retried-step").Where(x => x is not (ActorProgressTransition.Started or ActorProgressTransition.Progressed))
            .ShouldBe([ActorProgressTransition.Failed, ActorProgressTransition.Failed, ActorProgressTransition.Completed]);
    }

    // GH-6470. A step whose handler returns quietly after its explicit [MessageTimeout] fails at its commit
    [Fact]
    public async Task a_step_that_returns_quietly_past_its_explicit_message_timeout_fails_and_saves_nothing()
    {
        var host = await startHostAsync();
        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartRetriedStep(id));

        await host.MessageBus().SendAsync(new QuietlyTimedOutStep(id));

        await Poll.UntilAsync(() => RetriedStepActor.Succeeded.ContainsKey(id), 60.Seconds());

        // Set by the handler before its commit, so wait for the step's end to be published too
        await waitForAnEndAsync(id, "retried-step", ActorProgressTransition.Completed);

        // Each quiet return was a TimeoutException the error policy requeued, counting an attempt
        RetriedStepActor.Attempts.Where(x => x.Id == id).Select(x => x.Attempt).ShouldBe([1, 2, 3]);

        var ends = _observer.Seen.Where(x => x.ActorUri == $"actor://retried-step/{id}")
            .Where(x => x.Transition is not (ActorProgressTransition.Started or ActorProgressTransition.Progressed))
            .ToArray();
        ends.Select(x => x.Transition)
            .ShouldBe([ActorProgressTransition.Failed, ActorProgressTransition.Failed, ActorProgressTransition.Completed]);
        ends[0].ExceptionType.ShouldBe(typeof(TimeoutException).FullName);

        // Only the run that finished saved the actor: the two timed-out runs committed nothing
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new CheckRetriedStep(id));
        RetriedStepActor.CheckedRuns[id].ShouldBe(1);
    }

    // GH-6470. CancelStepAsync() still completes a step whose handler carries an explicit timeout
    [Fact]
    public async Task cancel_step_still_completes_a_step_with_an_explicit_message_timeout()
    {
        var host = await startHostAsync();
        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartRetriedStep(id));

        await host.MessageBus().SendAsync(new CancellableTimedStep(id));

        var registry = host.Services.GetRequiredService<IActorRegistry>();
        var actor = new Uri($"actor://retried-step/{id}");
        await Poll.UntilAsync(() => registry.ProgressOf(actor)?.Processed >= 3, 30.Seconds());

        (await registry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await waitForAnEndAsync(id, "retried-step", ActorProgressTransition.Cancelled);

        var envelopeId = RetriedStepActor.EnvelopeIds[id];
        await Poll.UntilAsync(async () => await inboxStatusOfAsync(envelopeId) == EnvelopeStatus.Handled.ToString(),
            30.Seconds());

        // Its state was saved, and nothing ran it again
        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new CheckRetriedStep(id));
        RetriedStepActor.CheckedRuns[id].ShouldBe(1);
        RetriedStepActor.Attempts.Count(x => x.Id == id).ShouldBe(1);
    }
}

public class interrupted_steps_resume_on_the_next_owner_6454_on_postgresql
    : interrupted_steps_resume_on_the_next_owner_6454<PostgresqlActors>;

public class interrupted_steps_resume_on_the_next_owner_6454_on_sqlserver
    : interrupted_steps_resume_on_the_next_owner_6454<SqlServerActors>;

// GH-6454. When a step's message is held for the slot's next owner, decided once
public class actor_step_hand_back_decision_6454
{
    private static async Task<IHost> startAsync()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BackfillActor>();
                new PostgresqlActors().PersistMessages(opts, "actor_step_hand_back_6454");
                opts.AddSagaType<BackfillActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t =>
                        new PostgresqlActors().UseSlots(opts, t, "actor_step_hand_back_6454", "steps", 1));
                });
            }).StartAsync();
    }

    [Fact]
    public async Task an_interrupted_step_holds_its_message_and_throws_before_its_commit()
    {
        using var host = await startAsync();

        var step = new ActorStep("actor://backfill/interrupted", null, null, host.GetRuntime(), CancellationToken.None);
        step.Interrupt();

        Should.Throw<ActorStepInterruptedException>(() => step.CheckBeforeCommit());
        step.HoldsMessage().ShouldBeTrue();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_application_stop_holds_the_message()
    {
        using var host = await startAsync();

        using var application = new CancellationTokenSource();
        var step = new ActorStep("actor://backfill/stopped", null, null, host.GetRuntime(), application.Token);
        await application.CancelAsync();

        step.HoldsMessage().ShouldBeTrue();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_step_cancelled_from_outside_or_timed_out_does_not_hold_its_message()
    {
        using var host = await startAsync();

        var cancelled = new ActorStep("actor://backfill/cancelled", null, null, host.GetRuntime(), CancellationToken.None);
        cancelled.Cancel();
        cancelled.CheckBeforeCommit();
        cancelled.HoldsMessage().ShouldBeFalse();

        using var execution = new CancellationTokenSource();
        var timedOut = new ActorStep("actor://backfill/timed-out", null, null, host.GetRuntime(), CancellationToken.None,
            execution.Token);
        await execution.CancelAsync();
        timedOut.HoldsMessage().ShouldBeFalse();

        // GH-6470. Not held, but it never commits either: the error policies decide
        Should.Throw<TimeoutException>(() => timedOut.CheckBeforeCommit());

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_step_interrupted_after_it_got_past_its_commit_is_not_held_and_ends_completed()
    {
        using var host = await startAsync();

        var step = new ActorStep("actor://backfill/late", null, null, host.GetRuntime(), CancellationToken.None);

        // Decided at the commit, before the interruption
        step.CheckBeforeCommit();
        step.Interrupt();

        step.HoldsMessage().ShouldBeFalse();
        step.End(true, null);
        step.Progress.Transition.ShouldBe(ActorProgressTransition.Completed);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("resumable-step")]
public class ResumableStepActor : Actor
{
    // The step's own checkpoints, kept outside the actor's state as a real step keeps them: in a table, a file, a cursor
    public static readonly ConcurrentDictionary<Guid, int> Checkpoints = new();
    public static readonly ConcurrentDictionary<Guid, Guid> EnvelopeIds = new();
    public static readonly ConcurrentDictionary<Guid, int> Finished = new();
    public static readonly ConcurrentQueue<(Guid Id, int FromPage, int Attempt)> Runs = new();
    public static volatile int PageMilliseconds = 100;

    public static void Reset()
    {
        Checkpoints.Clear();
        EnvelopeIds.Clear();
        Finished.Clear();
        Runs.Clear();
        PageMilliseconds = 100;
    }

    public Guid Id { get; set; }
    public bool Done { get; set; }

    public static ResumableStepActor Start(StartResumableStep command) => new() { Id = command.Id };

    // The shape of the actors guide's long-running step: give up quietly when the step is cancelled, or, when asked,
    // let the cancellation throw
    public async Task Handle(RunResumableStep command, ActorStep step, Envelope envelope)
    {
        EnvelopeIds[Id] = envelope.Id;
        var from = Checkpoints.GetValueOrDefault(Id);
        Runs.Enqueue((Id, from, envelope.Attempts));

        for (var page = from; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested)
            {
                if (command.ThrowsWhenCancelled) step.Cancellation.ThrowIfCancellationRequested();
                return;
            }

            try
            {
                await Task.Delay(PageMilliseconds, step.Cancellation);
            }
            catch (OperationCanceledException)
            {
                // Seen at the top of the loop
                page--;
                continue;
            }

            Checkpoints[Id] = page + 1;
            step.Report(page + 1, command.Pages, $"page {page}");
        }

        Done = true;
        Finished[Id] = Checkpoints[Id];
    }
}

public record StartResumableStep(Guid Id);

public record RunResumableStep(Guid Id, int Pages, bool ThrowsWhenCancelled);

public class StepFailedException(string message) : Exception(message);

[WolverineIgnore]
[Actor("retried-step")]
public class RetriedStepActor : Actor
{
    public static readonly ConcurrentQueue<(Guid Id, int Attempt)> Attempts = new();
    public static readonly ConcurrentDictionary<Guid, int> Succeeded = new();
    public static readonly ConcurrentDictionary<Guid, int> CheckedRuns = new();
    public static readonly ConcurrentDictionary<Guid, Guid> EnvelopeIds = new();

    public static void Reset()
    {
        Attempts.Clear();
        Succeeded.Clear();
        InlineRuns.Clear();
        CheckedRuns.Clear();
        EnvelopeIds.Clear();
    }

    public Guid Id { get; set; }

    // The runs of this actor's steps that were saved
    public int Runs { get; set; }

    public static RetriedStepActor Start(StartRetriedStep command) => new() { Id = command.Id };

    public void Handle(CheckRetriedStep command) => CheckedRuns[Id] = Runs;

    // GH-6470. Gives up quietly when its explicit timeout cancels it, on its first two attempts. Before GH-6470 the
    // quiet return reached the commit, which failed or not depending on whether the store used the cancelled token; an
    // OperationCanceledException from there is dead lettered here, so only the TimeoutException from the check before
    // the commit, which the host requeues, gets this step to its third attempt
    [MessageTimeout(1)]
    [MoveToErrorQueueOn(typeof(OperationCanceledException))]
    public async Task Handle(QuietlyTimedOutStep command, ActorStep step, Envelope envelope)
    {
        Attempts.Enqueue((Id, envelope.Attempts));
        Runs++;
        step.Report(envelope.Attempts);

        if (envelope.Attempts < 3)
        {
            try
            {
                await Task.Delay(30.Seconds(), step.Cancellation);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        Succeeded[Id] = envelope.Attempts;
    }

    // GH-6470. Gives up quietly when CancelStepAsync() cancels it, well inside its explicit timeout
    [MessageTimeout(60)]
    public async Task Handle(CancellableTimedStep command, ActorStep step, Envelope envelope)
    {
        EnvelopeIds[Id] = envelope.Id;
        Attempts.Enqueue((Id, envelope.Attempts));
        Runs++;

        for (var page = 0; page < 600; page++)
        {
            if (step.IsCancellationRequested) return;

            try
            {
                await Task.Delay(100, step.Cancellation);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            step.Report(page + 1, 600);
        }
    }

    // Fails its first two attempts
    public Task Handle(FailingStep command, ActorStep step, Envelope envelope)
    {
        Attempts.Enqueue((Id, envelope.Attempts));
        step.Report(envelope.Attempts);
        if (envelope.Attempts < 3) throw new StepFailedException($"Attempt {envelope.Attempts} failed");

        Succeeded[Id] = envelope.Attempts;
        return Task.CompletedTask;
    }

    // As TimedOutStep, retried inline. Each run must get a step whose token the earlier run's timeout did not cancel
    public static readonly ConcurrentQueue<(Guid Id, int Attempt, bool AlreadyCancelled)> InlineRuns = new();

    [MessageTimeout(1)]
    [RetryNow(typeof(OperationCanceledException), 50, 50)]
    public async Task Handle(InlineRetriedTimedOutStep command, ActorStep step, Envelope envelope)
    {
        InlineRuns.Enqueue((Id, envelope.Attempts, step.IsCancellationRequested));
        step.Report(envelope.Attempts);
        if (envelope.Attempts < 3) await Task.Delay(30.Seconds(), step.Cancellation);

        Succeeded[Id] = envelope.Attempts;
    }

    // Runs past its explicit timeout on its first two attempts
    [MessageTimeout(1)]
    public async Task Handle(TimedOutStep command, ActorStep step, Envelope envelope)
    {
        Attempts.Enqueue((Id, envelope.Attempts));
        step.Report(envelope.Attempts);
        if (envelope.Attempts < 3) await Task.Delay(30.Seconds(), step.Cancellation);

        Succeeded[Id] = envelope.Attempts;
    }
}

public record StartRetriedStep(Guid Id);

public record FailingStep(Guid Id);

public record TimedOutStep(Guid Id);

public record InlineRetriedTimedOutStep(Guid Id);

public record QuietlyTimedOutStep(Guid Id);

public record CancellableTimedStep(Guid Id);

public record CheckRetriedStep(Guid Id);
