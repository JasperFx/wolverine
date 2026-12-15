using Fisher;
using JasperFx;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Fisher;

namespace FisherTests.MultiTenancy;

// GH-6535: Fisher with a database file per tenant. Wolverine.Fisher keeps its messages in one SQLite message store, so
// the saga count sweep asked only the default tenant, and a session without a tenant read the first tenant's file. Each
// tenant's file is counted, swept and queried now, and no tenant at all is refused (GH-6539), because none of the files
// belongs to the default tenant
public class saga_tenancy_per_database_6535 : SagaDatabasePerTenantCompliance
{
    private readonly FisherTestDatabase _red = FisherTests.Servers.CreateDatabase("saga_tenancy_red");
    private readonly FisherTestDatabase _blue = FisherTests.Servers.CreateDatabase("saga_tenancy_blue");

    // Wolverine.Fisher keeps its messages in the store's own connection, apart from the tenant files
    private readonly FisherTestDatabase _messages = FisherTests.Servers.CreateDatabase("saga_tenancy_messages");

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddFisher(m =>
            {
                m.Connection(_messages.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
                m.MultiTenantedDatabases(tenancy =>
                {
                    tenancy.AddTenant(Red, _red.ConnectionString);
                    tenancy.AddTenant(Blue, _blue.ConnectionString);
                });
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }

    protected override ValueTask CleanUpAsync()
    {
        _red.Dispose();
        _blue.Dispose();
        _messages.Dispose();
        return ValueTask.CompletedTask;
    }
}

// GH-6540: a single-file Fisher store without conjoined documents refuses a named tenant for queries, reads and counts
public class saga_tenant_refusal_6540 : SagaTenantRefusalCompliance
{
    private readonly FisherTestDatabase _database = FisherTests.Servers.CreateDatabase("saga_tenant_refusal");

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddFisher(m =>
            {
                m.Connection(_database.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }

    protected override ValueTask CleanUpAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }
}

// GH-6579: conjoined saga documents in one Fisher file. The count sweep and the retention sweep only knew Fisher's tenant
// files, so every conjoined tenant's sagas went uncounted. Each tenant with rows in the saga type's table is listed now,
// through FisherDatabase.ListTenantIdsForAsync (fisher#770)
public class saga_tenancy_conjoined_6579 : SagaConjoinedTenancyCompliance
{
    private readonly FisherTestDatabase _database = FisherTests.Servers.CreateDatabase("saga_tenancy_conjoined");

    // A single Fisher file always has the *DEFAULT* tenant to read
    protected override bool DefaultTenantUsageEnabled => true;

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Services.AddFisher(m =>
            {
                m.Connection(_database.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;

                // Conjoined saga documents without conjoined events
                m.Schema.For<CountedSaga>().MultiTenanted();
                m.Schema.For<RetainedSaga>().MultiTenanted();
                m.Schema.For<IdleDiagnosticsSaga>().MultiTenanted();
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }

    protected override ValueTask CleanUpAsync()
    {
        _database.Dispose();
        return ValueTask.CompletedTask;
    }
}
