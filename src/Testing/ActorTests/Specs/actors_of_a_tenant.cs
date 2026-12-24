using ActorTests.Specs.Tenants;
using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("Actors of a tenant")]
public class actors_of_a_tenant(MeterSpecHost app) : MeterSpec(app), IClassFixture<MeterSpecHost>
{
    // Every specification has a meter of its own, under the same id in both tenants
    private readonly Guid theMeter = Guid.NewGuid();
    private const string acme = "acme";
    private const string globex = "globex";

    [BobcatSpec(Rule = "An actor that belongs to a tenant has the identity actor://{name}/{tenant}/{id}")]
    public async Task a_tenants_actor_is_known_by_its_name_its_tenant_and_its_id()
    {
        await WhenReceivedForTenant(new InstallMeter(theMeter), acme);

        await ThenIdentityForTenantIs(typeof(Meter), "meter", acme, theMeter);
        await ThenRegisteredForTenantAs(typeof(Meter), theMeter, acme, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "The same id in two different tenants is two different actors, each with its own state")]
    public async Task the_same_id_in_two_tenants_is_two_actors()
    {
        await GivenReceivedForTenant(new InstallMeter(theMeter), acme);
        await GivenReceivedForTenant(new InstallMeter(theMeter), globex);
        await GivenReceivedForTenant(new RecordUsage(theMeter, 5), acme);

        await WhenReceivedForTenant(new RecordUsage(theMeter, 7), globex);

        await ThenMeterHasRecorded(theMeter, acme, 5);
        await ThenMeterHasRecorded(theMeter, globex, 7);
        ThenInMemoryForTenant(typeof(Meter), theMeter, acme);
        ThenInMemoryForTenant(typeof(Meter), theMeter, globex);
    }

    [BobcatSpec(Rule = "Stopping a tenant's actor completes its state where that tenant's state is kept, and leaves the same id in another tenant alone")]
    public async Task stopping_a_tenants_actor_leaves_the_other_tenants_actor_alone()
    {
        await GivenReceivedForTenant(new InstallMeter(theMeter), acme);
        await GivenReceivedForTenant(new InstallMeter(theMeter), globex);
        await GivenReceivedForTenant(new RecordUsage(theMeter, 7), globex);

        await WhenStoppedForTenant(typeof(Meter), theMeter, acme);

        await ThenNotRegisteredForTenant(typeof(Meter), theMeter, acme);
        await ThenNoMeter(acme, theMeter);
        await ThenRegisteredForTenantAs(typeof(Meter), theMeter, globex, ActorStatus.Active);
        await ThenMeterHasRecorded(theMeter, globex, 7);
    }

    [BobcatSpec(Rule = "Purging a tenant forgets its actors: their registry rows, their reminders and the copies in memory. Their state is left where it is kept")]
    public async Task purging_a_tenant_forgets_its_actors_and_leaves_their_state()
    {
        await GivenReceivedForTenant(new InstallMeter(theMeter), acme);
        await GivenReceivedForTenant(new RecordUsage(theMeter, 5), acme);

        await WhenTenantPurged(acme);

        await ThenNotRegisteredForTenant(typeof(Meter), theMeter, acme);
        await ThenNoRemindersForTenant(typeof(Meter), theMeter, acme);
        ThenNotInMemoryForTenant(typeof(Meter), theMeter, acme);
        await ThenMeterHasRecorded(theMeter, acme, 5);
    }

    [BobcatSpec(Rule = "Purging a tenant leaves the actors of every other tenant alone")]
    public async Task purging_a_tenant_leaves_another_tenants_actors_alone()
    {
        await GivenReceivedForTenant(new InstallMeter(theMeter), acme);
        await GivenReceivedForTenant(new InstallMeter(theMeter), globex);

        await WhenTenantPurged(acme);

        await ThenRegisteredForTenantAs(typeof(Meter), theMeter, globex, ActorStatus.Active);
        await ThenReminderForTenant(typeof(Meter), theMeter, globex, "bill");
        ThenInMemoryForTenant(typeof(Meter), theMeter, globex);
    }

    [BobcatSpec(Rule = "A message that reaches a purged actor later loads it from its state and registers it again")]
    public async Task a_later_message_registers_a_purged_actor_again()
    {
        await GivenReceivedForTenant(new InstallMeter(theMeter), acme);
        await GivenReceivedForTenant(new RecordUsage(theMeter, 5), acme);
        await GivenTenantPurged(acme);

        await WhenReceivedForTenant(new RecordUsage(theMeter, 7), acme);

        await ThenMeterHasRecorded(theMeter, acme, 12);
        await ThenRegisteredForTenantAs(typeof(Meter), theMeter, acme, ActorStatus.Active);
        ThenInMemoryForTenant(typeof(Meter), theMeter, acme);

        // The purge took the reminder, and only the message that starts a meter sets it
        await ThenNoRemindersForTenant(typeof(Meter), theMeter, acme);
    }
}
