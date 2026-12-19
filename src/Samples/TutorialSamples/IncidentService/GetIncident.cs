using Marten;
using Marten.AspNetCore;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Marten;

namespace IncidentService
{
    #region sample_get_incident
    public static class GetIncidentEndpoint
    {
        [WolverineGet("/api/incidents/{id:guid}")]
        public static StreamAggregate<Incident> Get(Guid id, IDocumentSession session)
            => new(session, id);
    }
    #endregion
}

namespace IncidentService.ReadModels
{
    #region sample_get_incident_read_aggregate
    public static class GetIncidentEndpoint
    {
        [WolverineGet("/api/incidents/{id:guid}")]
        public static Incident Get([ReadAggregate] Incident incident) => incident;
    }
    #endregion
}
