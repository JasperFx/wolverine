using JasperFx.Events.EventModeling;
using Shouldly;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6075: a single-stream command whose identity is a member of its own, not the conventional <c>Id</c>, is still
/// addressed to the stream its example arranges. Found growing CritterCrush: <c>PlaceDogInFoster</c>'s identity is the
/// board's <c>fosterApplicationId</c>, and its act went out with that member unbound, so the endpoint answered 400.
/// </summary>
public class ActIdentityTests
{
    private static string generate(bool strongTypedIds = true, CodeDeclarations? declared = null, string? board = null)
        => K9CrushBoards.Write(board ?? K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides, strongTypedIds,
            declared: declared).Specs.AllCode();

    private static CodeDeclarations declare(Action<EventModelBuilder> configure)
        => new([PendingSpecScaffolderTests.declared(configure)]);

    [Fact]
    public void the_aggregates_own_id_prop_is_bound_to_the_arranged_stream()
    {
        var code = generate();

        code.ShouldContain("await GivenEvents<FosterApplication>(theFosterApplication, Specify<FosterCaregiverApproved>());");
        code.ShouldContain(
            "await WhenPosted(Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication), \"/api/place-dog-in-foster\");");
    }

    [Fact]
    public void a_sibling_command_with_the_conventional_id_is_bound_as_before()
    {
        generate().ShouldContain(
            "await WhenPosted(Specify<ApproveFosterCaregiver>().With(x => x.Id, theFosterApplication), \"/api/approve-foster-caregiver\");");
    }

    [Fact]
    public void the_same_binding_holds_for_a_guid_identity()
    {
        var code = generate(strongTypedIds: false);

        code.ShouldContain("var theFosterApplication = Guid.CreateVersion7();");
        code.ShouldContain("Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication)");
    }

    [Fact]
    public void the_definitions_identity_declaration_gives_the_same_binding()
    {
        // The issue's other half: marking the member .Identity() in the definition, as the sample did, is honoured
        var declared = declare(m =>
        {
            m.Slice("PlaceDogInFoster").Command("PlaceDogInFoster").Against("FosterApplication");
            m.Shape("PlaceDogInFoster").Field("FosterApplicationId").OfType("FosterApplicationId").Identity();
        });

        generate(declared: declared).ShouldContain("Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication)");
    }

    [Fact]
    public void a_member_the_definition_declares_identity_wins_over_the_conventional_id()
    {
        // The board gives ApproveFosterCaregiver nothing that names its stream, so the import would address it by Id;
        // the reviewed definition says the identity is ApprovalRef
        var board = K9CrushBoards.FosteringADog.Replace(
            "    - c: Admin/Approve Foster Caregiver\n",
            "    - c: Admin/Approve Foster Caregiver\n      props:\n        approvalRef: uuid\n");
        var declared = declare(m => m.Shape("ApproveFosterCaregiver").Field("ApprovalRef").OfType<Guid>().Identity());

        var code = generate(strongTypedIds: false, declared: declared, board: board);

        code.ShouldContain("Specify<ApproveFosterCaregiver>().With(x => x.ApprovalRef, theFosterApplication)");
        code.ShouldNotContain("Specify<ApproveFosterCaregiver>().With(x => x.Id,");
    }

    [Fact]
    public void a_value_the_example_gives_the_identity_member_is_kept()
    {
        var board = K9CrushBoards.FosteringADog.Replace(
            "        when:\n        - c: Admin/Place Dog In Foster\n",
            "        when:\n        - c: Admin/Place Dog In Foster\n          props:\n            fosterApplicationId: foster_318\n");

        var code = generate(strongTypedIds: false, board: board);

        // The example's value is the act's, as for any member an example names; the binding only fills a member left out
        code.ShouldContain("var theFosterApplication = Guid.CreateVersion7(); // \"foster_318\" in the model");
        code.ShouldContain("Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication)");
        code.ShouldNotContain("Specify<PlaceDogInFoster>().With(x => x.FosterApplicationId, theFosterApplication2)");
    }
}
