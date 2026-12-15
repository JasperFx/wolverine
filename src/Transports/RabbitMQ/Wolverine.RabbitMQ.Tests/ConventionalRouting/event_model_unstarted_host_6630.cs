using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.ConventionalRouting.UnstartedHost6630;

// GH-6630. describe-event-model, write-specs and scaffold build the host and never start it, and conventional routing
// only created its listeners (and its sender subscriptions) when the host started, so on that path the Event Model had
// no inbound edge, external system or binding for the messages that arrive through them. The discovery now runs on the
// unstarted host too, without connecting to the broker.
//
// The tests on the unstarted host point at a port nothing listens on, so they pass with RabbitMQ stopped -- and would
// fail if the discovery tried to connect. Only the comparison with a started host needs the broker.
public class event_model_unstarted_host_6630
{
    private const string ServiceName = "Rabbit6630";

    // Nothing listens here: any attempt to connect fails
    private const int UnreachablePort = 1;

    private static void configure(WolverineOptions opts, int? port)
    {
        opts.ServiceName = ServiceName;
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(InvoiceIssuedHandler))
            .IncludeType(typeof(PaymentCapturedLedgerHandler))
            .IncludeType(typeof(PaymentCapturedReceiptHandler));

        var rabbit = port.HasValue ? opts.UseRabbitMq(f => f.Port = port.Value) : opts.UseRabbitMq();
        rabbit
            .UseConventionalRouting(x =>
            {
                x.IncludeTypes(t => t == typeof(InvoiceIssued) || t == typeof(PaymentCaptured));
                x.ConfigureListeners((listener, _) => listener.ExternalSystem("Billing"));
                x.ConfigureSending((sender, _) => sender.ExternalSystem("Billing outbox"));
            })
            .AutoProvision();
    }

    /// <summary>
    ///     The host the way <c>describe-event-model</c>, <c>write-specs</c> and <c>scaffold</c> build it: built,
    ///     the code file collections resolved under the codegen flag, never started.
    /// </summary>
    private static async Task<T> withUnstartedHost<T>(Func<IHost, Task<T>> action)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts => configure(opts, UnreachablePort))
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await action(host);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static Task<EventModelDescriptor> describeUnstarted()
        => withUnstartedHost(host =>
        {
            var model = WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
            return model;
        });

    private static string queueUri(string name) => $"rabbitmq://queue/{name}";

    private static string queueFor<T>() => typeof(T).ToMessageTypeName();

    private static string queueForHandler<T>() => typeof(T).FullNameInCode();

    [Fact]
    public async Task the_conventional_listeners_exist_on_the_unstarted_host_without_a_broker_connection()
    {
        await withUnstartedHost(async host =>
        {
            // The commands' path: the model first, which runs the discovery
            await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);

            var options = host.Services.GetRequiredService<WolverineOptions>();
            var transport = options.RabbitMqTransport();

            var invoices = transport.Queues[queueFor<InvoiceIssued>()];
            invoices.IsListener.ShouldBeTrue();
            invoices.ExternalSystemName.ShouldBe("Billing");

            // one listener per handler type when a message has several (GH-5136), each bound to its chain
            var ledger = transport.Queues[queueForHandler<PaymentCapturedLedgerHandler>()];
            ledger.IsListener.ShouldBeTrue();
            ledger.ExternalSystemName.ShouldBe("Billing");

            var chain = options.HandlerGraph.ChainFor(typeof(PaymentCaptured), typeof(PaymentCapturedLedgerHandler))!;
            chain.Endpoints.ShouldContain(ledger);

            // and the sender subscription the start preregisters for every handled message type
            var payments = transport.Exchanges[queueFor<PaymentCaptured>()];
            payments.Subscriptions.ShouldNotBeEmpty();
            payments.ExternalSystemName.ShouldBe("Billing outbox");

            // Nothing was connected or initialized: the broker is unreachable anyway
            transport.TryGetListeningConnection().ShouldBeNull();
            transport.TryGetSendingConnection().ShouldBeNull();

            return true;
        });
    }

    [Fact]
    public async Task the_unstarted_event_model_has_the_conventional_listener_external_systems()
    {
        var model = await describeUnstarted();

        assertConventionalListeners(model);
    }

    [Fact]
    public async Task the_discovery_is_idempotent()
    {
        await withUnstartedHost(async host =>
        {
            await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
            await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);

            // and the discovery the start runs on the same runtime, should the host be started after all
            var runtime = (WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>();
            var conventions = runtime.Options.RoutingConventions;
            var handled = runtime.Options.HandlerGraph.Chains.Select(x => x.MessageType).Distinct().ToList();
            foreach (var convention in conventions) convention.DiscoverListeners(runtime, handled);

            var transport = runtime.Options.RabbitMqTransport();
            var ledger = transport.Queues[queueForHandler<PaymentCapturedLedgerHandler>()];
            ledger.StickyHandlers.Count(x => x == typeof(PaymentCapturedLedgerHandler)).ShouldBe(1);
            transport.Queues[queueFor<InvoiceIssued>()].Bindings().Count().ShouldBe(1);

            var chain = runtime.Options.HandlerGraph.ChainFor(typeof(PaymentCaptured), typeof(PaymentCapturedLedgerHandler))!;
            chain.Endpoints.Count(x => x == ledger).ShouldBe(1);

            transport.Exchanges[queueFor<PaymentCaptured>()].Subscriptions.Count.ShouldBe(1);

            return true;
        });
    }

    private static void assertConventionalListeners(EventModelDescriptor model)
    {
        // Each handler type of PaymentCaptured is bound to its own conventional listener, so its slice is that
        // listener's inbound translation
        foreach (var handler in new[] { typeof(PaymentCapturedLedgerHandler), typeof(PaymentCapturedReceiptHandler) })
        {
            var uri = queueUri(handler.FullNameInCode());
            var slice = model.Slices.Single(x =>
                x.CommandType?.Name == nameof(PaymentCaptured) && x.ExternalSystems.Any(s => s.EndpointUri == uri));

            slice.TriggerKind.ShouldBe(TriggerKind.External);
            slice.Pattern.ShouldBe(SlicePattern.Translation);

            var system = slice.ExternalSystems.ShouldHaveSingleItem();
            system.Name.ShouldBe("Billing");
            system.Direction.ShouldBe(ExternalSystemDirection.Inbound);
        }

        // InvoiceIssued's conventional listener is there too, with its external system, as the inbound edge of
        // InvoiceIssued's own slice rather than a slice named for the queue (GH-6637)
        var invoicing = model.Slices.Single(x => x.CommandType?.Name == nameof(InvoiceIssued));
        invoicing.ExternalSystems.ShouldContain(x => x.Name == "Billing" && x.Direction == ExternalSystemDirection.Inbound &&
                                                    x.EndpointUri == queueUri(queueFor<InvoiceIssued>()));
        invoicing.TriggerKind.ShouldBe(TriggerKind.External);
        model.Slices.ShouldNotContain(x => x.Name == queueFor<InvoiceIssued>());

        // and the outbound edge to the conventional sender, from the slice that publishes PaymentCaptured
        invoicing.ExternalSystems.ShouldContain(x =>
            x.Name == "Billing outbox" && x.Direction == ExternalSystemDirection.Outbound &&
            x.EndpointUri == $"rabbitmq://exchange/{queueFor<PaymentCaptured>()}");
    }

    [Fact]
    public async Task the_unstarted_event_model_matches_a_started_host()
    {
        // Needs the broker, unlike the tests above
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => configure(opts, null))
            .StartAsync(TestContext.Current.CancellationToken);

        var started = await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);

        assertConventionalListeners(started);

        var unstarted = await describeUnstarted();

        static string[] externalSystems(EventModelDescriptor model) => model.Slices
            .SelectMany(slice => slice.ExternalSystems.Select(x => $"{slice.Name}|{x.Name}|{x.Direction}|{x.EndpointUri}"))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        externalSystems(unstarted).ShouldBe(externalSystems(started));
        unstarted.Slices.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(started.Slices.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal));
    }
}

#region sample types for GH-6630

public record InvoiceIssued(Guid InvoiceId);

public record PaymentCaptured(Guid PaymentId);

public record LedgerUpdated(Guid PaymentId);

public record ReceiptSent(Guid PaymentId);

public class InvoiceIssuedHandler
{
    public static PaymentCaptured Handle(InvoiceIssued message) => new(message.InvoiceId);
}

public class PaymentCapturedLedgerHandler
{
    public static LedgerUpdated Handle(PaymentCaptured message) => new(message.PaymentId);
}

public class PaymentCapturedReceiptHandler
{
    public static ReceiptSent Handle(PaymentCaptured message) => new(message.PaymentId);
}

#endregion
