using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;
using Wolverine.Marten;

namespace TeleHealth.Boards;

// A board is one clinic's schedule for one day, and providers join it for a shift
public record BoardOpened(string Name, DateOnly Date);

public record BoardClosed(string Reason);

public class Board
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public DateOnly Date { get; set; }
    public bool IsClosed { get; set; }

    public static Board Create(BoardOpened opened) => new() { Name = opened.Name, Date = opened.Date };

    public void Apply(BoardClosed _) => IsClosed = true;
}

public record OpenBoard(string Name, DateOnly Date);

public static class OpenBoardEndpoint
{
    [WolverinePost("/boards")]
    public static (CreationResponse<Guid>, IStartStream) Post(OpenBoard command)
    {
        var start = MartenOps.StartStream<Board>(new BoardOpened(command.Name, command.Date));
        return (new CreationResponse<Guid>($"/boards/{start.StreamId}", start.StreamId), start);
    }
}
