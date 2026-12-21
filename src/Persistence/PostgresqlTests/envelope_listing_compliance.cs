using IntegrationTests;
using JasperFx.Resources;
using PostgresqlTests.MultiTenancy;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.EnvelopeManagement;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace PostgresqlTests;

[Collection("marten")]
public class envelope_listing_on_postgresql : EnvelopeListingCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "envelope_listing");
    }
}

// With a database per tenant, the summaries cover every database and name it, and a page comes from the tenant's
// database, or from the main one without a tenant
public class envelope_listing_with_tenant_databases_on_postgresql : MultiTenancyContext
{
    private const string Schema = "envelope_listing_mt";

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.DurabilityAgentEnabled = false;
        opts.Discovery.DisableConventionalDiscovery();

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

    private static Envelope envelopeFor(Uri destination, string? tenantId)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = destination;
        envelope.TenantId = tenantId;
        envelope.Status = EnvelopeStatus.Outgoing;
        return envelope;
    }

    [Fact]
    public async Task the_summaries_cover_every_database_and_a_page_is_routed_by_tenant()
    {
        var runtime = theHost.GetRuntime();
        var red = (await runtime.Stores.FindForTenantAsync("red")).Single();
        var composite = (MultiTenantedMessageStore)runtime.Storage;

        var redOutgoing = envelopeFor(EnvelopeListingCompliance.OrdersQueue, "red");
        await red.Outbox.StoreOutgoingAsync(redOutgoing, EnvelopeListingCompliance.ThisNode);

        var mainOutgoing = envelopeFor(EnvelopeListingCompliance.OrdersQueue, null);
        await composite.Main.Outbox.StoreOutgoingAsync(mainOutgoing, EnvelopeListingCompliance.ThisNode);

        var redIncoming = envelopeFor(EnvelopeListingCompliance.OrdersListener, "red");
        redIncoming.Status = EnvelopeStatus.Incoming;
        redIncoming.OwnerId = EnvelopeListingCompliance.ThisNode;
        await red.Inbox.StoreIncomingAsync(redIncoming);

        var token = TestContext.Current.CancellationToken;

        var outgoing = await composite.Admin.SummarizeOutgoingAsync(token);
        outgoing.Select(x => (x.Database, x.Count)).ShouldBe([(red.Uri, 1L), (composite.Main.Uri, 1L)],
            ignoreOrder: true);

        var incoming = (await composite.Admin.SummarizeIncomingAsync(token)).ShouldHaveSingleItem();
        incoming.Database.ShouldBe(red.Uri);

        var redPage = await composite.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery { TenantId = "red" }, token);
        redPage.DatabaseUri.ShouldBe(red.Uri);
        redPage.Envelopes.ShouldHaveSingleItem().Id.ShouldBe(redOutgoing.Id);

        var mainPage = await composite.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery(), token);
        mainPage.Envelopes.ShouldHaveSingleItem().Id.ShouldBe(mainOutgoing.Id);

        (await composite.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery { TenantId = "red" }, token)).Envelopes
            .ShouldHaveSingleItem().Id.ShouldBe(redIncoming.Id);
        (await composite.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery { TenantId = "blue" }, token)).Envelopes
            .ShouldBeEmpty();
    }
}
