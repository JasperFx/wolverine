using JasperFx.CodeGeneration;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.Scaffold6703;

// GH-6703, from the Wolverine 7.2 HotelManagement rehearsal (take 2). A declared translation whose command a
// ReceiveRawJson<T>() listener reads: the listener's derived translation slice folds into the declared one, and its claims
// on the trigger, the pattern, the command and the external system used to count as code behind the slice, so with the
// listener wired and no handler written the scaffold reported one declared slice fewer and wrote nothing for it. Only a
// handler, an endpoint or a projection is code behind a slice.
public class event_model_scaffold_translation_listener_6703
{
    internal const string ModelName = "Hotel6703";
    internal const string Translation = "ExtendBookingWindow";

    private static void configure(WolverineOptions opts, bool listener, bool handler)
    {
        opts.ServiceName = ModelName;
        var discovery = opts.Discovery.DisableConventionalDiscovery();
        if (handler) discovery.IncludeType(typeof(WeeklyClock6703));

        // DefaultIncomingMessage<T> is what ReceiveRawJson<T> calls on the Kafka and NATS listeners
        if (listener)
        {
            ((ListenerConfiguration)opts.ListenAtPort(PortFinder.GetAvailablePort()))
                .DefaultIncomingMessage<WeekElapsed6703>()
                .ExternalSystem("Weekly clock");
        }

        // The aggregate and the event by name, so the skeleton plan is whole new files under --output
        opts.Services.AddEventModel(ModelName, m =>
            m.Translation(Translation).InChapter("Availability").Command<WeekElapsed6703>()
                .TriggeredBy("The weekly clock ticks", TriggerKind.External)
                .ExternalSystem("Weekly clock", ExternalSystemDirection.Inbound)
                .Against("BookingWindow").Emits("BookingWindowExtended"));
    }

    internal static async Task<EventModelDescriptor> modelOf(bool listener, bool handler)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder().UseWolverine(opts => configure(opts, listener, handler)).Build();
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return (await WolverineEventModelExport.AssembleSetAsync(host.Services)).Find(ModelName).ShouldNotBeNull();
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static async Task<string> scaffoldDryRun(bool listener, bool handler)
    {
        var input = new ScaffoldInput
        {
            HostBuilder = Host.CreateDefaultBuilder().UseWolverine(opts => configure(opts, listener, handler)),
            OutputFlag = Path.Combine(Path.GetTempPath(), "wolverine-scaffold-6703-" + Guid.NewGuid().ToString("N")),
            NamespaceFlag = "Hotel",
            NameFlag = ModelName,
            DryRunFlag = true
        };

        var original = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            (await new ScaffoldCommand().Execute(input)).ShouldBeTrue();
            return captured.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    [Fact]
    public async Task the_listener_folds_into_the_declared_translation_without_implementing_it()
    {
        var model = await modelOf(listener: true, handler: false);

        var slice = model.Slices.Single(x => x.Name == Translation);
        slice.ExternalSystems.ShouldContain(x => x.Name == "Weekly clock" && x.EndpointUri != null);
        model.Slices.Count(x => x.CommandType?.Name == nameof(WeekElapsed6703)).ShouldBe(1);

        // The derived claims are there, on the endpoint's roles only
        slice.ProvenanceFor(EventModelRole.CommandType).ShouldBe(EventModelProvenance.Derived);
        slice.ProvenanceFor(EventModelRole.HandlerType).ShouldBeNull();

        SliceScaffolder.IsDeclaredOnly(slice).ShouldBeTrue();
    }

    [Fact]
    public async Task the_handler_is_what_implements_it()
    {
        var model = await modelOf(listener: true, handler: true);

        SliceScaffolder.IsDeclaredOnly(model.Slices.Single(x => x.Name == Translation)).ShouldBeFalse();
    }

    [Fact]
    public async Task with_the_listener_wired_and_no_handler_the_scaffold_still_writes_the_handler()
    {
        var withListener = await scaffoldDryRun(listener: true, handler: false);
        var without = await scaffoldDryRun(listener: false, handler: false);

        withListener.ShouldContain($"The Event Model '{ModelName}' has 1 declared slice(s) the model sees no code behind yet");
        without.ShouldContain($"The Event Model '{ModelName}' has 1 declared slice(s) the model sees no code behind yet");
        withListener.ShouldContain($"-- {Translation}: {Translation}Handler appended to the file that declares {nameof(WeekElapsed6703)}");
    }

    [Fact]
    public async Task with_the_handler_written_there_is_nothing_to_scaffold()
    {
        var text = await scaffoldDryRun(listener: true, handler: true);

        text.ShouldContain($"Every slice of the Event Model '{ModelName}' already has code behind it; nothing to scaffold.");
    }

    [Fact]
    public void the_headline_says_what_goes_into_the_spec_project_when_every_slice_has_code_behind_it()
    {
        // --pending-specs still adds a raw-JSON contract test for a translation whose handler is written
        var model = new EventModelDescriptor(ModelName, []);
        var report = new ScaffoldPlan([new ScaffoldFile("../Hotel.Specs/Contracts/RawJsonContracts.cs", "")], []);

        ScaffoldCommand.Headline(model, report, "/app", dryRun: true).ShouldBe(
            $"Every slice of the Event Model '{ModelName}' already has code behind it; the scaffold has 1 file(s) to add to the spec project. " +
            "Output: /app (dry run, nothing written)");
    }

    [Fact]
    public void endpoint_roles_from_a_higher_rung_do_not_implement_a_declared_slice()
    {
        var declared = new EventModelBuilder();
        declared.Translation(Translation).Command<WeekElapsed6703>().TriggeredBy(TriggerKind.External)
            .ExternalSystem("Weekly clock", ExternalSystemDirection.Inbound).Against("BookingWindow").Emits("BookingWindowExtended");

        var listener = EventModelSliceDescriptor.Named(Translation) with
        {
            CommandType = TypeDescriptor.For(typeof(WeekElapsed6703)),
            Pattern = SlicePattern.Translation,
            TriggerKind = TriggerKind.External,
            ExternalSystems = [new ExternalSystemDescriptor("Weekly clock", ExternalSystemDirection.Inbound, "tcp://localhost:5000/")]
        };

        var merged = EventModelDescriptor.Merge(ModelName,
        [
            declared.Build(ModelName).WithProvenance(EventModelProvenance.Declared),
            new EventModelDescriptor(ModelName, [listener]).WithProvenance(EventModelProvenance.Derived)
        ]).Slices.Single();

        SliceScaffolder.IsDeclaredOnly(merged).ShouldBeTrue();

        // and a handler on the same rung does
        var handled = EventModelDescriptor.Merge(ModelName,
        [
            declared.Build(ModelName).WithProvenance(EventModelProvenance.Declared),
            new EventModelDescriptor(ModelName, [listener with { HandlerType = TypeDescriptor.For(typeof(WeeklyClock6703)) }])
                .WithProvenance(EventModelProvenance.Derived)
        ]).Slices.Single();

        SliceScaffolder.IsDeclaredOnly(handled).ShouldBeFalse();
    }
}

public record WeekElapsed6703(Guid BookingWindowId, int Week);

public static class WeeklyClock6703
{
    public static void Handle(WeekElapsed6703 command)
    {
    }
}
