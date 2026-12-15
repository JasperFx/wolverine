using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.ExternalSystem6603;

// GH-6603 / GH-6604, from the ShoppingCart sample (JasperFx/CritterStackSamples#61).
//
// GH-6603: describe-event-model, write-specs and scaffold build the host and never start it. A listener's
// .ExternalSystem("..."), a subscriber's .ExternalSystem("...") and DefaultIncomingMessage<T>() (which
// ReceiveRawJson calls) used to be delayed endpoint configuration that only ran when the endpoint compiled, so on
// that path the translation slice stayed a MessageHandler and the outbound edge was missing. external_system_3989
// and event_model_slice_pattern_defaults_6553 only ever start the host; these build it the way the commands do.
//
// GH-6604: ApplyExternalSystems claimed TriggerLabel ("Inventory system → ..."), a Derived claim that beat and
// disagreed with the label a declared translation gives -- the GH-4181 rule is that a derived source never claims it.
public class external_system_unstarted_host_6603
{
    private const string ServiceName = "Cart6603";
    private const string DeclaredLabel = "The inventory system reports";

    private static void configure(WolverineOptions opts, int inboundPort, int outboundPort, bool declareModel)
    {
        opts.ServiceName = ServiceName;
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(InventoryReportedHandler))
            .IncludeType(typeof(ArchiveItemHandler));

        // inbound: the inventory system pushes raw JSON onto this listener; DefaultIncomingMessage<T> is what
        // ReceiveRawJson<T> calls on the Kafka and NATS listeners
        ((ListenerConfiguration)opts.ListenAtPort(inboundPort))
            .DefaultIncomingMessage<InventoryReported>()
            .ExternalSystem("Inventory system");

        // outbound: archived items go to the order system
        opts.PublishMessage<ItemArchived>().ToPort(outboundPort).ExternalSystem("Order system");

        if (declareModel)
        {
            opts.Services.AddEventModel(ServiceName, m =>
                m.Translation(nameof(InventoryReported))
                    .Command<InventoryReported>()
                    .TriggeredBy(DeclaredLabel, TriggerKind.External)
                    .ExternalSystem("Inventory system", ExternalSystemDirection.Inbound));
        }
    }

    /// <summary>
    ///     The host the way <c>describe-event-model</c>, <c>write-specs</c> and <c>scaffold</c> build it: built,
    ///     the code file collections resolved under the codegen flag, never started.
    /// </summary>
    private static async Task<T> withUnstartedHost<T>(int inboundPort, int outboundPort, bool declareModel,
        Func<IHost, Task<T>> action)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts => configure(opts, inboundPort, outboundPort, declareModel))
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await action(host);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static Task<EventModelDescriptor> describeUnstarted(int inboundPort, int outboundPort)
        => withUnstartedHost(inboundPort, outboundPort, false,
            host => Task.FromResult(WolverineEventModelSource.Describe(host.Services.GetRequiredService<WolverineOptions>())));

    [Fact]
    public async Task the_listener_metadata_is_on_the_endpoint_before_the_host_starts()
    {
        var inbound = PortFinder.GetAvailablePort();
        var outbound = PortFinder.GetAvailablePort();

        await withUnstartedHost(inbound, outbound, false, host =>
        {
            var endpoints = host.Services.GetRequiredService<WolverineOptions>().Transports.AllEndpoints().ToArray();

            var listener = endpoints.Single(x => x.Uri.Port == inbound);
            listener.ExternalSystemName.ShouldBe("Inventory system");
            listener.MessageType.ShouldBe(typeof(InventoryReported));

            endpoints.Single(x => x.Uri.Port == outbound).ExternalSystemName.ShouldBe("Order system");
            return Task.FromResult(true);
        });
    }

    [Fact]
    public async Task an_inbound_external_listener_makes_an_external_translation_on_an_unstarted_host()
    {
        var inbound = PortFinder.GetAvailablePort();
        var model = await describeUnstarted(inbound, PortFinder.GetAvailablePort());

        var slice = model.Slices.Single(x => x.Name == nameof(InventoryReported));

        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.Pattern.ShouldBe(SlicePattern.Translation);

        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Inventory system");
        system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        system.EndpointUri.ShouldBe($"tcp://localhost:{inbound}/");

        // ApplyExternalEvents: the command arrives from the system the listener names, not the listener itself
        slice.ExternalSystemFor(slice.CommandType!).ShouldBe("Inventory system");
    }

    [Fact]
    public async Task an_outbound_external_subscriber_puts_the_edge_on_the_publishing_slice_on_an_unstarted_host()
    {
        var outbound = PortFinder.GetAvailablePort();
        var model = await describeUnstarted(PortFinder.GetAvailablePort(), outbound);

        var slice = model.Slices.Single(x => x.Name == nameof(ArchiveItem));
        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Order system");
        system.Direction.ShouldBe(ExternalSystemDirection.Outbound);
        system.EndpointUri.ShouldBe($"tcp://localhost:{outbound}/");
    }

    [Fact]
    public async Task the_derived_inbound_translation_leaves_the_trigger_label_unclaimed()
    {
        // GH-6604: the origin names the system and the listener; the label is a declaration's to give
        var model = await describeUnstarted(PortFinder.GetAvailablePort(), PortFinder.GetAvailablePort());

        var slice = model.Slices.Single(x => x.Name == nameof(InventoryReported));
        slice.TriggerLabel.ShouldBeNull();
        slice.Claims(EventModelRole.TriggerLabel).ShouldBeFalse();
        slice.TriggerOrigin.ShouldBeOfType<PublisherOrigin>().Label.ShouldStartWith("Inventory system → ");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_declared_translation_next_to_an_external_listener_raises_no_trigger_hotspot(bool started)
    {
        var inbound = PortFinder.GetAvailablePort();
        var outbound = PortFinder.GetAvailablePort();

        EventModelDescriptor model;
        if (started)
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts => configure(opts, inbound, outbound, true))
                .StartAsync(TestContext.Current.CancellationToken);

            model = (await WolverineEventModelExport.AssembleSetAsync(host.Services,
                token: TestContext.Current.CancellationToken)).Models.Single();

            await host.StopAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            model = await withUnstartedHost(inbound, outbound, true, async host =>
                (await WolverineEventModelExport.AssembleSetAsync(host.Services,
                    token: TestContext.Current.CancellationToken)).Models.Single());
        }

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(InventoryReported));

        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.TriggerLabel.ShouldBe(DeclaredLabel);
        slice.Pattern.ShouldBe(SlicePattern.Translation);

        slice.Hotspots.ShouldNotContain(x => x.Origin == HotspotOrigin.SourceDisagreement &&
                                             (x.Role == EventModelRole.TriggerKind || x.Role == EventModelRole.TriggerLabel));
    }
}

#region sample types for GH-6603

public record InventoryReported(Guid ProductId, int Inventory);

public record InventoryAdjusted(Guid ProductId, int Inventory);

public record ArchiveItem(Guid CartId, Guid ProductId);

public record ItemArchived(Guid CartId);

public static class InventoryReportedHandler
{
    public static InventoryAdjusted Handle(InventoryReported message) => new(message.ProductId, message.Inventory);
}

public static class ArchiveItemHandler
{
    public static ItemArchived Handle(ArchiveItem command) => new(command.CartId);
}

#endregion
