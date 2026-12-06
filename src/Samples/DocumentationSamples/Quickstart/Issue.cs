using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;

namespace Quickstart;

public class Issue
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public Guid? AssigneeId { get; set; }
    public Guid? OriginatorId { get; set; }
    public string Title { get; set; } = null!;
    public string Description { get; set; } = null!;
    public bool IsOpen { get; set; }

    public DateTimeOffset Opened { get; set; }
}

public static class IssueEndpoints
{
    [WolverineGet("/issues")]
    public static IReadOnlyList<Issue> GetAll(IssueRepository repository) => repository.All();

    // Wolverine.Http turns a null return value into a 404
    [WolverineGet("/issues/{id}")]
    public static Issue? Get(Guid id, IssueRepository repository) => repository.Find(id);
}
