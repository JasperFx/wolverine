using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Marten;

namespace TeleHealth.Shifts;

public record StartCharting(int Version);

public record CompleteCharting(
    // This version is meant to mean "I was issued
    // assuming that the ProviderShift is currently
    // at this version in the server, and if the version
    // has shifted since, then this command is now invalid"
    int Version
);

public record ChartingResponse(ProviderStatus Status);

public static class StartChartingEndpoint
{
    public static ProblemDetails Validate(ProviderShift shift)
        => shift.Status == ProviderStatus.Ready
            ? WolverineContinue.NoProblems
            : new ProblemDetails { Detail = "Only a ready provider can start charting", Status = 400 };

    [EmptyResponse]
    [WolverinePost("/shifts/{providerShiftId:guid}/charting/start")]
    public static ChartingStarted Post(StartCharting command, [Aggregate("providerShiftId")] ProviderShift shift)
        => new();
}

public static class CompleteChartingEndpoint
{
    // Validate() runs first, and a ProblemDetails with problems stops the request with a 400
    public static ProblemDetails Validate(ProviderShift shift)
        => shift.Status == ProviderStatus.Charting
            ? WolverineContinue.NoProblems
            : new ProblemDetails { Detail = "The shift is not currently charting", Status = 400 };

    [WolverinePost("/shifts/{providerShiftId:guid}/charting/complete")]
    public static (ChartingResponse, Events) Post(
        CompleteCharting command,
        [Aggregate("providerShiftId")] ProviderShift shift)
    {
        return (
            // The HTTP response body. Not the event: forwarded events
            // and response bodies are best kept apart
            new ChartingResponse(ProviderStatus.Paused),

            // An event to be appended to the ProviderShift stream. Because of
            // UseFastEventForwarding, it's also published to Wolverine when
            // the transaction commits
            [new ChartingFinished(shift.Id)]
        );
    }
}

// This is where the forwarded ChartingFinished event goes, on the durable "charting"
// local queue configured in Program.cs. The routing rule there is for ChartingFinished, so
// the handler takes ChartingFinished. Wolverine also lets a handler take IEvent<ChartingFinished>
// for Marten's metadata, but that is a different message type with routing of its own
public static class ChartingFinishedHandler
{
    // The aggregate handler workflow again, this time in a message handler: [WriteAggregate]
    // fetches the shift named by ChartingFinished.ProviderShiftId, and the returned event is
    // appended to its stream.
    //
    // A plain MartenOps.Append(id, new ProviderReady()) would do the same append, but on Marten
    // 10.0.0-rc.4 that leaves the Inline snapshot's Version at 0:
    // https://github.com/JasperFx/marten/issues/6230
    public static ProviderReady Handle(ChartingFinished e, [WriteAggregate] ProviderShift shift)
        // Once the paperwork is done, the provider is ready for the next patient
        => new();
}
