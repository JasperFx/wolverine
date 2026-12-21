using JasperFx;
using JasperFx.CodeGeneration;
using Wolverine.Configuration;
using Wolverine.Persistence;

namespace Wolverine.Attributes;

/// <summary>
/// GH-4180. Opt this message handler, HTTP endpoint, or gRPC method into <b>logical</b> message
/// deduplication: Wolverine resolves an application-supplied id and refuses to execute a second
/// time for the same id inside <see cref="DurabilitySettings.DeduplicationWindow" />, or inside
/// <see cref="WindowInSeconds" /> when that is set.
///
/// <para>
/// This is a different question from Wolverine's built-in idempotency, which keys on
/// <see cref="Envelope.Id" /> and therefore identifies one <i>delivery</i>. Logical deduplication
/// identifies one <i>intent</i> — "rebuild projection X for tonight's 03:00 run" — and so survives
/// an operator double-clicking, a console republishing, or an agent pre-publishing an occurrence
/// that later arrives again on its own.
/// </para>
///
/// <para>
/// Requires <c>opts.Durability.MessageDeduplicationMode</c>, which provisions the backing
/// storage. Without it the chain throws at its first message or request, rather than silently letting
/// every duplicate through, and a message handler also logs a warning at startup.
/// </para>
/// </summary>
/// <example>
/// <code>
/// // Message handler: uses Envelope.DeduplicationId, set by the publisher through DeliveryOptions
/// [Deduplicated]
/// public static void Handle(RebuildProjection command) { }
///
/// // HTTP endpoint: uses the conventional "Idempotency-Key" request header
/// [Deduplicated]
/// [WolverinePost("/schedules/{scheduleId}/occurrences")]
/// public static async Task&lt;IResult&gt; Post(ScheduleOccurrence body) { }
///
/// // Derive the id from the message or request body instead
/// [Deduplicated(ValueSource.InputMember, nameof(ScheduleOccurrence.OccurrenceKey))]
/// public static void Handle(ScheduleOccurrence command) { }
///
/// // Claim the id for ten minutes rather than the host-wide window
/// [Deduplicated(WindowInSeconds = 600)]
/// public static void Handle(DeviceStateChanged message) { }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class DeduplicatedAttribute : ModifyChainAttribute
{
    public DeduplicatedAttribute()
    {
    }

    /// <param name="key">
    /// The header name — or, with an explicit <see cref="Source" />, the member / route / query key —
    /// holding the logical id.
    /// </param>
    public DeduplicatedAttribute(string key)
    {
        Key = key;
        Source = ValueSource.Header;
    }

    public DeduplicatedAttribute(ValueSource source, string key)
    {
        Source = source;
        Key = key;
    }

    /// <summary>
    /// Where the logical id comes from. Defaults to this chain type's natural source:
    /// <see cref="Envelope.DeduplicationId" /> for message handlers, and the
    /// <see cref="DeduplicationRequirement.DefaultHeaderName" /> header for HTTP and gRPC.
    /// </summary>
    public ValueSource Source { get; set; } = ValueSource.Anything;

    /// <summary>
    /// The header / member / route key holding the logical id. Ignored when <see cref="Source" /> is
    /// left at <see cref="ValueSource.Anything" />.
    /// </summary>
    public string? Key { get; set; }

    /// <summary>
    /// Must the id be present? Defaults to <see langword="true" />; see
    /// <see cref="DeduplicationRequirement.Required" /> for why the strict reading is the safe default.
    /// </summary>
    public bool Required { get; set; } = true;

    /// <summary>
    /// HTTP endpoints only: the status code for an already-claimed id. Default 409 Conflict; use 200 or
    /// 204 where a replayed request is benign. See <see cref="DeduplicationRequirement.DuplicateStatusCode" />.
    /// </summary>
    public int DuplicateStatusCode
    {
        get => _duplicateStatusCode ?? DeduplicationRequirement.DefaultDuplicateStatusCode;
        set => _duplicateStatusCode = value;
    }

    // Null until somebody actually writes DuplicateStatusCode on the attribute. Kept so an endpoint
    // that said nothing can inherit WolverineHttpOptions.DefaultDuplicateStatusCode while one that
    // asked for 409 explicitly keeps it even when the application default is something else.
    private int? _duplicateStatusCode;

    /// <summary>Claim lifetime in seconds; 0 uses <see cref="DurabilitySettings.DeduplicationWindow" />.</summary>
    public int WindowInSeconds { get; set; }

    /// <summary>
    /// GH-6809. The <see cref="LeaseInSeconds" /> that turns the lease off for this method, even when
    /// <see cref="DurabilitySettings.DeduplicationLease" /> is set.
    /// </summary>
    public const int NoLease = -1;

    /// <summary>
    /// GH-6809. gRPC methods only. Claim the key with a lease of this many seconds while the call runs, and extend the
    /// claim to the deduplication window once the call succeeds, so that a process killed mid-call strands the key
    /// only until the lease runs out rather than for the whole window. 0, the default, uses
    /// <see cref="DurabilitySettings.DeduplicationLease" />, which is off unless set; <see cref="NoLease" /> turns the
    /// lease off for this method. See <see cref="DurabilitySettings.DeduplicationLease" /> for how to size it.
    /// Message handlers and HTTP endpoints ignore it.
    /// </summary>
    public int LeaseInSeconds { get; set; }

    public override void Modify(IChain chain, GenerationRules rules, IServiceContainer container)
    {
        // Records the intent only. The frames are woven later, from ApplyDeduplication(), because the
        // shape of what gets woven depends on IChain.IsTransactional -- and that is not settled until
        // the persistence providers' policies have run, well after attributes are applied.
        var (lease, leaseDisabled) = LeaseFor(chain.Description);
        chain.Deduplication = new DeduplicationRequirement
        {
            Source = Source,
            Key = Key,
            Required = Required,
            ExplicitDuplicateStatusCode = _duplicateStatusCode,
            Window = WindowFor(chain.Description),
            Lease = lease,
            LeaseDisabled = leaseDisabled
        };
    }

    /// <summary>
    /// <see cref="WindowInSeconds" /> as the requirement carries it: null for the host-wide window. Shared with
    /// Wolverine.Grpc, which reads this attribute per RPC method rather than through <see cref="Modify" />.
    /// </summary>
    internal TimeSpan? WindowFor(string chainDescription)
    {
        if (WindowInSeconds < 0)
        {
            throw new InvalidOperationException(
                $"[Deduplicated(WindowInSeconds = {WindowInSeconds})] on {chainDescription} must be zero (the host-wide window) or positive");
        }

        return WindowInSeconds == 0 ? null : TimeSpan.FromSeconds(WindowInSeconds);
    }

    /// <summary>
    /// GH-6809. <see cref="LeaseInSeconds" /> as the requirement carries it: the lease, or null for the host-wide
    /// <see cref="DurabilitySettings.DeduplicationLease" />, and whether this method turned the lease off. Read by
    /// Wolverine.Grpc per RPC method.
    /// </summary>
    internal (TimeSpan? Lease, bool LeaseDisabled) LeaseFor(string chainDescription)
    {
        return LeaseInSeconds switch
        {
            0 => (null, false),
            NoLease => (null, true),
            > 0 => (TimeSpan.FromSeconds(LeaseInSeconds), false),
            _ => throw new InvalidOperationException(
                $"[Deduplicated(LeaseInSeconds = {LeaseInSeconds})] on {chainDescription} must be zero (the host-wide lease), positive, or DeduplicatedAttribute.NoLease")
        };
    }
}
