using Bobcat;
using Bobcat.Engine;

namespace Wolverine.Bobcat.Tests;

// GH-6597 (the Wolverine half of bobcat#960): ThenMatches judges a top-level collection against a collection expectation.
// The scenario used to check the exact type itself, so a List<T> against Expect.InAnyOrder(…) read "expected
// ExpectedItems but was List`1" before anything was compared, and a bare array against a list failed the same way.
[Collection(nameof(AppointmentsCollection))]
public class Bug_6597_then_matches_a_top_level_collection(AppointmentsHost app) : WolverineSpec(app.Host)
{
    private static readonly Patient ann = new("Ann", new Address("Austin"));
    private static readonly Patient bob = new("Bob", new Address("Boston"));
    private static readonly Patient cat = new("Cat", new Address("Chicago"));

    private static readonly List<Patient> thePatients = [ann, bob];

    [Fact]
    public void a_list_matches_its_items_in_any_order()
    {
        ThenMatches(thePatients, Expect.InAnyOrder(bob, ann));
    }

    [Fact]
    public void a_list_matches_its_items_exactly_in_order()
    {
        ThenMatches(thePatients, Expect.Exactly(ann, bob));
    }

    [Fact]
    public void a_list_does_not_match_its_items_exactly_out_of_order()
    {
        Should.Throw<SpecificationFailedException>(() => ThenMatches(thePatients, Expect.Exactly(bob, ann)));
    }

    [Fact]
    public void the_items_may_be_partial_objects()
    {
        ThenMatches(thePatients, Expect.InAnyOrder(
            Specify<Patient>().With(x => x.Name, "Bob"),
            Specify<Patient>().With(x => x.Name, "Ann")));
    }

    [Fact]
    public void a_wrong_item_fails_on_the_item_not_on_the_type()
    {
        var failure = Should.Throw<SpecificationFailedException>(() => ThenMatches(thePatients, Expect.InAnyOrder(ann, cat)));
        failure.Message.ShouldNotContain("ExpectedItems");
        failure.Message.ShouldNotContain("but was List");
    }

    [Fact]
    public void a_bare_array_makes_the_same_claim_as_the_list()
    {
        ThenMatches(thePatients, new[] { ann, bob });
    }

    [Fact]
    public void something_that_is_not_a_collection_still_fails_on_its_type()
    {
        var failure = Should.Throw<SpecificationFailedException>(() => ThenMatches(ann, Expect.InAnyOrder(ann)));
        failure.Message.ShouldContain("expected collection but was Patient");
    }

    [Fact]
    public async Task the_cell_names_a_collection_expectation_a_collection()
    {
        var recording = await Recordings.RecordAsync(() =>
        {
            ThenMatches(thePatients, Expect.InAnyOrder(bob, ann));
            return Task.CompletedTask;
        });

        var step = recording.Steps.Single();
        step.Cells.ShouldNotContain(x => x.Status == ResultStatus.failed);
        var cell = step.Cells.First(x => x.Name == "collection");
        cell.Status.ShouldBe(ResultStatus.success);
        cell.Expected.ShouldNotBeNull().ShouldContain("collection");
    }
}
