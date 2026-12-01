using Bobcat.EventModel;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6077: a board example no implementation can pass is written as a pending specification that names what the
/// example lacks, not as a [Fact] that stays red whatever is built; and a test of a folded command takes the props of
/// the step it belongs to. The four shapes and the folded steps are ShelterManagingListings' on the K9CRUSH board.
/// </summary>
public class UnpassableExampleTests
{
    private const string Marker = "[BobcatSpec(Pending = true)]";
    private const string Promote = "// Give the example what it lacks, then make it a [Fact]";

    private static GeneratedSpecs write(CodeDeclarations? declared = null, Action<ImportedEventModel>? adjust = null)
        => K9CrushBoards.Write(K9CrushBoards.ShelterManagingListings, K9CrushBoards.ShelterManagingListingsOverrides,
            declared: declared, adjust: adjust).Specs;

    /// <summary>The attribute and comment lines directly above a test method, and its signature.</summary>
    private static string header(string code, string method)
    {
        var lines = code.Replace("\r\n", "\n").Split('\n').Select(x => x.Trim()).ToList();
        var at = lines.FindLastIndex(x => x == $"public async Task {method}()");
        at.ShouldBeGreaterThan(0, $"no test method {method}");

        var start = at;
        while (start > 0 && (lines[start - 1].StartsWith("//", StringComparison.Ordinal) || lines[start - 1].StartsWith('['))) start--;
        return string.Join("\n", lines.Skip(start).Take(at - start + 1));
    }

    /// <summary>What the edited definition says once it is reviewed: Edit and Remove Dog Listing append to a listing.</summary>
    private static CodeDeclarations reviewed() => new([PendingSpecScaffolderTests.declared(m =>
    {
        m.Slice("EditDogListing").Command("EditDogListing").Against("DogListing").Emits("DogListingEdited");
        m.Slice("RemoveDogListing").Command("RemoveDogListing").Against("DogListing").Emits("DogListingRemoved");
    })]);

    [Fact]
    public void an_append_whose_example_arranges_nothing_is_pending_once_the_definition_says_it_appends()
    {
        // The reviewed definition says Edit and Remove Dog Listing append, as --aggregate alone does from Bobcat 1.2.5
        var code = write(reviewed()).AllCode();

        header(code, "dog_listing_edited").ShouldBe($"""
            // Pending: EditDogListing appends to a DogListing stream, and the example arranges none for it to append to.
            {Promote}
            {Marker}
            public async Task dog_listing_edited()
            """);
        header(code, "dog_listing_removed").ShouldContain("// Pending: RemoveDogListing appends to a DogListing stream");
    }

    [Fact]
    public void an_append_whose_example_arranges_nothing_is_pending_when_the_model_says_it_appends()
    {
        // From Bobcat 1.2.5 (bobcat#889) --aggregate alone means the slice decides against DogListing and starts nothing
        var code = write().AllCode();

        header(code, "dog_listing_edited").ShouldContain("// Pending: EditDogListing appends to a DogListing stream");
        header(code, "dog_listing_removed").ShouldContain("// Pending: RemoveDogListing appends to a DogListing stream");
    }

    [Fact]
    public void a_given_less_example_of_a_stream_start_stays_a_fact()
    {
        // --starts-stream in place of --aggregate: a stream start with no given is a passable example
        var flags = K9CrushBoards.ShelterManagingListingsOverrides.ToArray();
        var at = Array.IndexOf(flags, "EditDogListing=DogListing");
        flags[at - 1] = "--starts-stream";

        var code = K9CrushBoards.Write(K9CrushBoards.ShelterManagingListings, flags).Specs.AllCode();

        header(code, "dog_listing_edited").ShouldBe("[Fact]\npublic async Task dog_listing_edited()");
    }

    [Fact]
    public void a_view_example_with_nothing_arranged_is_pending()
    {
        var code = write().AllCode();

        header(code, "shelter_dog_listings").ShouldBe($"""
            // Pending: the example arranges no events, so there is no ShelterDogListings to read.
            {Promote}
            {Marker}
            public async Task shelter_dog_listings()
            """);

        // The body is still what the example says, for whoever gives it its events
        code.ShouldContain("await ThenSingleReadModel<ShelterDogListings>();");
    }

