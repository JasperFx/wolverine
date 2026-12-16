using Bobcat;
using Bobcat.Engine;
using IntegrationTests;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.Hosting;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;

namespace Wolverine.Bobcat.Tests;

// The Wolverine 7.2 release rehearsal's spec-failure diagnostics: each failure names its likeliest cause rather than
// only what it found missing. GH-6652 (the inner-exception chain), GH-6653 (an unregistered view), GH-6654 (an event
// never forwarded to its handler).
[Collection(nameof(DiagnosticsCollection))]
public class rehearsal_failure_diagnostics(DiagnosticsHost app) : WolverineSpec(app.Host)
{
    [Fact]
    public async Task an_act_failure_carries_the_inner_exception_chain_6652()
    {
        await WhenReceived(new FailWrapped());

        var message = Should.Throw<SpecificationFailedException>(() => ThenEmitted<JournalPosted>()).Message;

        message.ShouldStartWith("The act failed: InvalidOperationException: Could not post the journal");
        message.ShouldContain(" ---> NotImplementedException: TODO: post the journal");
    }

    [Fact]
    public async Task an_aggregate_whose_apply_throws_names_the_apply_to_write_6652()
    {
        var theJournal = Guid.NewGuid();
        await GivenEvents<Journal>(theJournal, new JournalOpened(theJournal));

        await WhenReceived(new PostToJournal(theJournal));

        // The rehearsal's case: Marten's ApplyEventException wrapping the TODO the scaffolded Apply body throws, which
        // is the line that says what to do. Since JasperFx 3.28 (jasperfx#1433) the ApplyEventException's own message
        // names the event, the projected type and that inner exception, so the chain does not repeat it
        var message = Should.Throw<SpecificationFailedException>(() => ThenEmitted<JournalPosted>()).Message;

        message.ShouldStartWith("The act failed: ApplyEventException: Failure to apply event #");
        message.ShouldContain("(JournalOpened) to Journal: NotImplementedException: TODO: Journal.Apply(JournalOpened)");
        message.Split("TODO: Journal.Apply(JournalOpened)").Length.ShouldBe(2, "the inner message is said once");
    }

    [Fact]
    public async Task the_recorded_step_carries_the_inner_exception_too_6652()
    {
        var recording = await Recordings.RecordAsync(async () =>
        {
            await WhenReceived(new FailWrapped());
            ThenEmitted<JournalPosted>();
        });

        var then = recording.Step("JournalPosted is emitted");
        then.Status.ShouldBe(ResultStatus.failed);
        recording.GatheredFailures()!.ShouldContain(" ---> NotImplementedException: TODO: post the journal");
    }

    [Fact]
    public async Task a_view_no_projection_builds_says_it_is_not_registered_6653()
    {
        var message = (await Should.ThrowAsync<SpecificationFailedException>(() =>
            ThenReadModel<UnregisteredView>(Guid.NewGuid()))).Message;

        message.ShouldContain("no projection registered with the store builds an UnregisteredView");
        message.ShouldContain("opts.Projections.Snapshot<UnregisteredView>(SnapshotLifecycle.Inline)");
        message.ShouldNotContain("nothing routed to this id");
    }

    [Fact]
    public async Task a_registered_view_with_no_document_keeps_the_routing_sentence_6653()
    {
        var message = (await Should.ThrowAsync<SpecificationFailedException>(() =>
            ThenReadModel<Item>(Guid.NewGuid()))).Message;

        message.ShouldContain("either nothing routed to this id or its identity rule differs");
        message.ShouldNotContain("no projection registered");
    }

    [Fact]
    public async Task a_missing_caused_event_says_its_trigger_was_never_forwarded_6654()
    {
        var theItem = Guid.NewGuid();
        await WhenReceived(new ChangePrice(theItem));

        var message = Should.Throw<SpecificationFailedException>(() => ThenCaused<ItemArchived>()).Message;

        message.ShouldContain("MISSING");
        message.ShouldContain("PriceChanged was appended and Wolverine handles it (ArchiveOnPriceChangeHandler), but no message carried it");
        message.ShouldContain("UseFastEventForwarding");

        // PriceAudited was appended too, but nothing waits for it, so it is not the explanation
        message.ShouldNotContain("PriceAudited was appended");
    }

    [Fact]
    public async Task a_message_never_sent_says_its_trigger_was_never_forwarded_6654()
    {
        await WhenReceived(new ChangePrice(Guid.NewGuid()));

        Should.Throw<SpecificationFailedException>(() => ThenMessageSent<ArchiveItem>())
            .Message.ShouldContain("PriceChanged was appended and Wolverine handles it");
    }

    [Fact]
    public async Task the_activity_report_says_a_cascaded_handler_stopped_on_a_missing_entity_6673()
    {
        var recording = await Recordings.RecordAsync(async () =>
        {
            await WhenReceived(new SubmitOrder(Guid.NewGuid()));
            ThenCaused<OrderPublished>();
        });

        // Wolverine counts the stop a success; the report says it was one, and why
        var events = recording.Reports.OfType<MessageActivityReport>().Single().Cells
            .Where(x => x.Name == "event").Select(x => x.DisplayText).ToList();
        events.ShouldContain(x => x.StartsWith("MessageSucceeded, but the handler stopped: the required OrderData (") &&
                                  x.EndsWith(") was not found"));

        // Only the stopped handler's success says so, not the act's own
        events.Count(x => x == "MessageSucceeded").ShouldBe(1);
    }

