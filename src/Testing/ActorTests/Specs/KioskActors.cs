using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;

// GH-6957. A namespace of its own: the kiosk's lifecycle methods take services that only KioskSpecHost registers, so
// the kiosk is not one of the actors every specification host picks up
namespace ActorTests.Specs.Activation;

public record OpenKiosk([property: SagaIdentity] Guid KioskId);

/// <summary>Sells one item at the price on the price list. An item that is not on the list fails every attempt</summary>
public record SellItem([property: SagaIdentity] Guid KioskId, string Item);

public record CloseKiosk([property: SagaIdentity] Guid KioskId);

public class PriceListUnavailableException() : Exception("The price list could not be read");

public class NotOnThePriceListException(string item) : Exception($"There is no price for {item}");

/// <summary>Where a kiosk reads its prices from. A service, as a pricing API or a table of the database would be</summary>
public interface IPriceList
{
    Task<IReadOnlyDictionary<string, decimal>> ReadAsync(Guid kiosk, CancellationToken cancellation);
}

public class PriceList(KioskTrail trail) : IPriceList
{
    public async Task<IReadOnlyDictionary<string, decimal>> ReadAsync(Guid kiosk, CancellationToken cancellation)
    {
        // A specification can make this slow, or fail
        await trail.ReadingThePriceListAsync(kiosk, cancellation);

        return new Dictionary<string, decimal>
        {
            ["coffee"] = 3.50m,
            ["tea"] = 2.75m
        };
    }
}

/// <summary>
///     What each kiosk's lifecycle methods and handlers did, in the order they did it. A lifecycle method cannot write
///     to the kiosk's saved state, so this is where a specification reads what ran. It also lets a specification make a
///     kiosk's OnActivated or OnPassivating fail or wait
/// </summary>
public class KioskTrail
{
    public const string OnActivated = "OnActivated";
    public const string OnActivatedFailed = "OnActivated failed";
    public const string OnPassivating = "OnPassivating";
    public const string OnPassivatingFailed = "OnPassivating failed";

    private readonly ConcurrentDictionary<Guid, List<string>> _entries = new();
    private readonly ConcurrentDictionary<Guid, int> _unreadablePriceLists = new();
    private readonly ConcurrentDictionary<Guid, int> _slowPriceLists = new();
    private readonly ConcurrentDictionary<Guid, bool> _restocking = new();
    private readonly ConcurrentDictionary<Guid, bool> _failingPassivations = new();
    private readonly ConcurrentDictionary<Guid, Hold> _heldPassivations = new();

    private sealed class Hold
    {
        public readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiting;
    }

    public void Note(Guid kiosk, string what)
    {
        var entries = _entries.GetOrAdd(kiosk, _ => []);
        lock (entries) entries.Add(what);
    }

    public string[] Of(Guid kiosk)
    {
        if (!_entries.TryGetValue(kiosk, out var entries)) return [];
        lock (entries) return entries.ToArray();
    }

    /// <summary>The price list cannot be read the next few times this kiosk asks for it</summary>
    public void PriceListCannotBeRead(Guid kiosk, int times) => _unreadablePriceLists[kiosk] = times;

    public void PriceListIsSlow(Guid kiosk, int milliseconds) => _slowPriceLists[kiosk] = milliseconds;

    /// <summary>From now on this kiosk's OnActivated also changes a member that is saved</summary>
    public void RestockOnActivation(Guid kiosk) => _restocking[kiosk] = true;

    public void FailPassivations(Guid kiosk) => _failingPassivations[kiosk] = true;

    /// <summary>This kiosk's OnPassivating waits until <see cref="ReleasePassivation" /></summary>
    public void HoldPassivations(Guid kiosk) => _heldPassivations[kiosk] = new Hold();

    public int WaitingInPassivation(Guid kiosk) =>
        _heldPassivations.TryGetValue(kiosk, out var hold) ? Volatile.Read(ref hold.Waiting) : 0;

    public void ReleasePassivation(Guid kiosk)
    {
        if (_heldPassivations.TryRemove(kiosk, out var hold)) hold.Released.TrySetResult();
    }

