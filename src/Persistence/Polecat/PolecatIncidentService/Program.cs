using JasperFx;
using JasperFx.Events.Projections;
using Polecat;
using Polecat.Projections;
using PolecatIncidentService;
using Wolverine;
using Wolverine.Http;
using Wolverine.Polecat;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

// The SQL Server from this repository's docker-compose file, for a bare "dotnet run" and the tests
const string localSqlServer =
    "Server=localhost,1434;User Id=sa;Password=P@55w0rd;Timeout=5;MultipleActiveResultSets=True;Initial Catalog=master;Encrypt=False";

#region sample_polecat_incident_service_polecat
var connectionString = builder.Configuration.GetConnectionString("SqlServer") ?? localSqlServer;

builder.Services.AddPolecat(opts =>
    {
        opts.ConnectionString = connectionString;
        opts.DatabaseSchemaName = "incidents";

        // Keep the Incident document up to date in the same transaction that appends its events,
        // so a read straight out of the database is always consistent with the stream
        opts.Projections.Snapshot<Incident>(SnapshotLifecycle.Inline);
    })

    // This adds configuration with Wolverine's transactional outbox and
    // Polecat middleware support to Wolverine, and lets Wolverine spread
    // Polecat's asynchronous projections and subscriptions over the running nodes
    .IntegrateWithWolverine(x => x.UseWolverineManagedEventSubscriptionDistribution = true);
#endregion

#region sample_polecat_incident_service_wolverine
builder.Host.UseWolverine(opts =>
{
    // This is almost an automatic default to have
    // Wolverine apply transactional middleware to any
    // endpoint or handler that uses persistence services
    opts.Policies.AutoApplyTransactions();
});

// To add Wolverine.HTTP services to the IoC container
builder.Services.AddWolverineHttp();
#endregion

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

#region sample_polecat_incident_service_endpoints
app.MapWolverineEndpoints();
#endregion

#region sample_polecat_incident_service_run
// Using the expanded command line options for the Critter Stack
// that are helpful for code generation, database migrations, and diagnostics
return await app.RunJasperFxCommands(args);
#endregion

// For test bootstrapping in case you want to work w/
// more than one system at a time
public partial class Program
{
}