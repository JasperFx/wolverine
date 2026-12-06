using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc;
using TeleHealth.Boards;
using TeleHealth.Providers;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace TeleHealth.Shifts;

public record StartProviderShift(Guid BoardId, Guid ProviderId);

public static class StartProviderShiftEndpoint
{
    // [Entity] loads the Board and the Provider by the ids in the request body before
    // anything below runs, and answers 400 if either doesn't exist
    public static ProblemDetails Validate(Board board)
        => board.IsClosed
            ? new ProblemDetails { Detail = "The board is closed", Status = 400 }
            : WolverineContinue.NoProblems;

    [WolverinePost("/shifts")]
    public static (CreationResponse<Guid>, IStartStream) Post(
        StartProviderShift command,
        [Entity(OnMissing = OnMissing.ProblemDetailsWith400)] Board board,
        [Entity(OnMissing = OnMissing.ProblemDetailsWith400)] Provider provider)
    {
        var start = MartenOps.StartStream<ProviderShift>(
            new ProviderJoined(board.Id, provider.Id, $"{provider.FirstName} {provider.LastName}"));

        return (new CreationResponse<Guid>($"/shifts/{start.StreamId}", start.StreamId), start);
    }
}

public static class GetProviderShiftEndpoint
{
    [WolverineGet("/shifts/{id:guid}")]
    public static ProviderShift Get([ReadAggregate] ProviderShift shift) => shift;
}
