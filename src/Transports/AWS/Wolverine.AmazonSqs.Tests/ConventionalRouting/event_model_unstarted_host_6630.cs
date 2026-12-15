using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration.EventModeling;

namespace Wolverine.AmazonSqs.Tests.ConventionalRouting.UnstartedHost6630;

// GH-6630. describe-event-model, write-specs and scaffold build the host and never start it, and conventional routing
// only created its listeners when the host started. The discovery now runs on the unstarted host too, without
// connecting: LocalStack is pointed at a port nothing listens on, so these pass with LocalStack stopped.
public class event_model_unstarted_host_6630
{
    private static async Task<T> withUnstartedHost<T>(Func<IHost, Task<T>> action)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "Sqs6630";
                    opts.Discovery.DisableConventionalDiscovery()
                        .IncludeType(typeof(SqsInvoiceIssuedHandler))
                        .IncludeType(typeof(SqsPaymentCapturedLedgerHandler))
                        .IncludeType(typeof(SqsPaymentCapturedReceiptHandler));

                    // Nothing listens on port 1: any attempt to connect fails
                    opts.UseAmazonSqsTransportLocally(1)
                        .UseConventionalRouting(x =>
                        {
                            x.IncludeTypes(t => t == typeof(SqsInvoiceIssued) || t == typeof(SqsPaymentCaptured));
                            x.ConfigureListeners((listener, _) => listener.ExternalSystem("Billing"));
                        })
                        .AutoProvision();
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await action(host);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    [Fact]
    public async Task the_conventional_listeners_are_in_the_unstarted_event_model_without_a_connection()
    {
        await withUnstartedHost(async host =>
        {
            var model = await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
            var options = host.Services.GetRequiredService<WolverineOptions>();

            // Each handler type of SqsPaymentCaptured listens on a queue of its own (GH-4524), bound to its chain, and
            // its slice is that queue's inbound translation
            foreach (var handler in new[] { typeof(SqsPaymentCapturedLedgerHandler), typeof(SqsPaymentCapturedReceiptHandler) })
            {
                var chain = options.HandlerGraph.ChainFor(typeof(SqsPaymentCaptured), handler)!;
                var queue = chain.Endpoints.OfType<AmazonSqsQueue>().ShouldHaveSingleItem();
                queue.IsListener.ShouldBeTrue();
                queue.ExternalSystemName.ShouldBe("Billing");

                var slice = model.Slices.Single(x =>
                    x.CommandType?.Name == nameof(SqsPaymentCaptured) &&
                    x.ExternalSystems.Any(s => s.EndpointUri == queue.Uri.ToString()));
                slice.TriggerKind.ShouldBe(TriggerKind.External);
                slice.Pattern.ShouldBe(SlicePattern.Translation);
                slice.ExternalSystems.ShouldHaveSingleItem().Direction.ShouldBe(ExternalSystemDirection.Inbound);
            }

            // SqsInvoiceIssued keeps the message type's own queue
            options.Transports.AllEndpoints().OfType<AmazonSqsQueue>()
                .ShouldContain(x => x.IsListener && x.ExternalSystemName == "Billing" &&
                                    x.QueueName.Contains(nameof(SqsInvoiceIssued), StringComparison.OrdinalIgnoreCase));

            // GH-6637: and that queue is the inbound translation of SqsInvoiceIssued's own slice, not a slice of its own
            var invoiceQueue = options.Transports.AllEndpoints().OfType<AmazonSqsQueue>()
                .Single(x => x.IsListener && x.QueueName.Contains(nameof(SqsInvoiceIssued), StringComparison.OrdinalIgnoreCase));
            invoiceQueue.MessageType.ShouldBeNull();
            model.Slices.ShouldNotContain(x => x.Name == invoiceQueue.EndpointName);
            var invoicing = model.Slices.Single(x => x.CommandType?.Name == nameof(SqsInvoiceIssued));
            invoicing.TriggerKind.ShouldBe(TriggerKind.External);
            invoicing.Pattern.ShouldBe(SlicePattern.Translation);
            invoicing.ExternalSystems.ShouldContain(x => x.Name == "Billing" &&
                                                        x.Direction == ExternalSystemDirection.Inbound &&
                                                        x.EndpointUri == invoiceQueue.Uri.ToString());

            // and no client was ever built
            options.AmazonSqsTransport().Client.ShouldBeNull();

            return true;
        });
    }
}

public record SqsInvoiceIssued(Guid InvoiceId);

public record SqsPaymentCaptured(Guid PaymentId);

public record SqsLedgerUpdated(Guid PaymentId);

public record SqsReceiptSent(Guid PaymentId);

public class SqsInvoiceIssuedHandler
{
    public static SqsPaymentCaptured Handle(SqsInvoiceIssued message) => new(message.InvoiceId);
}

public class SqsPaymentCapturedLedgerHandler
{
    public static SqsLedgerUpdated Handle(SqsPaymentCaptured message) => new(message.PaymentId);
}

public class SqsPaymentCapturedReceiptHandler
{
    public static SqsReceiptSent Handle(SqsPaymentCaptured message) => new(message.PaymentId);
}
