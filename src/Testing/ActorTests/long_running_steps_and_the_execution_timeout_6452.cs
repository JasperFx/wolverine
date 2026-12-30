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
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6452. A long-running step is not bound by the message execution timeout. With a 1 second DefaultExecutionTimeout,
// a 3 second step used to be cancelled at 1 second and reported Interrupted; it now runs to the end, and is still
// stopped by CancelStepAsync(), by this node giving the actor's slot up, by the application stopping, and by an
// explicit [MessageTimeout] on its handler
public abstract class long_running_steps_and_the_execution_timeout_6452<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6452");

    private IHost _host = null!;
    private bool _stopped;
    private readonly RecordingProgressObserver _observer = new();

    public async ValueTask InitializeAsync()
    {
        TimedStepActor.Reset();

        // A step interrupted by the test before this one is left for the slot's next owner (GH-6454). That is this host,
        // which can take it before ResetResourceState() below deletes it, and then runs its 30 seconds in this test
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Short on purpose: every step below outlives it
                opts.DefaultExecutionTimeout = 1.Seconds();
                opts.Durability.DrainTimeout = 1.Seconds();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<TimedStepActor>()
                    .IncludeType<ExplicitlyTimedStepActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<TimedStepActor>();
                opts.AddSagaType<ExplicitlyTimedStepActor>();

                opts.Services.AddSingleton<IActorProgressObserver>(_observer);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "steps", 2));
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stopped) await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private ActorProgressTransition[] transitionsOf(Uri actor) =>
        _observer.Seen.Where(x => x.ActorUri == actor.ToString()).Select(x => x.Transition).ToArray();

    private Task waitForTheEndAsync(Uri actor) =>
        Poll.UntilAsync(() => transitionsOf(actor).Any(x => x != ActorProgressTransition.Started &&
                                                            x != ActorProgressTransition.Progressed), 60.Seconds());

    private async Task<Uri> startAsync(int pages, int pageMilliseconds)
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartTimedStep(id));

        await _host.MessageBus().SendAsync(new RunTimedStep(id, pages, pageMilliseconds));
        return new Uri($"actor://timed-step/{id}");
    }

    private Task pastTheExecutionTimeoutAsync(Uri actor) =>
        // 15 pages of 100ms each is 1.5 seconds into the step, past the 1 second execution timeout
        Poll.UntilAsync(() => theRegistry.ProgressOf(actor)?.Processed >= 15, 30.Seconds());

    [Fact]
    public void only_the_default_execution_timeout_is_lifted_and_only_for_a_step()
    {
        var options = theRuntime.Options;

        theRuntime.Handlers.ChainFor<RunTimedStep>()!.DetermineMessageTimeout(options)
            .ShouldBe(Timeout.InfiniteTimeSpan);

        // An actor message whose handler does not take an ActorStep keeps the default
        theRuntime.Handlers.ChainFor<CheckTimedStep>()!.DetermineMessageTimeout(options).ShouldBe(1.Seconds());

        // An explicit timeout on a step's handler still applies. [MessageTimeout] only reaches the chain when it compiles
        // on first use, so an_explicit_message_timeout_still_bounds_a_step_and_reports_it_failed checks it end to end
    }

    [Fact]
    public async Task a_step_that_outlives_the_execution_timeout_completes_and_saves_its_state()
    {
        // 15 pages of 200ms: 3 seconds against a 1 second execution timeout
        var actor = await startAsync(15, 200);
        await waitForTheEndAsync(actor);

        var seen = transitionsOf(actor);
        seen.First().ShouldBe(ActorProgressTransition.Started);
        seen.ShouldContain(ActorProgressTransition.Progressed);
        seen.Last().ShouldBe(ActorProgressTransition.Completed);
        seen.ShouldNotContain(ActorProgressTransition.Interrupted);

        var progress = theRegistry.ProgressOf(actor)!;
        progress.Processed.ShouldBe(15);
        progress.Total.ShouldBe(15);

        // The state the step changed was saved after the execution timeout had passed
        var id = Guid.Parse(actor.Segments.Last());
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new CheckTimedStep(id));
        TimedStepActor.Checked[id].ShouldBe(15);
    }

    [Fact]
    public async Task cancel_step_still_cancels_a_step_past_the_execution_timeout()
    {
        var actor = await startAsync(300, 100);
        await pastTheExecutionTimeoutAsync(actor);

        theRegistry.ProgressOf(actor)!.Transition.ShouldBe(ActorProgressTransition.Progressed);

        (await theRegistry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        await waitForTheEndAsync(actor);
        transitionsOf(actor).Last().ShouldBe(ActorProgressTransition.Cancelled);
    }

    [Fact]
    public async Task giving_the_slot_up_interrupts_a_step_still_running_after_the_drain()
    {
        var actor = await startAsync(300, 100);
        await pastTheExecutionTimeoutAsync(actor);

        var identity = actor.ToString();
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        var slot = theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);

        // The drain waits out its 1 second for the running step, then the slot is released and the step interrupted
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);

        await waitForTheEndAsync(actor);
        transitionsOf(actor).Last().ShouldBe(ActorProgressTransition.Interrupted);
        TimedStepActor.StoppedAt[Guid.Parse(actor.Segments.Last())].ShouldBeLessThan(300);

        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
    }

    [Fact]
    public async Task the_application_stopping_interrupts_a_step()
    {
        var actor = await startAsync(300, 100);
        await pastTheExecutionTimeoutAsync(actor);

        _stopped = true;
        await _host.StopAsync(TestContext.Current.CancellationToken);

        await waitForTheEndAsync(actor);
        transitionsOf(actor).Last().ShouldBe(ActorProgressTransition.Interrupted);
        TimedStepActor.StoppedAt[Guid.Parse(actor.Segments.Last())].ShouldBeLessThan(300);
    }

    [Fact]
    public async Task an_explicit_message_timeout_still_bounds_a_step_and_reports_it_failed()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://explicitly-timed-step/{id}");
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartExplicitlyTimedStep(id));

        // 300 pages of 100ms against [MessageTimeout(2)]
        await _host.MessageBus().SendAsync(new RunExplicitlyTimedStep(id, 300, 100));

        await waitForTheEndAsync(actor);

        // Nothing takes a timed out step over, so it failed rather than being interrupted
        var ended = _observer.Seen.Where(x => x.ActorUri == actor.ToString())
            .First(x => x.Transition != ActorProgressTransition.Started &&
                        x.Transition != ActorProgressTransition.Progressed);
        ended.Transition.ShouldBe(ActorProgressTransition.Failed);
        ended.ExceptionType.ShouldBe(typeof(TimeoutException).FullName);
        ended.Processed.ShouldBeGreaterThan(5);
        ended.Processed.ShouldBeLessThan(300);
    }
}

