using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;

namespace Wolverine.AmazonSqs.Tests.RawJson;

// GH-6624: ReceiveRawJsonMessage only set the envelope mapper and never Endpoint.MessageType, started or not, so the
// Event Model could not bind the inbound message to its handler or translation -- unlike Kafka's and NATS's
// ReceiveRawJson, which go through DefaultIncomingMessage. None of these need LocalStack: nothing is started.
public class receive_raw_json_message_type_6624
{
    [Fact]
    public void the_message_type_is_on_the_queue_before_the_endpoint_compiles()
    {
        // describe-event-model, write-specs and scaffold never start the host, so the endpoint never compiles
        var queue = new AmazonSqsTransport().Queues["inventory-6624"];

        new AmazonSqsListenerConfiguration(queue)
            .ReceiveRawJsonMessage(typeof(MyNativeJsonMessage))
            .ExternalSystem("Inventory system");

        queue.MessageType.ShouldBe(typeof(MyNativeJsonMessage));
        queue.ExternalSystemName.ShouldBe("Inventory system");
    }

    [Fact]
    public void the_message_type_and_the_raw_json_mapper_once_the_endpoint_compiles()
    {
        var queue = new AmazonSqsTransport().Queues["inventory-6624"];

        var configuration = new AmazonSqsListenerConfiguration(queue).ReceiveRawJsonMessage(typeof(MyNativeJsonMessage));
        ((IDelayedEndpointConfiguration)configuration).Apply();

        queue.MessageType.ShouldBe(typeof(MyNativeJsonMessage));
        queue.Mapper.ShouldBeOfType<RawJsonSqsEnvelopeMapper>();
    }

    [Fact]
    public async Task an_inbound_raw_json_queue_makes_an_external_translation_on_an_unstarted_host()
    {
        // The host the way describe-event-model, write-specs and scaffold build it: built, the code file collections
        // resolved under the codegen flag, never started
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "Sqs6624";
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MyNativeJsonMessageHandler));

                    opts.UseAmazonSqsTransportLocally();

                    opts.ListenToSqsQueue("inventory-6624")
                        .ReceiveRawJsonMessage(typeof(MyNativeJsonMessage))
                        .ExternalSystem("Inventory system");
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var model = WolverineEventModelSource.Describe(host.Services.GetRequiredService<WolverineOptions>());

            var slice = model.Slices.Single(x => x.CommandType?.Name == nameof(MyNativeJsonMessage));
            slice.TriggerKind.ShouldBe(TriggerKind.External);
            slice.Pattern.ShouldBe(SlicePattern.Translation);

            var system = slice.ExternalSystems.ShouldHaveSingleItem();
            system.Name.ShouldBe("Inventory system");
            system.Direction.ShouldBe(ExternalSystemDirection.Inbound);

            slice.ExternalSystemFor(slice.CommandType!).ShouldBe("Inventory system");

            // bound to its slice, so no trigger-only slice of its own for the queue
            model.Slices.ShouldNotContain(x => x.CommandType == null && x.ExternalSystems.Any(s => s.Name == "Inventory system"));
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }
}