    [Fact]
    public async Task a_missing_caused_event_names_the_cascaded_handler_that_stopped_6673()
    {
        await WhenReceived(new SubmitOrder(Guid.NewGuid()));

        var message = Should.Throw<SpecificationFailedException>(() => ThenCaused<OrderPublished>()).Message;

        message.ShouldContain("MISSING");
        message.ShouldContain("PublishOrder was handled, but its handler stopped before it ran: the required OrderData (");
        message.ShouldContain("OnMissing = OnMissing.ThrowException");
    }

    [Fact]
    public async Task a_missing_event_names_the_acts_own_handler_that_stopped_6673()
    {
        await WhenReceived(new PublishOrder(Guid.NewGuid()));

        Should.Throw<SpecificationFailedException>(() => ThenEvents(typeof(OrderPublished)))
            .Message.ShouldContain("PublishOrder was handled, but its handler stopped before it ran");
    }

    [Fact]
    public async Task a_handler_that_found_its_entity_gets_no_stopped_hint_6673()
    {
        var theOrder = Guid.NewGuid();
        await GivenReadModel(new OrderData { Id = theOrder });

        await WhenReceived(new PublishOrder(theOrder));

        // It ran: its event is there, and a step that misses something else says nothing about a stop
        ThenEvents(typeof(OrderPublished));
        Should.Throw<SpecificationFailedException>(() => ThenEvents(typeof(JournalPosted))).Message.ShouldNotContain("stopped");
    }

    [Fact]
    public async Task a_caused_event_that_is_missing_for_another_reason_gets_no_forwarding_hint_6654()
    {
        // OpenJournal appends nothing, so there is no event whose handler could have been starved
        await WhenReceived(new OpenJournal(Guid.NewGuid()));

        Should.Throw<SpecificationFailedException>(() => ThenCaused<ItemArchived>())
            .Message.ShouldNotContain("never forwarded");
    }
}

public sealed class DiagnosticsHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bobcat_diagnostics";
                        m.DisableNpgsqlLogging = true;
                        m.Projections.Snapshot<Item>(SnapshotLifecycle.Inline);

                        // Journal is aggregated live, and UnregisteredView is never registered (GH-6653)
                    })
                    // Event forwarding deliberately off: the rehearsal's dead automation (GH-6654)
                    .IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(JournalHandlers))
                    .IncludeType(typeof(ChangePriceHandler))
                    .IncludeType(typeof(ArchiveOnPriceChangeHandler))
                    .IncludeType(typeof(ArchiveItemHandler))
                    .IncludeType(typeof(SubmitOrderHandler))
                    .IncludeType(typeof(PublishOrderHandler));
            })
            .StartAsync();

        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

[CollectionDefinition(nameof(DiagnosticsCollection))]
public class DiagnosticsCollection : ICollectionFixture<DiagnosticsHost>;

public record FailWrapped;

public record OpenJournal(Guid JournalId);

public record PostToJournal(Guid JournalId);

public record JournalOpened(Guid JournalId);

public record JournalPosted(Guid JournalId);

/// <summary>A scaffolded aggregate whose Apply body is still the TODO.</summary>
public class Journal
{
    public Guid Id { get; set; }

    public void Apply(JournalOpened e) => throw new NotImplementedException("TODO: Journal.Apply(JournalOpened)");
}

public static class JournalHandlers
{
    public static void Handle(FailWrapped command)
        => throw new InvalidOperationException("Could not post the journal",
            new NotImplementedException("TODO: post the journal"));

    public static void Handle(OpenJournal command)
    {
    }

    public static JournalPosted Handle(PostToJournal command, [WriteModel] Journal journal) => new(command.JournalId);
}

/// <summary>Never registered as a projection (GH-6653).</summary>
public class UnregisteredView
{
    public Guid Id { get; set; }
}

public record ChangePrice(Guid ItemId);

public record PriceChanged(Guid ItemId);

public record PriceAudited(Guid ItemId);

public record ArchiveItem(Guid ItemId);

public record ItemArchived(Guid ItemId);

public class Item
{
    public Guid Id { get; set; }
    public bool Archived { get; set; }

    public void Apply(PriceChanged e) => Id = e.ItemId;
    public void Apply(PriceAudited e) { }
    public void Apply(ItemArchived e) => Archived = true;
}

public static class ChangePriceHandler
{
    public static StartStream Handle(ChangePrice command)
        => Storage.StartStream<Item>(command.ItemId, new PriceChanged(command.ItemId), new PriceAudited(command.ItemId));
}

// The automation: it only ever runs when PriceChanged is forwarded to Wolverine
public static class ArchiveOnPriceChangeHandler
{
    public static ArchiveItem Handle(PriceChanged e) => new(e.ItemId);
}

public static class ArchiveItemHandler
{
    public static ItemArchived Handle(ArchiveItem command, [WriteModel] Item item) => new(command.ItemId);
}

// GH-6673: an automation whose required entity is missing stops with a log line, and Wolverine counts it a success
public record SubmitOrder(Guid OrderId);

public record PublishOrder(Guid OrderId);

public record OrderPublished(Guid OrderId);

public class OrderData
{
    public Guid Id { get; set; }
}

public static class SubmitOrderHandler
{
    public static PublishOrder Handle(SubmitOrder command) => new(command.OrderId);
}

public static class PublishOrderHandler
{
    public static StartStream Handle(PublishOrder command, [Entity(nameof(PublishOrder.OrderId))] OrderData data)
        => Storage.StartStream<Journal>(command.OrderId, new OrderPublished(command.OrderId));
}
