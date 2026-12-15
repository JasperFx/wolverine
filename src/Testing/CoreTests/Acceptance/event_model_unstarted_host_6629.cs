using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.UnstartedHost6629;

// GH-6629, a follow-up to GH-6603 / GH-6622 (event_model_unstarted_host_6622_6623). describe-event-model, write-specs
// and scaffold build the host and never start it, so delayed endpoint configuration never runs on that path.
// ListenWithStrictOrdering(endpointName) -- and its siblings ExclusiveNodeWithParallelism(), ExclusiveNodeWithSessionOrdering()
// and ListenOnlyAtLeader() -- set the endpoint's name and IsListener only as delayed configuration, so on that path the
// listener had no name. Its trigger-only slice was named after the Uri, and [StickyHandler("name")], which the handler
// graph resolves before any endpoint compiles, made a local queue of that name instead of binding to the listener.
public class event_model_unstarted_host_6629
{
    private const string ServiceName = "Unstarted6629";

    private sealed record Ports(int Strict, int Parallel, int Sessions);

    private static Ports newPorts() => new(PortFinder.GetAvailablePort(), PortFinder.GetAvailablePort(),
        PortFinder.GetAvailablePort());

    private static void configure(WolverineOptions opts, Ports ports)
    {
        opts.ServiceName = ServiceName;
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(LedgerPostedHandler));

        // Bound to LedgerPosted's slice only through [StickyHandler("ledger-feed")], which finds the listener by name
        opts.ListenAtPort(ports.Strict).ExternalSystem("Ledger").ListenWithStrictOrdering("ledger-feed");

        // Bound to no slice, so each renders as a trigger-only slice named after the listener
        // (both live on the concrete ListenerConfiguration, not on IListenerConfiguration)
        ((ListenerConfiguration)opts.ListenAtPort(ports.Parallel)).ExclusiveNodeWithParallelism(4, "payments-feed")
            .ExternalSystem("Payments");
        ((ListenerConfiguration)opts.ListenAtPort(ports.Sessions)).ExclusiveNodeWithSessionOrdering(2, "orders-feed")
            .ExternalSystem("Orders");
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

