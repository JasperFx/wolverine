using Bobcat;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Configuration.EventModeling;
using Wolverine.Marten;

namespace ActorTests.Specs;

// GH-7025. The steps about how an actor shows in the Event Model (describe-event-model). Nothing starts: the step reads a
// service that is built and never started, as the command does
public abstract partial class ActorSpec
{
    private EventModelDescriptor? _eventModel;

    // ---- act -------------------------------------------------------------------------------

    [When("the Event Model of a service with the {actorType} actor is described")]
    public async Task WhenTheEventModelIsDescribed(Type actorType)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.ServiceName = "ActorEventModel";
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(actorType);
                    opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "actor_specs_event_model";
                        m.DisableNpgsqlLogging = true;
                    }).IntegrateWithWolverine();
                    opts.UseActors(_ => { });
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();
            _eventModel = await WolverineEventModelExport.AssembleAsync(host.Services);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    // ---- assert ----------------------------------------------------------------------------

    private EventModelSliceDescriptor? describedSlice(Type commandType)
    {
        SpecAssert.Fact(_eventModel != null, "the Event Model was described");
        var slice = _eventModel?.Slices.FirstOrDefault(x => x.CommandType?.Name == commandType.Name);
        SpecAssert.Fact(slice != null, $"the Event Model has a slice for {commandType.Name}");
        return slice;
    }

    [Then("the {commandType} slice emits {eventTypes}")]
    public void ThenTheSliceEmits(Type commandType, params Type[] eventTypes)
    {
        if (describedSlice(commandType) is not { } slice) return;

        SpecAssert.Check("emits", string.Join(", ", slice.EmittedEvents.Select(x => x.Name).OrderBy(x => x)),
            string.Join(", ", eventTypes.Select(x => x.Name).OrderBy(x => x)));
    }

    [Then("the {commandType} slice publishes nothing, and asks nothing about delivery")]
    public void ThenTheSlicePublishesNothing(Type commandType)
    {
        if (describedSlice(commandType) is not { } slice) return;

        SpecAssert.Check("publishes", string.Join(", ", slice.PublishedMessages.Select(x => x.Name)), "");
        var delivery = slice.Hotspots.Where(x => x.Text.Contains("delivery guarantee", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Text).ToList();
        SpecAssert.Fact(delivery.Count == 0, $"the slice asks nothing about delivery. It asked: {string.Join(" | ", delivery)}");
    }
}