public class long_running_steps_and_the_execution_timeout_6452_on_postgresql
    : long_running_steps_and_the_execution_timeout_6452<PostgresqlActors>;

public class long_running_steps_and_the_execution_timeout_6452_on_sqlserver
    : long_running_steps_and_the_execution_timeout_6452<SqlServerActors>;

// GH-6452. How a step tells the application stopping or a handover from the handler's own timeout
public class actor_step_end_after_the_execution_timeout_6452
{
    private static async Task<(IHost Host, RecordingProgressObserver Observer)> startAsync()
    {
        var observer = new RecordingProgressObserver();
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BackfillActor>();
                new PostgresqlActors().PersistMessages(opts, "actor_step_end_6452");
                opts.AddSagaType<BackfillActor>();
                opts.Services.AddSingleton<IActorProgressObserver>(observer);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t =>
                        new PostgresqlActors().UseSlots(opts, t, "actor_step_end_6452", "steps", 1));
                });
            }).StartAsync();

        return (host, observer);
    }

    [Fact]
    public async Task a_step_whose_handler_timed_out_is_reported_as_failed_with_a_timeout()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        using var execution = new CancellationTokenSource();
        var step = new ActorStep("actor://backfill/timed-out", null, null, host.GetRuntime(), CancellationToken.None,
            execution.Token);

        await execution.CancelAsync();
        step.IsCancellationRequested.ShouldBeTrue();
        step.End(false, new OperationCanceledException());

        var ended = await observer.EndOf("actor://backfill/timed-out");
        ended.Transition.ShouldBe(ActorProgressTransition.Failed);
        ended.ExceptionType.ShouldBe(typeof(TimeoutException).FullName);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_step_interrupted_by_a_handover_is_reported_as_interrupted_even_with_an_execution_token()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        using var execution = new CancellationTokenSource();
        var step = new ActorStep("actor://backfill/handed-over", null, null, host.GetRuntime(), CancellationToken.None,
            execution.Token);

        step.Interrupt();
        step.IsCancellationRequested.ShouldBeTrue();
        step.End(true, null);

        (await observer.EndOf("actor://backfill/handed-over")).Transition.ShouldBe(ActorProgressTransition.Interrupted);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_step_whose_application_stopped_is_reported_as_interrupted_even_with_an_execution_token()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        // The application stopping cancels both: the execution token is linked to it
        using var application = new CancellationTokenSource();
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(application.Token);
        var step = new ActorStep("actor://backfill/stopped", null, null, host.GetRuntime(), application.Token,
            execution.Token);

        await application.CancelAsync();
        step.End(false, new OperationCanceledException());

        (await observer.EndOf("actor://backfill/stopped")).Transition.ShouldBe(ActorProgressTransition.Interrupted);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("timed-step")]
