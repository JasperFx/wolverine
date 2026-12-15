using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.ConventionalRouting.ConventionalListenerSlice6637;

// GH-6637. A listener conventional routing creates for a message type with one handler was not bound to that
// message's Event Model slice: the endpoint has no MessageType and the handler is not sticky. With
// ConfigureListeners(l => l.ExternalSystem("Partner")) it showed up as a separate trigger-only slice named for the
// queue instead of as the message slice's inbound translation. The convention now records which chain it created the
// listener for, for the Event Model only -- Endpoint.MessageType stays unset, so receiving is unchanged.
//
// The unstarted-host tests point at a port nothing listens on, so they pass with RabbitMQ stopped. Only the started
// host needs the broker.
public class event_model_conventional_listener_slice_6637
{
    private const int UnreachablePort = 1;

    private static void configure(WolverineOptions opts, int? port, Action<RabbitMqMessageRoutingConvention>? more = null)
    {
        opts.ServiceName = "Rabbit6637";
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(PartnerOrderPlacedHandler))
            .IncludeType(typeof(StockCountedHandler));

        var rabbit = port.HasValue ? opts.UseRabbitMq(f => f.Port = port.Value) : opts.UseRabbitMq();
        rabbit
            .UseConventionalRouting(x =>
            {
                x.IncludeTypes(t => t == typeof(PartnerOrderPlaced) || t == typeof(StockCounted));

                // Only PartnerOrderPlaced comes from the partner; StockCounted's listener is a plain one. (With
                // NamingSource.FromHandlerType the context carries the handler type.)
                x.ConfigureListeners((listener, context) =>
                {
                    if (context.MessageType == typeof(PartnerOrderPlaced) ||
                        context.MessageType == typeof(PartnerOrderPlacedHandler))
                    {
                        listener.ExternalSystem("Partner");
                    }
                });

                more?.Invoke(x);
            })
            .AutoProvision();
    }

    private static async Task<T> withUnstartedHost<T>(Func<IHost, Task<T>> action,
        Action<RabbitMqMessageRoutingConvention>? more = null)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts => configure(opts, UnreachablePort, more))
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await action(host);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static Task<EventModelDescriptor> describeUnstarted(Action<RabbitMqMessageRoutingConvention>? more = null)
        => withUnstartedHost(host => WolverineEventModelExport.AssembleAsync(host.Services,
            token: TestContext.Current.CancellationToken), more);

    private static string queueFor<T>() => typeof(T).ToMessageTypeName();

    private static string queueUri(string name) => $"rabbitmq://queue/{name}";

    private static void assertPartnerListenerIsTheInboundTranslation(EventModelDescriptor model, string queue)
    {
        // no trigger-only slice named for the queue
        model.Slices.ShouldNotContain(x => x.Name == queue);
        model.Slices.Count(x => x.CommandType?.Name == nameof(PartnerOrderPlaced)).ShouldBe(1);

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(PartnerOrderPlaced));
        slice.TriggerKind.ShouldBe(TriggerKind.External);
        slice.Pattern.ShouldBe(SlicePattern.Translation);

        var system = slice.ExternalSystems.ShouldHaveSingleItem();
        system.Name.ShouldBe("Partner");
        system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        system.EndpointUri.ShouldBe(queueUri(queue));

        // and the command arrives from the partner
        slice.ExternalSystemFor(slice.CommandType!).ShouldBe("Partner");
    }

    private static void assertPlainListenerIsAnInboundEdge(EventModelDescriptor model, string queue)
    {
        model.Slices.ShouldNotContain(x => x.Name == queue);

        var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(StockCounted));

        // no external system was declared, so this is no translation: just the listener the command arrives on
        slice.ExternalSystems.ShouldBeEmpty();
        slice.TriggerKind.ShouldBe(TriggerKind.MessageHandler);
        slice.Pattern.ShouldNotBe(SlicePattern.Translation);
        slice.ExternalSystemFor(slice.CommandType!).ShouldBe(queue);
    }

    [Fact]
    public async Task the_external_conventional_listener_is_the_message_slice_inbound_translation_on_an_unstarted_host()
    {
        var model = await describeUnstarted();
        assertPartnerListenerIsTheInboundTranslation(model, queueFor<PartnerOrderPlaced>());
    }

    [Fact]
    public async Task a_plain_conventional_listener_is_the_message_slice_inbound_edge_on_an_unstarted_host()
    {
        var model = await describeUnstarted();
        assertPlainListenerIsAnInboundEdge(model, queueFor<StockCounted>());
    }

    [Fact]
    public async Task the_conventional_listener_has_no_message_type_so_receiving_is_unchanged()
    {
        await withUnstartedHost(async host =>
        {
            await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);

            var transport = host.Services.GetRequiredService<WolverineOptions>().RabbitMqTransport();
            var queue = transport.Queues[queueFor<PartnerOrderPlaced>()];

            queue.IsListener.ShouldBeTrue();
            queue.MessageType.ShouldBeNull();
            queue.StickyHandlers.ShouldBeEmpty();
            queue.ConventionalListenerBindings.ShouldHaveSingleItem()
                .ShouldBe((typeof(PartnerOrderPlaced), typeof(PartnerOrderPlacedHandler)));

            return true;
        });
    }

    [Fact]
    public async Task one_shared_conventional_queue_is_the_inbound_edge_of_every_message_it_receives()
    {
        // Both message types listen on one queue, which is exactly why the convention cannot set Endpoint.MessageType
        const string shared = "partner-shared-6637";

        await withUnstartedHost(async host =>
        {
            var model = await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);

            var queue = host.Services.GetRequiredService<WolverineOptions>().RabbitMqTransport().Queues[shared];
            queue.MessageType.ShouldBeNull();
            queue.ConventionalListenerBindings.Count.ShouldBe(2);

            model.Slices.ShouldNotContain(x => x.Name == shared);

            // The queue declares the partner (the callback ran for PartnerOrderPlaced), so both are its translations
            foreach (var name in new[] { nameof(PartnerOrderPlaced), nameof(StockCounted) })
            {
                var slice = model.Slices.Single(x => x.CommandType?.Name == name);
                slice.TriggerKind.ShouldBe(TriggerKind.External);
                slice.ExternalSystems.ShouldHaveSingleItem().EndpointUri.ShouldBe(queueUri(shared));
            }

            return true;
        }, x => x.QueueNameForListener(_ => shared));
    }

    [Fact]
    public async Task a_conventional_listener_named_for_the_handler_type_is_bound_too()
    {
        var model = await describeUnstarted(x => x.UseNaming(NamingSource.FromHandlerType));

        assertPartnerListenerIsTheInboundTranslation(model, typeof(PartnerOrderPlacedHandler).FullNameInCode());
    }

    [Fact]
    public async Task the_started_host_binds_the_conventional_listeners_the_same_way()
    {
        // Needs the broker, unlike the tests above
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, null))
            .StartAsync(TestContext.Current.CancellationToken);

        var started = await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);

        assertPartnerListenerIsTheInboundTranslation(started, queueFor<PartnerOrderPlaced>());
        assertPlainListenerIsAnInboundEdge(started, queueFor<StockCounted>());

        var unstarted = await describeUnstarted();
        unstarted.Slices.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(started.Slices.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));
    }
}

#region sample types for GH-6637

public record PartnerOrderPlaced(Guid OrderId);

public record StockCounted(Guid ItemId, int Count);

public record PartnerOrderAccepted(Guid OrderId);

public class PartnerOrderPlacedHandler
{
    public static PartnerOrderAccepted Handle(PartnerOrderPlaced message) => new(message.OrderId);
}

public class StockCountedHandler
{
    public static void Handle(StockCounted message)
    {
    }
}

#endregion