    internal async Task ReadingThePriceListAsync(Guid kiosk, CancellationToken cancellation)
    {
        if (_slowPriceLists.TryGetValue(kiosk, out var milliseconds)) await Task.Delay(milliseconds, cancellation);

        if (_unreadablePriceLists.TryGetValue(kiosk, out var remaining) && remaining > 0)
        {
            _unreadablePriceLists[kiosk] = remaining - 1;
            Note(kiosk, OnActivatedFailed);
            throw new PriceListUnavailableException();
        }
    }

    /// <summary>Called by the kiosk as its OnActivated ends</summary>
    public void Activated(Kiosk kiosk)
    {
        // What a careless OnActivated might do: change a member that is saved
        if (_restocking.ContainsKey(kiosk.Id)) kiosk.Restocks++;

        Note(kiosk.Id, OnActivated);
    }

    /// <summary>Called by the kiosk from its OnPassivating</summary>
    public async Task PassivatingAsync(Guid kiosk, CancellationToken cancellation)
    {
        if (_heldPassivations.TryGetValue(kiosk, out var hold))
        {
            Interlocked.Increment(ref hold.Waiting);
            await hold.Released.Task.WaitAsync(cancellation);
        }

        if (_failingPassivations.ContainsKey(kiosk))
        {
            Note(kiosk, OnPassivatingFailed);
            throw new InvalidOperationException("The kiosk's display would not switch off");
        }

        Note(kiosk, OnPassivating);
    }
}

/// <summary>
///     One kiosk. It keeps what it sold and what it took. The price list is not part of its state: the kiosk reads it
///     when it comes into memory, and keeps it only for as long as it stays there
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("kiosk")]
public class Kiosk : Actor
{
    public Guid Id { get; set; }
    public List<string> Sold { get; set; } = [];
    public decimal Takings { get; set; }
    public int Restocks { get; set; }

    // Not saved with the kiosk's state: a private field is never serialized
    private IReadOnlyDictionary<string, decimal>? _prices;

    public static Kiosk Start(OpenKiosk command) => new() { Id = command.KioskId };

    // Runs each time a copy of the kiosk comes into memory, before the next message that copy handles.
    // Its parameters are services, as a handler's are
    public async Task OnActivatedAsync(IPriceList prices, KioskTrail trail, CancellationToken cancellation)
    {
        _prices = await prices.ReadAsync(Id, cancellation);
        trail.Activated(this);
    }

    [RetryNow(typeof(PriceListUnavailableException), 50)]
    public void Handle(SellItem command, KioskTrail trail)
    {
        // OnActivated has run on this copy by now, so the prices are there
        if (!_prices!.TryGetValue(command.Item, out var price)) throw new NotOnThePriceListException(command.Item);

        Sold.Add(command.Item);
        Takings += price;
        trail.Note(Id, $"sold {command.Item}");
    }

    public void Handle(CloseKiosk command) => MarkCompleted();

    // Runs when the kiosk leaves memory in an orderly way. Best effort: never after a crash or a failed message
    public async Task OnPassivatingAsync(KioskTrail trail, CancellationToken cancellation)
    {
        await trail.PassivatingAsync(Id, cancellation);
        _prices = null;
    }
}

/// <summary>
///     GH-6957. The application of <see cref="ActorSpecHost" /> with the kiosk, whose lifecycle methods take the price
///     list and the trail as services. Kiosks are passivated after 10 minutes idle
/// </summary>
public class KioskSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_kiosk";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ForActor<Kiosk>(x => x.IdleTimeout = 10.Minutes());
    }

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Kiosk>();
        opts.AddSagaType<Kiosk>();

        opts.Services.AddSingleton<IPriceList, PriceList>();
        opts.Services.AddSingleton<KioskTrail>();
    }
}

/// <summary>
///     GH-6957. The kiosks on one slot that keeps at most two actors in memory, and an OnPassivating that is given one
///     second
/// </summary>
public class KioskLimitSpecHost : KioskSpecHost
{
    public const int Limit = 2;

    protected override string Schema => "actor_specs_kiosk_limit";

    protected override int Slots => 1;

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.MaxLoadedActorsPerSlot = Limit;
        actors.OnPassivatingTimeout = 1.Seconds();
    }
}
