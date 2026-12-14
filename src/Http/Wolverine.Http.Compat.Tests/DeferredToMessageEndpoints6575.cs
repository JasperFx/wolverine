using Wolverine.Attributes;

namespace Wolverine.Http.Compat.Tests;

// GH-6575. An endpoint whose error policies defer a request to a durable message. [WolverineIgnore]d, because the
// deferral is checked at startup: only the host that also makes the message's local queue durable maps it

public record ReserveTable(Guid TableId, string Guest);

public class TableTakenException : Exception;

[WolverineIgnore]
public static class ReserveTableEndpoint
{
    [DeferToMessageOn(typeof(TableTakenException), Location = "/tables/{tableId}")]
    [WolverinePost("/tables/{tableId}/reservations")]
    public static string Post(Guid tableId, ReserveTable command) => throw new TableTakenException();
}

public static class ReserveTableHandler
{
    public static void Handle(ReserveTable command)
    {
    }
}
