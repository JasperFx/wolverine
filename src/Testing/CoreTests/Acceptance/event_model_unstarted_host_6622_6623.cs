using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.UnstartedHost6622;

// GH-6622 / GH-6623, follow-ups to GH-6603 (external_system_unstarted_host_6603). describe-event-model, write-specs
// and scaffold build the host and never start it, so delayed endpoint configuration never runs on that path.
//
// GH-6622: .Named("...") was still delayed, so an unbound listener's trigger-only slice was named after the
// endpoint's Uri instead of its name, and a subscriber kept its Uri as its name.
//
// GH-6623: a slice bound to a listener only through a sticky handler has to show that listener's external system
// and inbound translation on the unstarted host too. AddStickyHandler(Type) is recorded on the endpoint eagerly;
// [StickyHandler("name")] finds its endpoint by name, which only worked once .Named() applied immediately -- before
// that, the handler graph (built before any endpoint compiles, started host or not) never found the named listener
// and made a local queue of that name instead.
public class event_model_unstarted_host_6622_6623
{
    private const string ServiceName = "Unstarted6622";

    private sealed record Ports(int Unbound, int Sticky, int Named, int Outbound);

    private static Ports newPorts() => new(PortFinder.GetAvailablePort(), PortFinder.GetAvailablePort(),
        PortFinder.GetAvailablePort(), PortFinder.GetAvailablePort());

    private static void configure(WolverineOptions opts, Ports ports)
    {
        opts.ServiceName = ServiceName;
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(ShipmentDispatchedHandler))
            .IncludeType(typeof(CarrierScannedHandler))
            .IncludeType(typeof(ArchiveShipmentHandler));

        // GH-6622: an inbound listener bound to no slice still renders, as a slice named after the listener
        opts.ListenAtPort(ports.Unbound).ExternalSystem("Legacy ERP").Named("erp-feed");

        // GH-6623: bound to its slice only through a sticky handler type
        opts.ListenAtPort(ports.Sticky).ExternalSystem("Warehouse").AddStickyHandler(typeof(ShipmentDispatchedHandler));

        // GH-6622 + GH-6623: bound only through [StickyHandler("carrier-feed")], which finds the listener by name
        opts.ListenAtPort(ports.Named).ExternalSystem("Carrier").Named("carrier-feed");

