using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.RDBMS;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-7023. An actor's message that fails its version check is retried once by Wolverine's own rule. That rule comes before
// the application's, and once it was out of attempts it moved the message to the error queue itself, so an application's
// rule for a ConcurrencyException was never asked about a message from the actor's mailbox
public abstract class application_rules_after_the_built_in_retry_7023<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    private static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_7023");

    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        ContestedActor.Runs.Clear();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task startAsync(Action<WolverineOptions> configure)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<ContestedActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<ContestedActor>();

                configure(opts);

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "contested", 1)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    // Starts an actor, and sends it a message that loses the version check on each of its first runs
    private async Task<(Guid Id, ITrackedSession Session)> loseAsync(int times)
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartContested(id));

        return (id, await sendAsync(new Contest(id, times)));
    }

    private Task<ITrackedSession> sendAsync(object message) => _host!.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(message);

    [Fact]
    public async Task the_applications_rule_decides_after_the_built_in_retry()
    {
        await startAsync(opts => opts.OnException<ConcurrencyException>().RetryTimes(5));

        var (id, session) = await loseAsync(2);

        ContestedActor.Runs[id].ShouldBe(3);
        session.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        (await Backend.ReadSagaMemberAsync(Schema, "contestedactor_saga", id, "Won")).ShouldBe(1);
    }

    [Fact]
    public async Task the_built_in_retry_comes_before_the_applications_rule()
    {
        await startAsync(opts => opts.OnException<ConcurrencyException>().Discard());

        var (id, session) = await loseAsync(1);

        ContestedActor.Runs[id].ShouldBe(2);
        session.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        (await Backend.ReadSagaMemberAsync(Schema, "contestedactor_saga", id, "Won")).ShouldBe(1);
    }

    [Fact]
    public async Task the_second_step_of_the_applications_rule_follows_the_built_in_retry()
    {
        await startAsync(opts => opts.OnException<ConcurrencyException>().RetryOnce().Then.Discard());

        var (id, session) = await loseAsync(2);

        ContestedActor.Runs[id].ShouldBe(2);
        session.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        (await Backend.ReadSagaMemberAsync(Schema, "contestedactor_saga", id, "Won")).ShouldBe(0);
    }

    // Attempts count across rules: the built-in retry was the first attempt, which is all this rule covers
    [Fact]
    public async Task a_rule_with_one_step_has_none_left_after_the_built_in_retry()
    {
        await startAsync(opts => opts.OnException<ConcurrencyException>().Discard());

        var (id, session) = await loseAsync(2);

        ContestedActor.Runs[id].ShouldBe(2);
        session.MovedToErrorQueue.SingleEnvelope<Contest>().Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task without_a_rule_of_the_application_a_second_conflict_is_a_dead_letter()
    {
        await startAsync(_ => { });

        var (id, session) = await loseAsync(2);

        ContestedActor.Runs[id].ShouldBe(2);
        session.MovedToErrorQueue.SingleEnvelope<Contest>().Attempts.ShouldBe(2);
    }

    // An invoked message already got past the built-in rule. This keeps it that way
    [Fact]
    public async Task the_applications_rule_decides_for_an_invoked_message_too()
    {
        await startAsync(opts => opts.OnException<ConcurrencyException>().RetryTimes(5));
        var id = Guid.NewGuid();
        await sendAsync(new StartContested(id));

        await _host!.MessageBus().InvokeAsync(new Contest(id, 2), TestContext.Current.CancellationToken);

        ContestedActor.Runs[id].ShouldBe(3);
        (await Backend.ReadSagaMemberAsync(Schema, "contestedactor_saga", id, "Won")).ShouldBe(1);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("contested")]
public class ContestedActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Runs = new();

    public Guid Id { get; set; }
    public int Won { get; set; }
    public int Interruptions { get; set; }

    public static ContestedActor Start(StartContested command) => new() { Id = command.Id };

    public async Task Handle(Contest command, IMessageBus bus)
    {
        // An invoked message runs on a copy of its own from storage, so its save makes the save of this run fail
        if (Runs.AddOrUpdate(Id, 1, (_, runs) => runs + 1) <= command.Losses)
        {
            await bus.InvokeAsync(new Interrupt(Id));
        }

        Won++;
    }

    public void Handle(Interrupt command) => Interruptions++;
}

public record StartContested(Guid Id);

/// <summary>Loses the version check on each of its first <paramref name="Losses" /> runs</summary>
public record Contest(Guid Id, int Losses);

public record Interrupt(Guid Id);

// The backends this specification runs on
public class application_rules_after_the_built_in_retry_7023_on_postgresql : application_rules_after_the_built_in_retry_7023<PostgresqlActors>;

public class application_rules_after_the_built_in_retry_7023_on_sqlserver : application_rules_after_the_built_in_retry_7023<SqlServerActors>;