    [Fact]
    public void a_given_then_example_with_no_command_is_pending()
    {
        var code = write().AllCode();

        header(code, "applications_cancelled_for_removed_listing").ShouldContain(
            "// Pending: the example names no command, so nothing acts for its outcome to follow from.");
        header(code, "applicant_notified_of_listing_change").ShouldContain(
            "// Pending: the example names no command, so nothing acts for its outcome to follow from.");
    }

    [Fact]
    public void an_example_the_import_left_unattached_is_pending()
    {
        // The chapter's own copy of Add Dog Listing's example, which the import attached to the slice's first chapter
        var code = write().AllCode();

        header(code, "dog_listing_added").ShouldBe($"""
            // Pending: the model attaches the example to no slice, so nothing on it says how the example acts.
            {Promote}
            {Marker}
            public async Task dog_listing_added()
            """);

        // ...and only the unattached copy: the bound example in TheShelterRescueOrgSigningUp is a [Fact]
        code.ShouldContain("[Fact]\n    public async Task dog_listing_added()");
    }

    [Fact]
    public void an_unattached_example_names_every_gap()
    {
        header(write().AllCode(), "applications_cancelled_for_removed_listing").ShouldBe($"""
            // Pending: the model attaches the example to no slice, so nothing on it says how the example acts.
            // Pending: the example names no command, so nothing acts for its outcome to follow from.
            {Promote}
            {Marker}
            public async Task applications_cancelled_for_removed_listing()
            """);
    }

    [Fact]
    public void the_report_says_which_specifications_are_pending_and_why()
    {
        var report = write(reviewed()).Report;

        report.ShouldContain("⚠ slice 'EditDogListing', test 'DogListingEdited': written pending, because EditDogListing appends to a "
                             + "DogListing stream, and the example arranges none for it to append to.");
        report.ShouldContain("⚠ slice 'ShelterDogListings', test 'ShelterDogListings': written pending, because the example arranges "
                             + "no events, so there is no ShelterDogListings to read.");
        report.ShouldContain("⚠ chapter 'ShelterManagingListings', test 'ApplicationsCancelledForRemovedListing': attached to no slice, "
                             + "so its specification binds to nothing on the model and is written pending.");
    }

    [Fact]
    public void examples_that_can_pass_stay_facts()
    {
        var code = write(reviewed()).AllCode();

        header(code, "listing_status_updated").ShouldBe("[Fact]\npublic async Task listing_status_updated()");
        header(code, "listing_status_update_blocked_when_target_is_adopted")
            .ShouldBe("[Fact]\npublic async Task listing_status_update_blocked_when_target_is_adopted()");
    }

    [Fact]
    public void a_refusal_with_nothing_arranged_is_a_passable_not_found_example()
    {
        // Appending to a listing that does not exist IS a behaviour an example can pin down
        var board = K9CrushBoards.ShelterManagingListings.Replace(
            "      DogListingRemoved:\n        when:\n        - c: Shelter Staff/Remove Dog Listing\n        then:\n        - e: Shelter Staff/Dog Listing Removed\n",
            "      DogListingRemoved:\n        when:\n        - c: Shelter Staff/Remove Dog Listing\n        then:\n        - x: Listing not found\n");
        var code = K9CrushBoards.Write(board, K9CrushBoards.ShelterManagingListingsOverrides, declared: reviewed()).Specs.AllCode();

        header(code, "dog_listing_removed").ShouldBe("[Fact]\npublic async Task dog_listing_removed()");
    }

