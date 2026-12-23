namespace Wolverine;

public sealed partial class WolverineOptions
{
    /// <summary>
    /// True once <see cref="RestoreV6Defaults"/> has been called. Extension packages
    /// (Wolverine.Http, the transports, the message stores) whose 7.0 default flips
    /// live outside <see cref="WolverineOptions"/> read this flag to decide which
    /// default to apply.
    ///
    /// <para><b>Contract for anything that flips a default in 7.x:</b> users call
    /// <see cref="RestoreV6Defaults"/> at the top of <c>UseWolverine</c>, usually before
    /// <c>UseRabbitMq()</c>, <c>AddWolverineHttp()</c> or a message store is configured.
    /// So read this flag when the default is resolved (at startup or compile time, or
    /// through a nullable "not set by the user" value), never in a constructor or at
    /// the moment the extension is registered. An explicit setting by the user always
    /// wins over both the 7.0 default and the restored 6.x value.</para>
    /// </summary>
    public bool V6DefaultsRestored { get; private set; }

    /// <summary>
    /// Restore every runtime default that changed between Wolverine 6.x and 7.0 back
    /// to its Wolverine 6.x value. Use this on upgrade when you want Wolverine 7's API
    /// surface, target frameworks and bug fixes without also taking its new runtime
    /// defaults, then opt into each new default at your own pace. It is meant as a
    /// temporary migration step.
    ///
    /// <para>Call it once, near the top of your <c>UseWolverine</c> lambda:</para>
    /// <code>
    ///   builder.Host.UseWolverine(opts =>
    ///   {
    ///       opts.RestoreV6Defaults();
    ///       // … the rest of your configuration
    ///   });
    /// </code>
    ///
    /// <para>Settings you make explicitly, before or after this call, always win.</para>
    ///
    /// <para>This replaces <c>RestoreV5Defaults()</c>, which was removed in 7.0. 6.0's
    /// <see cref="ServiceLocationPolicy.NotAllowed"/> default is the 6.x value, so this
    /// method leaves it alone.</para>
    ///
    /// <para>Every default flipped in 7.x must be restored here (or, for a setting in
    /// an extension package, honour <see cref="V6DefaultsRestored"/>) and must get a
    /// row in the 7.0 defaults table of the
    /// <see href="https://wolverinefx.net/guide/migration.html">migration guide</see>.
    /// <c>CoreTests.restore_v6_defaults_tests</c> cross-checks that table.</para>
    /// </summary>
    public void RestoreV6Defaults()
    {
        V6DefaultsRestored = true;

        // GH-5194: no deduplication tables (MessageDeduplicationMode.None) and no deduplicated responses
        Durability.RestoreV6DeduplicationDefaults();

        // GH-5193: 7.0 always creates the inbox/outbox timestamp columns, the outbox stale index and
        // wolverine_nodes.load_factor. Restored as the 6.x layout, each column only exists when its setting is
        // on and the index is not created. Resolved through the flag so an explicit setting still wins.
        Durability.V6DefaultsRestored = true;

        // GH-5200: two more core defaults read the flags set above when they are resolved, so an explicit setting
        // still wins: Durability.CompressAgentCommands (on in 7.0) and GroupByGroupId() for a batch whose element
        // type is in a partitioned topology (resolved at startup). The in-memory idempotency guard on NativeAck
        // endpoints stays opt-in in 7.0 (see Endpoint.Compile()).

        // GH-5201: three transport defaults read V6DefaultsRestored when the transport starts: SQS
        // ExtendVisibilityWhileHandling, Kafka idempotent producers and RabbitMQ DrainWaitForPrefetch.

        // GH-5139: nothing to assign. 7.0 kept 6.x's inbox identity, the envelope id alone
        // (DurabilitySettings.MessageIdentity defaults to MessageIdentity.IdOnly, #5938), so there is no 6.x default
        // to put back. IdAndDestination stays an explicit opt-in.

        // GH-5192 / GH-5511: new database queue tables get deterministic ordering, and SQL Server's throughput layout,
        // in 7.0. Each database transport (PostgreSQL, SQL Server, MySQL, Oracle, SQLite) reads V6DefaultsRestored when
        // it starts, before its first queue table is built, so an explicit setting still wins and an existing table is
        // never rebuilt by the default either way.

        // GH-5520: 7.0 relays the authenticated user name (EnableRelayOfUserName) by default. Nothing to assign: the
        // getter reads V6DefaultsRestored, so an explicit setting still wins. Wolverine.Http's
        // RejectUnparseableHeaderValues and automatic FluentValidation ProblemDetails read the flag when the
        // endpoints are mapped, and so does GH-5976's RejectNullRequestBodies. So does GH-6291's OpenApiNaming, which puts
        // back the generated file names as the OpenAPI operationId, summary and description.

        // GH-5523: in the Production profile a Wolverine host uses TypeLoadMode.Static with AssertAllPreGeneratedTypesExist in
        // 7.0, 6.x JasperFx's Dynamic without the assertion. Nothing to assign: the JasperFxOptions post-configuration
        // registered by UseWolverine() (ResolveProductionCodeGeneration) reads V6DefaultsRestored, so an explicit setting
        // still wins.

        // GH-5519: three durability defaults read Durability.V6DefaultsRestored, set above, when they are resolved, so an
        // explicit setting still wins:
        // - Durability.AlwaysMakeScheduledMessagesDurable (on in 7.0; changes nothing without a message store)
        // - Durability.DeadLetterQueueExpirationEnabled (on in 7.0)
        // - Durability.InboxStaleTime / OutboxStaleTime (1 hour in 7.0 outside ServerlessWithOutbox, null in 6.x)
        // GH-6176: Durability.EnableInboxPartitioning was a fourth until 7.0.0-rc.5. It is off again, as in 6.x, so
        // there is nothing to restore.

        // GH-6002: a scheduled job poll drains due messages batch after batch in 7.0 (Durability.ScheduledJobMaxBatchesPerPoll,
        // 100), one batch per poll in 6.x. Nothing to assign: the getter reads Durability.V6DefaultsRestored, set above, so
        // an explicit setting still wins.

        // GH-6779: outbox recovery drains a destination page after page in 7.3 (Durability.OutboxRecoveryMaxPagesPerPass, 100),
        // one page per pass in 6.x. Nothing to assign: the getter reads Durability.V6DefaultsRestored, set above, so an
        // explicit setting still wins. Durability.InboxRecoveryMaxPagesPerPass (1,000 in 7.3) reads 6.x's value too: no
        // page limit for the relational stores and single node listeners, one page per pass for RavenDB and CosmosDB
        // (DocumentStoreInboxRecoveryMaxPagesPerPass).

        // GH-6894: under ServerlessWithOutbox the relational stores create the inbox stale index in 7.4
        // (Durability.ProvisionInboxStaleTimeIndex; false in every other mode), and 6.x had no such index. Nothing to
        // assign: the getter reads Durability.V6DefaultsRestored, set above, so an explicit setting still wins. Turning
        // it off never drops an index that already exists.

        // Add one line here for each core default 7.x flips, a row to the 7.0 defaults
        // table in docs/guide/migration.md and an entry to restore_v6_defaults_tests.
        // Defaults owned by extension packages read V6DefaultsRestored instead.
    }
}
