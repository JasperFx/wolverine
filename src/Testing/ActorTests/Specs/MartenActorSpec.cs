using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

/// <summary>
///     An application whose actors are kept by Marten: one node, with the slots on PostgreSQL queues.
///     <see cref="ActorSpecHost" /> keeps every actor in the lightweight saga tables, so the specifications of
///     event-sourced actors and of a tenant's actors each have a host of this kind, with a schema of its own
/// </summary>
public abstract class MartenActorSpecHost : IAsyncLifetime
{
    /// <summary>The database schema of this application</summary>
    protected abstract string Schema { get; }

    /// <summary>The actor types of this application</summary>
    protected abstract Type[] ActorTypes { get; }

    /// <summary>How Marten keeps the actors, beyond the connection and the schema</summary>
    protected virtual void ConfigureMarten(StoreOptions marten)
    {
    }

    /// <summary>Settings for the actors beyond the slots every Marten specification host has (GH-6949: reloading)</summary>
    protected virtual void ConfigureActors(ActorOptions actors)
    {
    }

    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                var discovery = opts.Discovery.DisableConventionalDiscovery();
                foreach (var actorType in ActorTypes) discovery.IncludeType(actorType);

                // The specifications move the application's clock themselves
                opts.Services.ShareClock();

                // GH-7069. What the application logs while a specification runs is written out when it fails
                opts.Services.CaptureLogs();

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                    m.DisableNpgsqlLogging = true;
                    ConfigureMarten(m);
                }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = Schema);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues(Schema, 2));

                    // Only a specification's own "time passes" step delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();

                    ConfigureActors(actors);
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await Host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        BobcatClock.Reset();
        await Host.StopAsync();
        Host.Dispose();
    }
}

/// <summary>
///     The actor steps of <see cref="ActorSpec" />, for an application whose actors are kept by Marten, and for the
///     actors of a tenant. The words are the same; a tenant's steps say whose actor it is
/// </summary>
public abstract class MartenActorSpec(MartenActorSpecHost app) : ActorVocabulary(app.Host)
{
    protected readonly MartenActorSpecHost App = app;

    protected IDocumentStore theStore => App.Host.Services.GetRequiredService<IDocumentStore>();

    // These specifications wait for the row to read as expected, where ActorSpec's read it once
    protected override Task checkStatusAsync(Uri actor, string expected) =>
        SpecAssert.EventuallyAsync("status", () => statusOfAsync(actor), expected);

    private async Task sendForTenantAsync(object message, string tenant)
    {
        // Waits for everything the message caused, and fails the step when handling it failed
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c =>
            c.SendAsync(message, new DeliveryOptions { TenantId = tenant }).AsTask()));
    }

    // The answer counts every actor of the tenant, the ones other specifications left there included
    private async Task purgeAsync(string tenant)
    {
        var purged = await theRegistry.PurgeTenantAsync(tenant);
        SpecAssert.Fact(purged >= 1, $"the purge forgot at least one actor of tenant {tenant}. It forgot {purged}");
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("{message} has already been received for tenant {tenant}")]
    public Task GivenReceivedForTenant(object message, string tenant) => sendForTenantAsync(message, tenant);

    [Given("an operator has purged tenant {tenant}")]
    public Task GivenTenantPurged(string tenant) => purgeAsync(tenant);

    // ---- act -------------------------------------------------------------------------------

    [When("{message} is received for tenant {tenant}")]
    public Task WhenReceivedForTenant(object message, string tenant) => sendForTenantAsync(message, tenant);

    [When("an operator purges tenant {tenant}")]
    public Task WhenTenantPurged(string tenant) => purgeAsync(tenant);

    [When("an operator stops the {actorType} {id} of tenant {tenant}")]
    public async Task WhenStoppedForTenant(Type actorType, Guid id, string tenant)
    {
        // The stop goes through the actor's own mailbox, and is handled before this step is over
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var result = await theRegistry.StopAsync(UriOf(actorType, id, tenant));
            SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
        }));
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("the {actorType} {id} of tenant {tenant} has the identity actor://{alias}/{tenant}/{id}")]
    public async Task ThenIdentityForTenantIs(Type actorType, string alias, string tenant, Guid id)
    {
        var expected = $"actor://{alias}/{tenant}/{id}";
        SpecAssert.Check("identity", UriOf(actorType, id, tenant).ToString(), expected);
        SpecAssert.Fact(await theRegistry.FindAsync(new Uri(expected)) != null, $"the registry has an actor under {expected}");
    }

    [Then("the {actorType} {id} of tenant {tenant} is registered as {status}")]
    public Task ThenRegisteredForTenantAs(Type actorType, Guid id, string tenant, ActorStatus status) =>
        checkStatusAsync(UriOf(actorType, id, tenant), status.ToString());

    [Then("the {actorType} {id} of tenant {tenant} is not in the registry")]
    public Task ThenNotRegisteredForTenant(Type actorType, Guid id, string tenant) =>
        checkStatusAsync(UriOf(actorType, id, tenant), NotInTheRegistry);

    [Then("the {actorType} {id} of tenant {tenant} is held in memory")]
    public void ThenInMemoryForTenant(Type actorType, Guid id, string tenant) =>
        SpecAssert.Check("held in memory", isInMemory(actorType, id, tenant), true);

    [Then("the {actorType} {id} of tenant {tenant} is not held in memory")]
    public void ThenNotInMemoryForTenant(Type actorType, Guid id, string tenant) =>
        SpecAssert.Check("held in memory", isInMemory(actorType, id, tenant), false);

    [Then("the {actorType} {id} of tenant {tenant} has a {name} reminder")]
    public async Task ThenReminderForTenant(Type actorType, Guid id, string tenant, string name)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(actorType, id, tenant));
        SpecAssert.Fact(reminders.Any(x => x.Name == name), $"the actor has a reminder named '{name}'");
    }

    [Then("the {actorType} {id} of tenant {tenant} has no reminders")]
    public async Task ThenNoRemindersForTenant(Type actorType, Guid id, string tenant)
    {
        var reminders = await theRegistry.RemindersAsync(UriOf(actorType, id, tenant));
        SpecAssert.Check("reminders", reminders.Count, 0);
    }
}
