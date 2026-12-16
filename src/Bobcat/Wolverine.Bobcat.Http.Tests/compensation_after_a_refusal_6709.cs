using Bobcat;
using JasperFx.Events;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Wolverine.Bobcat.Http.Tests;

// GH-6709. Found in the Wolverine 7.2 HotelManagement rehearsal: an endpoint whose OnCommitFailed answers 409 and sends
// the compensation (#6551's main use case) could not be specified with the message steps, which all failed with "The act
// was refused: 409" although the compensation really was sent and handled. The message steps now judge a refused act's
// tracked session; the steps about the act's own work, and the refusal steps, are as they were.

public record HoldRoom(Guid HoldId, string Guest);

public record RoomHeld(Guid HoldId, string Guest);

/// <summary>The compensation: void the card hold the request had placed</summary>
public record VoidCardHold(Guid HoldId, string Guest);

public record CardHoldVoided(Guid HoldId, string Guest);

public class RoomHold
{
    public Guid Id { get; set; }
    public string Guest { get; set; } = "";

    public static RoomHold Create(RoomHeld e) => new() { Id = e.HoldId, Guest = e.Guest };
    public void Apply(CardHoldVoided e) { }
}

public static class HoldRoomEndpoint
{
    // Starting the stream fails at commit when another request has already held the room
    [WolverinePost("/api/rooms/hold")]
    [EmptyResponse]
    public static IStartStream Post(HoldRoom command)
        => MartenOps.StartStream<RoomHold>(command.HoldId, new RoomHeld(command.HoldId, command.Guest));

    // The race is lost: answer 409, and void the card hold
    public static (ProblemDetails, OutgoingMessages) OnCommitFailed(ExistingStreamIdCollisionException e, HoldRoom command)
        => (new ProblemDetails { Status = 409, Title = "The room was taken", Detail = command.Guest },
            new OutgoingMessages { new VoidCardHold(command.HoldId, command.Guest) });
}

public static class VoidCardHoldHandler
{
    public static void Handle(VoidCardHold message, IDocumentSession session)
        => session.Events.Append(message.HoldId, new CardHoldVoided(message.HoldId, message.Guest));
}

[Collection(nameof(AppCollection))]
public class compensation_after_a_refusal_6709(AppHost app) : WolverineHttpSpec(app.Host)
{
    private async Task<Guid> aRoomAlreadyHeld()
    {
        var hold = Guid.NewGuid();
        await GivenEvents<RoomHold>(hold, new RoomHeld(hold, "Ann"));
        return hold;
    }

    [Fact]
    public async Task the_compensation_of_a_refused_request_is_judged_by_the_message_steps()
    {
        var hold = await aRoomAlreadyHeld();

        var recording = await Recordings.RecordAsync(async () =>
        {
            await WhenPosted(new HoldRoom(hold, "Bea"));

            // The refusal steps judge the refusal, as before
            await ThenRefusedWithProblem(Specify<ProblemDetails>().With(x => x.Status, 409).With(x => x.Detail, "Bea"));

            // The message steps judge what the refused act caused
            ThenMessageSent(new VoidCardHold(hold, "Bea"));
            ThenMessageSent<VoidCardHold>();
            ThenMessagesSent<VoidCardHold>();
            ThenHandled<VoidCardHold>();
            ThenNoMessageSent<RoomHeld>();

            // So do the steps about what the act's cascades appended
            ThenCaused(new CardHoldVoided(hold, "Bea"));
        });

        recording.GatheredFailures().ShouldBeNull();
    }

    [Fact]
    public async Task a_message_step_that_fails_after_a_refusal_says_the_act_was_refused()
    {
        var hold = await aRoomAlreadyHeld();

        await WhenPosted(new HoldRoom(hold, "Bea"));

        var failure = Should.Throw<SpecificationFailedException>(() => ThenMessageSent(new VoidCardHold(hold, "Cy")));
        failure.Message.ShouldContain("No VoidCardHold sent matched the expectation");
        failure.Message.ShouldContain("The act was refused: 409");
    }

    [Fact]
    public async Task the_steps_about_the_acts_own_work_still_report_the_refusal()
    {
        var hold = await aRoomAlreadyHeld();

        await WhenPosted(new HoldRoom(hold, "Bea"));

        var failure = Should.Throw<SpecificationFailedException>(() => ThenEvents(new RoomHeld(hold, "Bea")));
        failure.Message.ShouldContain("The act was refused: 409");
    }
}