public class TimedStepActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> StoppedAt = new();
    public static readonly ConcurrentDictionary<Guid, int> Checked = new();

    public static void Reset()
    {
        StoppedAt.Clear();
        Checked.Clear();
    }

    public Guid Id { get; set; }
    public int PagesDone { get; set; }

    public static TimedStepActor Start(StartTimedStep command) => new() { Id = command.Id };

    // The shape of the actors guide's long-running step: give up quietly when the step is cancelled
    public async Task Handle(RunTimedStep command, ActorStep step)
    {
        for (var page = 0; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested)
            {
                StoppedAt[Id] = page;
                return;
            }

            try
            {
                await Task.Delay(command.PageMilliseconds, step.Cancellation);
            }
            catch (OperationCanceledException)
            {
                // Seen at the top of the loop
                continue;
            }

            PagesDone = page + 1;
            step.Report(page + 1, command.Pages, $"page {page}");
        }
    }

    public void Handle(CheckTimedStep command) => Checked[Id] = PagesDone;
}

public record StartTimedStep(Guid Id);

public record RunTimedStep(Guid Id, int Pages, int PageMilliseconds);

public record CheckTimedStep(Guid Id);

[WolverineIgnore]
[Actor("explicitly-timed-step")]
public class ExplicitlyTimedStepActor : Actor
{
    public Guid Id { get; set; }

    public static ExplicitlyTimedStepActor Start(StartExplicitlyTimedStep command) => new() { Id = command.Id };

    // An explicit timeout on a step's handler still bounds it
    [MessageTimeout(2)]
    public async Task Handle(RunExplicitlyTimedStep command, ActorStep step)
    {
        for (var page = 0; page < command.Pages; page++)
        {
            await Task.Delay(command.PageMilliseconds, step.Cancellation);
            step.Report(page + 1, command.Pages, $"page {page}");
        }
    }
}

public record StartExplicitlyTimedStep(Guid Id);

public record RunExplicitlyTimedStep(Guid Id, int Pages, int PageMilliseconds);
