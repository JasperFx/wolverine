using Bobcat;
using JasperFx;
using JasperFx.Core;
using Marten;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

// A namespace of its own: ActorSpecHost takes every actor in ActorTests.Specs into one table for every tenant, and a
// meter is kept by Marten, where each tenant has its own documents
namespace ActorTests.Specs.Tenants;

public record InstallMeter([property: SagaIdentity] Guid MeterId);

public record RecordUsage([property: SagaIdentity] Guid MeterId, int Kwh);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class BillMeter;

/// <summary>
///     One electricity meter of one tenant. It adds up the usage it is sent, and is billed every 30 days
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("meter")]
// IRevisioned: Marten checks the revision (the Version every saga has), so a stale copy cannot overwrite a newer one
public class Meter : Actor, IRevisioned
{
    public Guid Id { get; set; }

    public int Kwh { get; set; }
    public int Bills { get; set; }

    public static Meter Start(InstallMeter command)
    {
        var meter = new Meter { Id = command.MeterId };
        meter.ScheduleReminder("bill", new BillMeter(), 30.Days());
        return meter;
    }

    public void Handle(RecordUsage command) => Kwh += command.Kwh;

    public void Handle(BillMeter reminder) => Bills++;
}

/// <summary>
///     The application of the tenant specifications: meters kept as Marten documents, every tenant's in one table
///     and told apart by their tenant id
/// </summary>
public class MeterSpecHost : MartenActorSpecHost
{
    protected override string Schema => "actor_specs_meters";

    protected override Type[] ActorTypes => [typeof(Meter)];

    protected override void ConfigureMarten(StoreOptions marten) => marten.Policies.AllDocumentsAreMultiTenanted();
}

/// <summary>The steps about a tenant's meter</summary>
public abstract class MeterSpec(MeterSpecHost app) : MartenActorSpec(app)
{
    private async Task<Meter?> storedMeterAsync(Guid id, string tenant)
    {
        await using var session = theStore.QuerySession(tenant);
        return await session.LoadAsync<Meter>(id);
    }

    [Then("the meter {id} of tenant {tenant} has recorded {kwh} kWh")]
    public async Task ThenMeterHasRecorded(Guid id, string tenant, int kwh)
    {
        var meter = await storedMeterAsync(id, tenant);
        SpecAssert.Fact(meter != null, $"tenant {tenant} has the state of the meter");
        if (meter != null) SpecAssert.Check("kWh", meter.Kwh, kwh);
    }

    private Meter? _read;

    [When("the state of the meter {id} of tenant {tenant} is read through the registry")]
    public async Task WhenMeterStateRead(Guid id, string tenant) => _read = await theRegistry.StateAsync<Meter>(id, tenant);

    [Then("the answer is a meter that has recorded {kwh} kWh")]
    public void ThenTheAnswerSays(int kwh) => SpecAssert.Check("kWh", _read?.Kwh.ToString() ?? "(no meter)", kwh.ToString());

    [Then("tenant {tenant} has no state for the meter {id}")]
    public Task ThenNoMeter(string tenant, Guid id) =>
        SpecAssert.EventuallyAsync("stored", async () => await storedMeterAsync(id, tenant) != null, false);
}
