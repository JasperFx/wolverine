using Bobcat;
using Bobcat.Engine;

namespace Wolverine.Bobcat.Tests;

// GH-6687: a partial-object verdict (ThenMatches, ThenAggregate, ThenReadModel, ThenSingleReadModel, ThenSingleDocument)
// summarised a recorded step by its first failed cell alone. With two wrong members the second was visible only in the
// step's table, and on a first read it looked as if it had held. The summary now names every member that disagreed,
// with its values, capped with "…and N more".
[Collection(nameof(AppointmentsCollection))]
public class Bug_6687_then_matches_summary_names_every_member(AppointmentsHost app) : WolverineSpec(app.Host)
{
    public record Delivery(bool RetriedThreeTimes, int OutboxRowsLeft);

    public record Wide(int A, int B, int C, int D, int E, int F, int G, int H, int I, int J, int K, int L);

    [Fact]
    public async Task a_recorded_then_matches_summary_names_every_differing_member()
    {
        var recording = await Recordings.RecordAsync(() =>
        {
            ThenMatches(new Delivery(false, 1),
                Specify<Delivery>().With(x => x.RetriedThreeTimes, true).With(x => x.OutboxRowsLeft, 0));
            return Task.CompletedTask;
        });

        var then = recording.Steps.Single();
        then.Status.ShouldBe(ResultStatus.failed);

        // The cells are as they were: one per member, both failed
        then.Cells.Where(x => x.Status == ResultStatus.failed).Select(x => x.Name)
            .ShouldBe(["RetriedThreeTimes", "OutboxRowsLeft"]);

        var summary = recording.GatheredFailures()!;
        summary.ShouldContain("=> Delivery did not match: ");
        summary.ShouldContain("RetriedThreeTimes: expected 'True', got 'False'");
        summary.ShouldContain("OutboxRowsLeft: expected '0', got '1'");
    }

    [Fact]
    public void an_unrecorded_then_matches_names_every_differing_member_with_its_values()
    {
        var failure = Should.Throw<SpecificationFailedException>(() => ThenMatches(new Delivery(false, 1),
            Specify<Delivery>().With(x => x.RetriedThreeTimes, true).With(x => x.OutboxRowsLeft, 0)));

        failure.Message.ShouldBe(
            "Delivery did not match: RetriedThreeTimes: expected 'True', got 'False'; OutboxRowsLeft: expected '0', got '1'");
    }

    [Fact]
    public async Task then_aggregate_shares_the_summary()
    {
        var id = Guid.NewGuid();
        await GivenEvents<Appointment>(id, new AppointmentScheduled(id, new Patient("Ann", new Address("Austin")), []));

        var recording = await Recordings.RecordAsync(() => ThenAggregate<Appointment>(id,
            Specify<Appointment>().With(x => x.Patient, "Bob").With(x => x.Confirmed, true)));

        var summary = recording.GatheredFailures()!;
        summary.ShouldContain("Patient: expected 'Bob', got 'Ann'");
        summary.ShouldContain("Confirmed: expected 'True', got 'False'");
    }

    [Fact]
    public void a_long_list_of_differences_is_capped()
    {
        var expected = Specify<Wide>()
            .With(x => x.A, 1).With(x => x.B, 1).With(x => x.C, 1).With(x => x.D, 1)
            .With(x => x.E, 1).With(x => x.F, 1).With(x => x.G, 1).With(x => x.H, 1)
            .With(x => x.I, 1).With(x => x.J, 1).With(x => x.K, 1).With(x => x.L, 1);

        var failure = Should.Throw<SpecificationFailedException>(() =>
            ThenMatches(new Wide(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), expected));

        failure.Message.ShouldContain("J: expected '1', got '0'");
        failure.Message.ShouldNotContain("K: expected");
        failure.Message.ShouldEndWith("; …and 2 more");
    }
}
