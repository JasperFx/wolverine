using System.Text.Json.Nodes;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;
using Listener6703 = CoreTests.Acceptance.Scaffold6703.event_model_scaffold_translation_listener_6703;

namespace CoreTests.Acceptance.Scaffold6703;

// GH-6706, the EM Spec half of GH-6703. The export marked a slice Done as soon as any of its roles sat on the derived
// rung, so a declared translation with only a ReceiveRawJson listener and .ExternalSystem(...) behind it, and no handler,
// went to the board as Done. Done means what the scaffold counts as code behind a slice: a handler, an endpoint or a
// projection.
public class event_model_emspec_status_6706
{
    private static string statusOf(EventModelDescriptor model, string slice)
        => JsonNode.Parse(EventModelEmSpec.Render(model))!["slices"]!.AsArray()
            .Single(x => x!["title"]!.GetValue<string>() == slice)!["status"]!.GetValue<string>();

    [Fact]
    public async Task a_translation_with_only_its_listener_wired_is_not_done()
    {
        var model = await Listener6703.modelOf(listener: true, handler: false);
        var slice = model.Slices.Single(x => x.Name == Listener6703.Translation);

        // The listener's derived claims are there, on the edge roles only
        slice.ProvenanceFor(EventModelRole.CommandType).ShouldBe(EventModelProvenance.Derived);
        SliceScaffolder.IsImplemented(slice).ShouldBeFalse();

        statusOf(model, Listener6703.Translation).ShouldBe("Planned");
    }

    [Fact]
    public async Task a_translation_with_its_handler_written_is_done()
    {
        var model = await Listener6703.modelOf(listener: true, handler: true);

        SliceScaffolder.IsImplemented(model.Slices.Single(x => x.Name == Listener6703.Translation)).ShouldBeTrue();
        statusOf(model, Listener6703.Translation).ShouldBe("Done");
    }

    [Fact]
    public async Task a_translation_with_its_handler_and_no_listener_is_done()
    {
        var model = await Listener6703.modelOf(listener: false, handler: true);

        statusOf(model, Listener6703.Translation).ShouldBe("Done");
    }

    [Fact]
    public void endpoint_roles_from_a_higher_rung_do_not_make_a_declared_slice_done()
    {
        var declared = new EventModelBuilder();
        declared.Translation(Listener6703.Translation).Command<WeekElapsed6703>().TriggeredBy(TriggerKind.External)
            .ExternalSystem("Weekly clock", ExternalSystemDirection.Inbound).Against("BookingWindow").Emits("BookingWindowExtended");

        var listener = EventModelSliceDescriptor.Named(Listener6703.Translation) with
        {
            CommandType = TypeDescriptor.For(typeof(WeekElapsed6703)),
            Pattern = SlicePattern.Translation,
            TriggerKind = TriggerKind.External,
            ExternalSystems = [new ExternalSystemDescriptor("Weekly clock", ExternalSystemDirection.Inbound, "tcp://localhost:5000/")]
        };

        EventModelDescriptor merge(EventModelSliceDescriptor derived, EventModelProvenance rung) => EventModelDescriptor.Merge(
            Listener6703.ModelName,
            [
                declared.Build(Listener6703.ModelName).WithProvenance(EventModelProvenance.Declared),
                new EventModelDescriptor(Listener6703.ModelName, [derived]).WithProvenance(rung)
            ]);

        // The listener alone, derived or observed: still planned
        statusOf(merge(listener, EventModelProvenance.Derived), Listener6703.Translation).ShouldBe("Planned");
        statusOf(merge(listener, EventModelProvenance.Observed), Listener6703.Translation).ShouldBe("Planned");

        // A handler on either rung is code behind it
        var handled = listener with { HandlerType = TypeDescriptor.For(typeof(WeeklyClock6703)) };
        statusOf(merge(handled, EventModelProvenance.Derived), Listener6703.Translation).ShouldBe("Done");
        statusOf(merge(handled, EventModelProvenance.Observed), Listener6703.Translation).ShouldBe("Done");
    }
}
