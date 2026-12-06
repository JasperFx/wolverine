using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx.Events;
using Wolverine.Marten;

namespace IncidentService;

public record ArchiveIncident(Guid IncidentId);

public static class ArchiveIncidentHandler
{
    // A message handler on the aggregate handler workflow. Returning Marten's Archived event
    // archives the stream, and Incident.ShouldDelete(Archived) deletes the Incident document
    public static Archived Handle(ArchiveIncident command, [WriteAggregate] Incident incident)
        => new("Closed incidents are archived three days after they are closed");
}
