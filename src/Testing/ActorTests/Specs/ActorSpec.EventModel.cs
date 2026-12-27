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
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Marten;

namespace ActorTests.Specs;

// GH-7024 / GH-7025. The steps about how an actor shows in the Event Model (describe-event-model) and what the scaffold
// writes for a slice declared against one. Neither starts anything: both read a service that is built and never started,
// as the commands do
public abstract partial class ActorSpec
{
    private EventModelDescriptor? _eventModel;
    private ScaffoldPlan? _scaffoldPlan;
    private string? _scaffoldedSlice;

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

    [When("the scaffold writes the {sliceName} slice, {description}")]
    public void WhenTheSliceIsScaffolded(string sliceName, string description, Action<EventModelSliceBuilder> declare,
        params Type[] knownTypes)
    {
        var builder = new EventModelBuilder();
        declare(builder.Slice(sliceName));
        var model = builder.Build("Doors").WithProvenance(EventModelProvenance.Declared);

        _scaffoldedSlice = sliceName;
        _scaffoldPlan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Doors",
            ResolveType = descriptor => knownTypes.FirstOrDefault(x => x.Name == descriptor.Name),
            FileExists = _ => false,
            FindSourceFile = _ => null
        });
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

    private string scaffoldedCode()
        => _scaffoldPlan == null ? "" : string.Join(Environment.NewLine, _scaffoldPlan.Files.Select(x => x.Code));

    [Then("the {actorType} actor decides it in {method}")]
    public void ThenTheActorDecidesIt(Type actorType, string method)
    {
        SpecAssert.Fact(_scaffoldPlan != null, "the scaffold wrote a slice");
        if (_scaffoldPlan == null) return;

        var added = _scaffoldPlan.Notices.FirstOrDefault(x => x.Subject == _scaffoldedSlice &&
            x.Code is ScaffoldNoticeCodes.ActorHandlerAdded or ScaffoldNoticeCodes.ActorHandlerByHand);
        SpecAssert.Fact(added != null,
            $"the scaffold gives {actorType.Name} a method for the command. The notices: {string.Join(" | ", _scaffoldPlan.Notices.Select(x => x.ToString()))}");
        if (added == null) return;

        SpecAssert.Fact(added.Message.Contains(method, StringComparison.Ordinal), $"the method is {method}. The notice said: {added.Message}");
    }

    [Then("the endpoint sends {commandType} to the actor and answers 202 Accepted")]
    public void ThenTheEndpointSendsTheCommand(Type commandType)
    {
        var code = scaffoldedCode();
        SpecAssert.Fact(code.Contains($"public static (Accepted, {commandType.Name}) Post({commandType.Name} command)", StringComparison.Ordinal) &&
                        code.Contains("=> (TypedResults.Accepted((string?)null), command);", StringComparison.Ordinal),
            $"the endpoint cascades {commandType.Name} and answers 202 Accepted. It was:{Environment.NewLine}{code}");
    }

    [Then("nothing loads the actor's stream past its mailbox")]
    public void ThenNothingLoadsTheActorsStream()
    {
        SpecAssert.Fact(_scaffoldPlan != null, "the scaffold wrote a slice");
        if (_scaffoldPlan == null) return;

        var code = scaffoldedCode();
        SpecAssert.Fact(!code.Contains("[WriteModel]", StringComparison.Ordinal), $"no [WriteModel] parameter. It was:{Environment.NewLine}{code}");
        SpecAssert.Fact(_scaffoldPlan.Notices.All(x => x.Code != ScaffoldNoticeCodes.SliceOnActor),
            $"no {ScaffoldNoticeCodes.SliceOnActor} warning. The notices: {string.Join(" | ", _scaffoldPlan.Notices.Select(x => x.ToString()))}");
    }

    [Then("no handler of its own is written for {commandType}")]
    public void ThenNoHandlerIsWritten(Type commandType)
    {
        var code = scaffoldedCode();
        SpecAssert.Fact(!code.Contains($"({commandType.Name} command", StringComparison.Ordinal),
            $"nothing but the actor handles {commandType.Name}. The scaffold wrote:{Environment.NewLine}{code}");
    }
}