    private static async Task<EventModelDescriptor> describe(Ports ports, bool started)
    {
        if (!started)
        {
            return await withUnstartedHost(ports,
                async host => await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken));
        }

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, ports))
            .StartAsync(TestContext.Current.CancellationToken);

        var model = WolverineEventModelSource.Describe(host.GetRuntime());
        await host.StopAsync(TestContext.Current.CancellationToken);
        return model;
    }

    [Fact]
    public void the_name_and_the_listener_are_on_the_endpoint_before_it_compiles()
    {
        // ListenAtPort() makes the endpoint a listener itself, so start from one that is not
        var endpoint = new TcpEndpoint(PortFinder.GetAvailablePort());
        endpoint.IsListener.ShouldBeFalse();

        var configuration = new ListenerConfiguration(endpoint).ListenWithStrictOrdering("strict-6629");

        endpoint.IsListener.ShouldBeTrue();
        endpoint.EndpointName.ShouldBe("strict-6629");

        // How the listener runs is still delayed configuration
        endpoint.ListenerScope.ShouldBe(ListenerScope.CompetingConsumers);

        ((IDelayedEndpointConfiguration)configuration).Apply();

        endpoint.IsListener.ShouldBeTrue();
        endpoint.EndpointName.ShouldBe("strict-6629");
        endpoint.ListenerScope.ShouldBe(ListenerScope.Exclusive);
        endpoint.MaxDegreeOfParallelism.ShouldBe(1);
        endpoint.ListenerCount.ShouldBe(1);
    }

    [Fact]
    public void the_sibling_exclusive_options_name_the_listener_immediately_too()
    {
        var parallel = new TcpEndpoint(PortFinder.GetAvailablePort());
        new ListenerConfiguration(parallel).ExclusiveNodeWithParallelism(3, "parallel-6629");
        parallel.IsListener.ShouldBeTrue();
        parallel.EndpointName.ShouldBe("parallel-6629");

        var sessions = new TcpEndpoint(PortFinder.GetAvailablePort());
        new ListenerConfiguration(sessions).ExclusiveNodeWithSessionOrdering(2, "sessions-6629");
        sessions.IsListener.ShouldBeTrue();
        sessions.EndpointName.ShouldBe("sessions-6629");

        var leader = new TcpEndpoint(PortFinder.GetAvailablePort());
        var leaderConfiguration = new ListenerConfiguration(leader).ListenOnlyAtLeader();
        leader.IsListener.ShouldBeTrue();
        leader.ListenerScope.ShouldBe(ListenerScope.CompetingConsumers);

        ((IDelayedEndpointConfiguration)leaderConfiguration).Apply();
        leader.ListenerScope.ShouldBe(ListenerScope.PinnedToLeader);
    }

    [Fact]
    public async Task the_endpoint_names_are_on_the_endpoints_before_the_host_starts()
    {
        var ports = newPorts();

        await withUnstartedHost(ports, host =>
        {
            var endpoints = host.Services.GetRequiredService<WolverineOptions>().Transports.AllEndpoints().ToArray();

            endpoints.Single(x => x.Uri.Port == ports.Strict).EndpointName.ShouldBe("ledger-feed");
            endpoints.Single(x => x.Uri.Port == ports.Parallel).EndpointName.ShouldBe("payments-feed");
            endpoints.Single(x => x.Uri.Port == ports.Sessions).EndpointName.ShouldBe("orders-feed");
            return Task.FromResult(true);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_unbound_exclusive_listener_renders_as_a_slice_named_after_the_listener(bool started)
    {
        var ports = newPorts();
        var model = await describe(ports, started);

        var slice = model.Slices.Single(x => x.Name == "payments-feed");
        slice.Pattern.ShouldBe(SlicePattern.Translation);
        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.TriggerOrigin.ShouldBeOfType<PublisherOrigin>().Label.ShouldBe("Payments → payments-feed");
        slice.ExternalSystems.ShouldHaveSingleItem().Name.ShouldBe("Payments");

        model.Slices.ShouldContain(x => x.Name == "orders-feed");

        model.Slices.ShouldNotContain(x => x.Name == $"tcp://localhost:{ports.Parallel}/");
        model.Slices.ShouldNotContain(x => x.Name == $"tcp://localhost:{ports.Sessions}/");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_slice_stuck_to_a_strictly_ordered_listener_by_name_is_its_inbound_translation(bool started)
    {
        var ports = newPorts();
        var model = await describe(ports, started);

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(LedgerPosted));
        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.Pattern.ShouldBe(SlicePattern.Translation);

        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Ledger");
        system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        system.EndpointUri.ShouldBe($"tcp://localhost:{ports.Strict}/");

        slice.TriggerOrigin.ShouldBeOfType<PublisherOrigin>().Label.ShouldBe("Ledger → ledger-feed");

        // bound, so no trigger-only slice of its own for that listener
        model.Slices.ShouldNotContain(x => x.Name == "ledger-feed");
    }

    [Fact]
    public async Task a_sticky_handler_attribute_binds_to_the_strictly_ordered_listener_not_a_local_queue_of_that_name()
    {
        var ports = newPorts();

        await withUnstartedHost(ports, host =>
        {
            var options = host.Services.GetRequiredService<WolverineOptions>();
            var chain = options.HandlerGraph.ChainFor(typeof(LedgerPosted))!;
            chain.Endpoints.Single().Uri.ShouldBe(new Uri($"tcp://localhost:{ports.Strict}/"));

            options.Transports.AllEndpoints().ShouldNotContain(x => x.Uri == new Uri("local://ledger-feed"));
            return Task.FromResult(true);
        });
    }

    [Fact]
    public async Task a_custom_routing_convention_is_not_run_on_an_unstarted_host()
    {
        // GH-6630: only the built-in broker conventions are known to discover listeners without the broker, so a
        // custom IMessageRoutingConvention is left alone on the describe path, and the runtime is not even built
        var convention = new RecordingConvention();

        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LedgerPostedHandler));
                    opts.RouteWith(convention);
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);

            convention.ListenerDiscoveries.ShouldBe(0);
            convention.SenderPreregistrations.ShouldBe(0);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private class RecordingConvention : IMessageRoutingConvention
    {
        public int ListenerDiscoveries { get; private set; }
        public int SenderPreregistrations { get; private set; }

        public void DiscoverListeners(IWolverineRuntime runtime, IReadOnlyList<Type> handledMessageTypes)
            => ListenerDiscoveries++;

        public IEnumerable<Endpoint> DiscoverSenders(Type messageType, IWolverineRuntime runtime) => [];

        public void PreregisterSenders(IReadOnlyList<Type> handledMessageTypes, IWolverineRuntime runtime)
            => SenderPreregistrations++;
    }
}

#region sample types for GH-6629

public record LedgerPosted(Guid EntryId);

public record LedgerEntryRecorded(Guid EntryId);

[StickyHandler("ledger-feed")]
public static class LedgerPostedHandler
{
    public static LedgerEntryRecorded Handle(LedgerPosted message) => new(message.EntryId);
}

#endregion
