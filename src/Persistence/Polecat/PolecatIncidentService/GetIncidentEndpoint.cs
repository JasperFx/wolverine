using Polecat;
using Polecat.AspNetCore;
using Wolverine.Http;
using Wolverine.Polecat;

namespace PolecatIncidentService;

#region sample_polecat_get_incident
public static class GetIncidentEndpoint
{
    [WolverineGet("/api/incidents/{id}")]
    public static StreamAggregate<Incident> Get(Guid id, IDocumentSession session)
        => new(session, id);
}

#endregion

#region sample_polecat_get_incident_read_aggregate
public record IncidentSummary(Guid Id, IncidentStatus Status, bool WaitingOnAgent);

public static class GetIncidentSummaryEndpoint
{
    [WolverineGet("/api/incidents/{id}/summary")]
    public static IncidentSummary Get([ReadAggregate] Incident incident)
        => new(incident.Id, incident.Status, incident.HasOutstandingResponseToCustomer);
}

#endregion