        // GH-6622: a subscriber's name too
        opts.PublishMessage<ShipmentArchived>().ToPort(ports.Outbound).Named("archive-out");
    }

    /// <summary>
    ///     The host the way <c>describe-event-model</c>, <c>write-specs</c> and <c>scaffold</c> build it: built,
    ///     the code file collections resolved under the codegen flag, never started.
    /// </summary>
    private static async Task<T> withUnstartedHost<T>(Ports ports, Func<IHost, Task<T>> action)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts => configure(opts, ports))
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await action(host);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static Task<EventModelDescriptor> describeUnstarted(Ports ports)
        => withUnstartedHost(ports,
            host => Task.FromResult(WolverineEventModelSource.Describe(host.Services.GetRequiredService<WolverineOptions>())));

    private static async Task<EventModelDescriptor> describe(Ports ports, bool started)
    {
        if (!started) return await describeUnstarted(ports);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, ports))
            .StartAsync(TestContext.Current.CancellationToken);

        var model = WolverineEventModelSource.Describe(host.GetRuntime());
        await host.StopAsync(TestContext.Current.CancellationToken);
        return model;
    }

    [Fact]
    public async Task the_endpoint_names_are_on_the_endpoints_before_the_host_starts()
    {
        var ports = newPorts();

        await withUnstartedHost(ports, host =>
        {
            var endpoints = host.Services.GetRequiredService<WolverineOptions>().Transports.AllEndpoints().ToArray();

            endpoints.Single(x => x.Uri.Port == ports.Unbound).EndpointName.ShouldBe("erp-feed");
            endpoints.Single(x => x.Uri.Port == ports.Named).EndpointName.ShouldBe("carrier-feed");
            endpoints.Single(x => x.Uri.Port == ports.Outbound).EndpointName.ShouldBe("archive-out");
            return Task.FromResult(true);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_unbound_named_listener_renders_as_a_slice_named_after_the_listener(bool started)
    {
        var ports = newPorts();
        var model = await describe(ports, started);

        var slice = model.Slices.Single(x => x.Name == "erp-feed");
        slice.Pattern.ShouldBe(SlicePattern.Translation);
        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.CommandType.ShouldBeNull();
        slice.TriggerOrigin.ShouldBeOfType<PublisherOrigin>().Label.ShouldBe("Legacy ERP → erp-feed");

        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Legacy ERP");
        system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        system.EndpointUri.ShouldBe($"tcp://localhost:{ports.Unbound}/");

        model.Slices.ShouldNotContain(x => x.Name == $"tcp://localhost:{ports.Unbound}/");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_slice_stuck_to_a_listener_by_handler_type_is_its_inbound_translation(bool started)
    {
        var ports = newPorts();
        var model = await describe(ports, started);

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(ShipmentDispatched));
        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.Pattern.ShouldBe(SlicePattern.Translation);

        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Warehouse");
        system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        system.EndpointUri.ShouldBe($"tcp://localhost:{ports.Sticky}/");

        slice.ExternalSystemFor(slice.CommandType!).ShouldBe("Warehouse");

        // bound, so no trigger-only slice of its own for that listener
        model.Slices.ShouldNotContain(x => x.CommandType == null &&
                                           x.ExternalSystems.Any(s => s.EndpointUri == $"tcp://localhost:{ports.Sticky}/"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_slice_stuck_to_a_named_listener_by_attribute_is_its_inbound_translation(bool started)
    {
        var ports = newPorts();
        var model = await describe(ports, started);

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(CarrierScanned));
        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.Pattern.ShouldBe(SlicePattern.Translation);

        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Carrier");
        system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        system.EndpointUri.ShouldBe($"tcp://localhost:{ports.Named}/");

        slice.ExternalSystemFor(slice.CommandType!).ShouldBe("Carrier");
        slice.TriggerOrigin.ShouldBeOfType<PublisherOrigin>().Label.ShouldBe("Carrier → carrier-feed");

        model.Slices.ShouldNotContain(x => x.Name == "carrier-feed");
    }

    [Fact]
    public async Task a_sticky_handler_attribute_binds_to_the_named_listener_not_a_local_queue_of_that_name()
    {
        // GH-6622: the documented [StickyHandler] rule is "find an existing endpoint with that name first". The
        // handler graph is built before any endpoint compiles, so a delayed .Named() was never found there
        var ports = newPorts();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, ports))
            .StartAsync(TestContext.Current.CancellationToken);

        var chain = host.GetRuntime().Options.HandlerGraph.ChainFor(typeof(CarrierScanned))!;
        chain.Endpoints.Single().Uri.ShouldBe(new Uri($"tcp://localhost:{ports.Named}/"));

        host.GetRuntime().Options.Transports.AllEndpoints().ShouldNotContain(x => x.Uri == new Uri("local://carrier-feed"));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

#region sample types for GH-6622 / GH-6623

public record ShipmentDispatched(Guid ShipmentId);

public record ShipmentRecorded(Guid ShipmentId);

public record CarrierScanned(Guid ShipmentId, string Location);

public record ShipmentLocated(Guid ShipmentId, string Location);

public record ArchiveShipment(Guid ShipmentId);

public record ShipmentArchived(Guid ShipmentId);

public static class ShipmentDispatchedHandler
{
    public static ShipmentRecorded Handle(ShipmentDispatched message) => new(message.ShipmentId);
}

[StickyHandler("carrier-feed")]
public static class CarrierScannedHandler
{
    public static ShipmentLocated Handle(CarrierScanned message) => new(message.ShipmentId, message.Location);
}

public static class ArchiveShipmentHandler
{
    public static ShipmentArchived Handle(ArchiveShipment command) => new(command.ShipmentId);
}

#endregion
