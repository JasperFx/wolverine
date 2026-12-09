using IntegrationTests;
using JasperFx.Resources;
using Npgsql;
using PostgresqlTests.MultiTenancy;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace PostgresqlTests;

// GH-5671
[Collection("marten")]
public class unknown_stored_message_types_on_postgresql : UnknownStoredMessageTypesCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "unknown_types_5671");
    }
}

// GH-5671. Every tenant database is checked, and the report says which tenants a store serves
public class unknown_stored_message_types_with_tenant_databases_on_postgresql : MultiTenancyContext
{
    private const string Schema = "unknown_types_mt_5671";

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.DurabilityAgentEnabled = false;
        opts.Discovery.DisableConventionalDiscovery().IncludeType<KnownStoredMessageHandler>();

        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
            });

        opts.Services.AddResourceSetupOnStartup();
    }

    protected override async Task onStartup()
    {
        foreach (var store in await theHost.GetRuntime().Stores.FindAllAsync())
        {
            await store.Admin.ClearAllAsync();
        }
    }

    [Fact]
    public async Task reports_unknown_types_in_a_tenant_database()
    {
        var red = (await theHost.GetRuntime().Stores.FindForTenantAsync("red")).Single();

        var envelope = ObjectMother.Envelope();
        envelope.MessageType = UnknownStoredMessageTypesCompliance.RenamedTimeout;
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddDays(1);
        envelope.OwnerId = 0;
        envelope.TenantId = "red";
        await red.Inbox.StoreIncomingAsync(envelope);

        var report = await theHost.FindUnknownStoredMessageTypesAsync(token: TestContext.Current.CancellationToken);

        report.Failures.ShouldBeEmpty();
        var unknown = report.UnknownTypes.ShouldHaveSingleItem();
        unknown.MessageType.ShouldBe(UnknownStoredMessageTypesCompliance.RenamedTimeout);
        unknown.Location.ShouldBe(StoredMessageLocation.Scheduled);
        unknown.Count.ShouldBe(1);
        unknown.StoreUri.ShouldBe(red.Uri);
        unknown.TenantIds.ShouldContain("red");

        report.DescribeUnknownTypes().Single().ShouldContain("tenants red");
    }
}
