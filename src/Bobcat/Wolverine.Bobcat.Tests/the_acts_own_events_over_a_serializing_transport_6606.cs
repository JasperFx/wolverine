using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.Hosting;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace Wolverine.Bobcat.Tests.TheActsOwnEventsOverTheWire;

// GH-6606: the act's own commits were told from a cascade's by ReferenceEquals(envelope.Message, dispatched). An act
// whose message goes through a transport that serializes -- a real broker this application listens to, TCP here -- is
// handled as a deserialized copy, so ThenEvents saw none of its commits. The envelope id survives the trip, so a commit
// whose envelope carries the id of an envelope the act's message was sent in is the act's own too.
// Found in CritterStackSamples#61.

public record OpenWireTab(string Name);
public record CloseWireTab(Guid TabId);
public record ArchiveWireTab(Guid TabId);

public record WireTabOpened(string Name);
public record WireTabClosed;
public record WireTabArchived;

public class WireTab
{
    public Guid Id { get; set; }
    public static WireTab Create(WireTabOpened e) => new();
    public void Apply(WireTabClosed e) { }
    public void Apply(WireTabArchived e) { }
}

public static class WireTabHandlers
{
    public static StartStream Handle(OpenWireTab command)
        => Storage.StartStream<WireTab>(Guid.CreateVersion7(), new WireTabOpened(command.Name));

    // The cascade stays local: its commit must still not count as the act's own
    public static ArchiveWireTab Handle(CloseWireTab command, [WriteModel(nameof(CloseWireTab.TabId))] IEventStream<WireTab> tab)
    {
        tab.AppendOne(new WireTabClosed());
        return new ArchiveWireTab(command.TabId);
    }

    public static void Handle(ArchiveWireTab command, [WriteModel(nameof(ArchiveWireTab.TabId))] IEventStream<WireTab> tab)
        => tab.AppendOne(new WireTabArchived());
}

public sealed class WireTabHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var port = PortFinder.GetAvailablePort();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(WireTabHandlers));

                // The act's own messages leave through TCP and come back to this application deserialized
                opts.ListenAtPort(port);
                opts.PublishMessage<OpenWireTab>().ToPort(port);
                opts.PublishMessage<CloseWireTab>().ToPort(port);

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "bobcat_acts_own_events_wire";
                    m.DisableNpgsqlLogging = true;
                    m.AutoCreateSchemaObjects = AutoCreate.All;
                }).IntegrateWithWolverine();
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is null) return;
        await Host.StopAsync();
        Host.Dispose();
    }
}

public class the_acts_own_events_over_a_serializing_transport(WireTabHost app)
    : WolverineSpec(app.Host), IClassFixture<WireTabHost>
{
    [Fact]
    public async Task a_stream_the_handler_started_is_the_acts_own()
    {
        await WhenReceived(new OpenWireTab("the regulars"));

        // The handler ran on a copy: the premise of the test
        var session = Scenario.LastAct.Session.ShouldNotBeNull();
        session.Executed.SingleMessage<OpenWireTab>().ShouldNotBeSameAs(session.Sent.SingleMessage<OpenWireTab>());

        ThenEvents(new WireTabOpened("the regulars"));
        TheStartedStream<WireTab>().ShouldNotBe(Guid.Empty);
        Scenario.LastAct.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task a_cascades_events_are_still_not_the_acts()
    {
        var theTab = Guid.CreateVersion7();
        await GivenEvents<WireTab>(theTab, new WireTabOpened("the regulars"));

        await WhenReceived(new CloseWireTab(theTab));

        ThenEvents(new WireTabClosed());
        ThenEventsOn<WireTab>(theTab, new WireTabClosed(), new WireTabArchived());
    }
}
