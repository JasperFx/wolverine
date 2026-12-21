using JasperFx;
using Wolverine.Http;
using Wolverine.Marten;

namespace TutorialSamples.Concurrency;

public static class ItemReadyEndpoint
{
    // The same command and the same version check as MarkItemReadyHandler, over HTTP
    // [EmptyResponse], so the return value is an event and not the response body
    [EmptyResponse]
    [WolverinePost("/orders/ready")]
    public static ItemReady Post(MarkItemReady command, [WriteAggregate] Order order) => new(command.ItemName);
}

// Throws a ConcurrencyException the first two times
public static class FlakyEndpoint
{
    public static int Attempts;

    [WolverinePost("/orders/flaky")]
    public static string Post()
    {
        if (++Attempts < 3) throw new ConcurrencyException(typeof(Order), Guid.NewGuid());
        return "Done";
    }
}
