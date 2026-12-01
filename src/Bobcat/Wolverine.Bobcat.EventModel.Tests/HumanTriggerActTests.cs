using JasperFx.Events.EventModeling;
using Shouldly;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6085: <c>write-specs --acts board</c> and <c>scaffold</c> give a screen-triggered command one answer. The import
/// declares a command a screen precedes <c>.TriggeredBy(..., TriggerKind.Human)</c>, which <c>scaffold</c> writes as a
/// message handler the UI sends to, so its specification receives the message. Before, the specification posted to the
/// route <c>scaffold</c> writes only for <c>TriggerKind.Http</c>, so <c>critterstack model import</c>, which runs the
/// import, <c>write-specs</c> and <c>scaffold</c> back to back, produced command specifications that answered 404.
/// </summary>
public class HumanTriggerActTests
{
    private static string generate(ActStyle acts = ActStyle.Board, CodeDeclarations? declared = null)
        => K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides, acts: acts, declared: declared)
            .Specs.AllCode();

    private static CodeDeclarations declare(Action<EventModelBuilder> configure)
        => new([PendingSpecScaffolderTests.declared(configure)]);

    [Fact]
    public void the_import_declares_a_screen_triggered_command_human()
    {
        var (_, stubs) = K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides);

        stubs.DefinitionFiles.Single(x => x.Path.EndsWith("FosteringADogModel.cs")).Content
            .ShouldContain("TriggerKind.Human)");
    }

    [Fact]
    public void a_human_triggered_command_is_received_as_the_message_the_ui_sends()
    {
        var code = generate();

        code.ShouldContain("await WhenReceived(Specify<ApplyToFoster>()");
        code.ShouldContain("await WhenReceived(Specify<ApproveFosterCaregiver>().With(x => x.Id, theFosterApplication));");
        code.ShouldContain("await WhenReceived(Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication));");

        code.ShouldNotContain("await WhenPosted(");
        code.ShouldNotContain("HttpSpec(app)");
        code.ShouldNotContain("no apiEndpoint");
    }

    [Fact]
    public void the_act_says_why_it_is_a_message_and_what_the_review_changes()
    {
        var code = generate();

        code.ShouldContain("// Triggered by a person (TriggerKind.Human): scaffold writes a message handler the UI sends PlaceDogInFoster to.");
        code.ShouldContain("// Declare .TriggeredBy(TriggerKind.Http) for an HTTP endpoint, and make this act WhenPosted at its route");
    }

    [Fact]
    public void a_command_the_definition_triggers_by_http_is_posted_to_the_route_scaffold_writes()
    {
        // The review step's edit: Human to Http in the definition. write-specs reads the compiled definition
        var declared = declare(m =>
        {
            m.Slice("PlaceDogInFoster").TriggeredBy("Admin/Place Dog In Foster", TriggerKind.Http)
                .Command("PlaceDogInFoster").Against("FosterApplication");
        });

        var code = generate(declared: declared);

        code.ShouldContain("public class place_dog_in_foster(AppFixture app) : CritterCrushHttpSpec(app)");
        code.ShouldContain("// The board gives PlaceDogInFoster no apiEndpoint, so this is the route scaffold writes for it");
        code.ShouldContain(
            "await WhenPosted(Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication), \"/api/place-dog-in-foster\");");

        // The slices the definition leaves Human are still messages
        code.ShouldContain("await WhenReceived(Specify<ApproveFosterCaregiver>().With(x => x.Id, theFosterApplication));");
    }

    [Theory]
    [InlineData(TriggerKind.MessageHandler)]
    [InlineData(TriggerKind.JobScheduler)]
    [InlineData(TriggerKind.Human)]
    public void every_trigger_scaffold_writes_as_a_handler_is_received(TriggerKind trigger)
    {
        var declared = declare(m => m.Slice("PlaceDogInFoster").TriggeredBy(trigger).Command("PlaceDogInFoster"));

        generate(declared: declared).ShouldContain("await WhenReceived(Specify<PlaceDogInFoster>()");
    }

    [Fact]
    public void the_definitions_trigger_is_found_by_the_command_when_the_slice_is_named_otherwise()
    {
        var declared = declare(m => m.Slice("Placing a dog").TriggeredBy(TriggerKind.Http).Command("PlaceDogInFoster"));

        generate(declared: declared).ShouldContain("\"/api/place-dog-in-foster\");");
    }

    [Fact]
    public void acts_http_and_acts_message_still_override_the_trigger()
    {
        generate(ActStyle.Http).ShouldContain(
            "await WhenPosted(Specify<ApproveFosterCaregiver>().With(x => x.Id, theFosterApplication), \"/api/approve-foster-caregiver\");");

        var http = declare(m => m.Slice("PlaceDogInFoster").TriggeredBy(TriggerKind.Http).Command("PlaceDogInFoster"));
        generate(ActStyle.Message, http).ShouldNotContain("await WhenPosted(");
    }

    [Fact]
    public void the_scaffold_and_write_specs_share_one_rule()
    {
        // Only Http is an endpoint; Human is the UI sending a message (GH-4884)
        Enum.GetValues<TriggerKind>().Where(x => Wolverine.Configuration.EventModeling.Scaffolding.SliceScaffolder.ScaffoldsHttpEndpoint(x))
            .ShouldBe([TriggerKind.Http]);
        Wolverine.Configuration.EventModeling.Scaffolding.SliceScaffolder.ScaffoldsHttpEndpoint(null).ShouldBeFalse();
        Wolverine.Configuration.EventModeling.Scaffolding.SliceScaffolder.ScaffoldsHttpEndpoint(TriggerKind.Http, wolverineHttp: false).ShouldBeFalse();
    }
}