    [Fact]
    public void an_append_to_a_stream_the_writer_arranges_empty_stays_a_fact()
    {
        // A natural key the command carries: the act runs against a stream arranged empty, which a handler can append to
        var board = global::Bobcat.EventModel.Emlang.EventModelersJsonReader.Read(
            """
            { "slices": [ { "title": "Register", "aggregates": ["Member"],
                "commands": [ { "title": "Register Member", "aggregate": "Member", "fields": [
                  { "name": "memberId", "type": "String", "idAttribute": true } ] } ],
                "events": [ { "title": "Member Registered", "aggregate": "Member", "fields": [
                  { "name": "memberId", "type": "String", "idAttribute": true } ] } ],
                "specifications": [ { "title": "Registers",
                  "given": [],
                  "when": [ { "title": "Register Member", "type": "COMMAND", "fields": [ { "name": "memberId", "example": "member-7" } ] } ],
                  "then": [ { "title": "Member Registered", "type": "EVENT", "fields": [ { "name": "memberId", "example": "member-7" } ] } ] } ] } ] }
            """);
        var model = global::Bobcat.EventModel.Emlang.EmlangImport.ToCurated(board, "Members").Model;
        var register = model.Slices.Single();
        register.StartsStream = null;
        register.Aggregates = ["Member"];

        var code = EmlangSpecWriter.Write(board, model, "Members", null, null, null, ActStyle.Message).AllCode();

        code.ShouldContain("await GivenNoEventsFor<Member>(");
        header(code, "registers").ShouldBe("[Fact]\npublic async Task registers()");
    }

    [Fact]
    public void a_folded_steps_props_reach_its_examples_act()
    {
        var code = write().AllCode();

        // The blocked path's step says status: Adopted
        code.ShouldContain("""
                    await WhenPosted(Specify<UpdateListingStatus>()
                        .With(x => x.Status, "Adopted")
                        .With(x => x.Id, theDogListing), "/api/update-listing-status");
            """);
    }

    [Fact]
    public void a_step_value_written_as_alternatives_is_not_carried()
    {
        // The first step's status is "Available | NotReadyYet | InFoster | PendingAdoption": none of them in particular
        code(write().AllCode(), "listing_status_updated")
            .ShouldContain("await WhenPosted(Specify<UpdateListingStatus>().With(x => x.Id, theDogListing), \"/api/update-listing-status\");");
    }

    [Fact]
    public void a_prop_every_folded_step_shares_is_a_sketch_and_not_carried()
    {
        var board = K9CrushBoards.ShelterManagingListings
            .Replace("        status: Available | NotReadyYet | InFoster | PendingAdoption\n",
                "        status: Available | NotReadyYet | InFoster | PendingAdoption\n        reason: text\n")
            .Replace("        status: Adopted\n", "        status: Adopted\n        reason: text\n");
        var code = K9CrushBoards.Write(board, K9CrushBoards.ShelterManagingListingsOverrides).Specs.AllCode();

        code.ShouldContain(".With(x => x.Status, \"Adopted\")");
        code.ShouldNotContain(".With(x => x.Reason,");
    }

    [Fact]
    public void a_value_the_act_gives_itself_wins_over_its_steps()
    {
        var board = K9CrushBoards.ShelterManagingListings.Replace(
            "      ListingStatusUpdateBlockedWhenTargetIsAdopted:\n        given:\n        - e: Shelter Staff/Dog Listing Added\n        when:\n        - c: Shelter Staff/Update Listing Status\n",
            "      ListingStatusUpdateBlockedWhenTargetIsAdopted:\n        given:\n        - e: Shelter Staff/Dog Listing Added\n        when:\n        - c: Shelter Staff/Update Listing Status\n          props:\n            status: Gone\n");
        var code = K9CrushBoards.Write(board, K9CrushBoards.ShelterManagingListingsOverrides).Specs.AllCode();

        code.ShouldContain(".With(x => x.Status, \"Gone\")");
        code.ShouldNotContain(".With(x => x.Status, \"Adopted\")");
    }

    /// <summary>One test method's text, from its signature to the next blank line.</summary>
    private static string code(string all, string method)
    {
        var lines = all.Replace("\r\n", "\n").Split('\n').ToList();
        var at = lines.FindIndex(x => x.Trim() == $"public async Task {method}()");
        at.ShouldBeGreaterThan(0, $"no test method {method}");
        var end = lines.FindIndex(at, x => x.TrimStart() == "}" && x.Length - x.TrimStart().Length == 4);
        return string.Join("\n", lines.Skip(at).Take(end - at + 1));
    }
}
