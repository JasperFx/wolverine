using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Npgsql;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// The actors of the lifecycle, registry and mailbox specifications. Like the device, each keeps what a specification
// asserts in its own stored state

public record ShipParcel([property: SagaIdentity] Guid ParcelId, string Destination);

public record ScanParcel([property: SagaIdentity] Guid ParcelId, string Location);

public record InspectParcel([property: SagaIdentity] Guid ParcelId);

public record RerouteParcel([property: SagaIdentity] Guid ParcelId, string Destination);

public record DeliverParcel([property: SagaIdentity] Guid ParcelId);

/// <summary>What a parcel tells its trail on every scan</summary>
public record ParcelScanned([property: SagaIdentity] Guid ParcelId, string Location);

/// <summary>What the trail is told when a scan arrives for a parcel that does not exist</summary>
public record UnknownParcelScanned([property: SagaIdentity] Guid ParcelId, string Location);

public class ParcelHasNoDestinationException() : Exception("A parcel needs a destination");

public class TruckBrokeDownException() : Exception("The truck broke down");

/// <summary>
///     One parcel. Only shipping it creates it. It keeps every scan in the order it handled them and tells its trail
///     about each one, and it is completed when it is delivered
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("parcel")]
public class Parcel : Actor
{
    public Guid Id { get; set; }
    public string Destination { get; set; } = "";
    public List<string> Scans { get; set; } = [];
    public List<string> Reroutes { get; set; } = [];
    public bool Inspected { get; set; }

    public static Parcel Start(ShipParcel command)
    {
        if (command.Destination.IsEmpty()) throw new ParcelHasNoDestinationException();

        return new Parcel { Id = command.ParcelId, Destination = command.Destination };
    }

    public ParcelScanned Handle(ScanParcel scan)
    {
        Scans.Add(scan.Location);
        return new ParcelScanned(Id, scan.Location);
    }

    // A scan for a parcel that does not exist: never shipped, or already delivered
    public static UnknownParcelScanned NotFound(ScanParcel scan) => new(scan.ParcelId, scan.Location);

    // Takes as long as customs holds the parcel
    public async Task Handle(InspectParcel command)
    {
        await Customs.ClearanceOf(Id);
        Inspected = true;
    }

    // Changes the parcel, and then the truck breaks down on the first attempt. The message is tried once more
    [RetryNow(typeof(TruckBrokeDownException), 50)]
    public void Handle(RerouteParcel command, Envelope envelope)
    {
        Destination = command.Destination;
        Reroutes.Add(command.Destination);

        if (envelope.Attempts <= 1) throw new TruckBrokeDownException();
    }

    public void Handle(DeliverParcel command) => MarkCompleted();
}

/// <summary>
///     The trail of one parcel, which outlives the parcel: it exists from the first thing it is told, and is how a
///     specification sees what a parcel handled after the parcel itself is gone
/// </summary>
[WolverineIgnore]
[Actor("parcel-trail")]
public class ParcelTrail : Actor
{
    public Guid Id { get; set; }
    public List<string> Scans { get; set; } = [];
    public List<string> ScansOfAnUnknownParcel { get; set; } = [];

    public void StartOrHandle(ParcelScanned scanned)
    {
        Id = scanned.ParcelId;
        Scans.Add(scanned.Location);
    }

    public void StartOrHandle(UnknownParcelScanned scanned)
    {
        Id = scanned.ParcelId;
        ScansOfAnUnknownParcel.Add(scanned.Location);
    }
}

/// <summary>
///     Where a specification holds a parcel's inspection for as long as it likes, to make one actor slow. Only a
///     control: nothing a specification asserts is kept here
/// </summary>
public static class Customs
{
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _holds = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _arrivals = new();

    private static TaskCompletionSource source() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Hold the parcel's inspection until <see cref="ReleaseAll" /></summary>
    public static void Hold(Guid parcel)
    {
        _holds[parcel] = source();
        _arrivals[parcel] = source();
    }

    /// <summary>Completes once the held parcel's inspection has started</summary>
    public static Task Arrival(Guid parcel) => _arrivals[parcel].Task;

    internal static Task ClearanceOf(Guid parcel)
    {
        if (!_holds.TryGetValue(parcel, out var hold)) return Task.CompletedTask;

        _arrivals[parcel].TrySetResult();
        return hold.Task;
    }

    public static void ReleaseAll()
    {
        foreach (var hold in _holds.Values) hold.TrySetResult();
        _holds.Clear();
    }
}

public record RegisterTruck([property: SagaIdentity] string Plate);

public record RetireTruck([property: SagaIdentity] string Plate);

/// <summary>One truck, known by its plate, so the registry specifications can list actors by readable ids</summary>
[WolverineIgnore]
[Actor("truck")]
public class Truck : Actor
{
    public string Id { get; set; } = null!;

    public static Truck Start(RegisterTruck command) => new() { Id = command.Plate };

    public void Handle(RetireTruck command) => MarkCompleted();
}

/// <summary>
///     The application of the registry, retention, declared actor and idle passivation specifications: the actors of
///     <see cref="ActorSpecHost" />, with completed trucks kept for 30 days and idle visitors passivated after 10
///     minutes
/// </summary>
public class LifecycleSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_lifecycle";

    /// <summary>
    ///     Trucks are known by fixed plates, and resetting the application's storage leaves the stored state of its
    ///     actors alone, so a specification about trucks first deletes the trucks an earlier one left behind
    /// </summary>
    public async Task ForgetTrucksAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = $"""
                               do $$ begin
                                   if to_regclass('{Schema}.truck_saga') is not null then
                                       delete from {Schema}.truck_saga;
                                   end if;
                               end $$;
                               """;
        await command.ExecuteNonQueryAsync();
    }

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ForActor<Truck>(x => x.KeepCompletedFor = 30.Days());
        actors.ForActor<Visitor>(x => x.IdleTimeout = 10.Minutes());
    }
}
