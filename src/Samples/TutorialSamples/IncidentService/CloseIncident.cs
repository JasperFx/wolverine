using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx.Core;
using Wolverine;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Marten;

namespace IncidentService;

#region sample_closeincident
public record CloseIncident(
    Guid ClosedBy,
    int Version
);

public static class CloseIncidentEndpoint
{
    [WolverinePost("/api/incidents/{incidentId:guid}/close")]
    public static (UpdatedAggregate, Events, OutgoingMessages) Post(
        CloseIncident command,
        [WriteAggregate("incidentId")] Incident incident)
    {
        // Closing a closed incident is not an error, it just doesn't do anything
        if (incident.Status == IncidentStatus.Closed)
        {
            return (new UpdatedAggregate(), [], []);
        }

        return (
            // Return the latest view of the Incident as the response body
            new UpdatedAggregate(),

            // A new event to be appended to the Incident stream
            [new IncidentClosed(command.ClosedBy)],

            // Schedule a command message for three days from now. It goes out through
            // Wolverine's outbox, so it is only scheduled if the event is committed
            [new ArchiveIncident(incident.Id).DelayedFor(3.Days())]);
    }
}

#endregion
