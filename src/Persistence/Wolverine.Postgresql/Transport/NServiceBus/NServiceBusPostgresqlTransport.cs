using JasperFx.Core;
using Spectre.Console;
using Wolverine.Configuration;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Transports;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;

namespace Wolverine.Postgresql.Transport.NServiceBus;

/// <summary>
/// A Wolverine transport that reads and writes the PostgreSQL queue tables owned by an
/// NServiceBus endpoint, enabling bidirectional interop with NServiceBus over its
/// documented PostgreSQL transport contract. Requires Wolverine itself to be using
/// PostgreSQL backed message persistence (for the durable inbox/outbox); only the foreign
/// queue tables belong to NServiceBus.
/// </summary>
public class NServiceBusPostgresqlTransport : BrokerTransport<NServiceBusPostgresqlQueue>
{
    public const string ProtocolName = "nservicebus-postgresql";

    public NServiceBusPostgresqlTransport() : base(ProtocolName, "NServiceBus PostgreSQL Interop", [ProtocolName])
    {
        Queues = new LightweightCache<string, NServiceBusPostgresqlQueue>(name => new NServiceBusPostgresqlQueue(name, this));

        // NServiceBus owns its own tables; do not provision them by default.
        AutoProvision = false;
    }

    public LightweightCache<string, NServiceBusPostgresqlQueue> Queues { get; }

    /// <summary>
    /// Schema name for the NServiceBus queue tables. Defaults to "public", matching the
    /// NServiceBus PostgreSQL transport default.
    /// </summary>
    public string SchemaName { get; set; } = "public";

    public override Uri ResourceUri => new("nservicebus-postgresql-transport://");

    protected override IEnumerable<NServiceBusPostgresqlQueue> endpoints()
    {
        return Queues;
    }

    protected override IEnumerable<Endpoint> explicitEndpoints()
    {
        return Queues;
    }

    // NServiceBus queue/table names are matched verbatim against the foreign endpoint name.
    public override string SanitizeIdentifier(string identifier)
    {
        return identifier;
    }

    /// <summary>
    ///     GH-5814. Resolves a queue by the name its Uri was built from, with its case. <c>Uri.Host</c> is lowercased
    ///     by <see cref="System.Uri" />, and a PostgreSQL quoted table name is case-sensitive, so a reply to an
    ///     NServiceBus endpoint called <c>Sales.Endpoint</c> used to be written to a <c>sales.endpoint</c> table.
    /// </summary>
    protected override NServiceBusPostgresqlQueue findEndpointByUri(Uri uri)
    {
        return CaseSensitiveQueueLookup.Find(Queues, uri, x => x.Name);
    }

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        if (runtime.Storage is PostgresqlMessageStore store)
        {
            Store = store;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt && mt.Main is PostgresqlMessageStore s)
        {
            Store = s;
        }
        else
        {
            throw new InvalidOperationException(
                "The NServiceBus PostgreSQL interop transport can only be used if Wolverine's message persistence is also PostgreSQL backed");
        }

        // de facto environment test
        await using var conn = await Store.NpgsqlDataSource.OpenConnectionAsync();
        await conn.CloseAsync();
    }

    internal PostgresqlMessageStore Store { get; set; } = null!;

    /// <summary>
    /// Resolve the PostgreSQL connection string used for the NServiceBus queue tables. Works
    /// before <see cref="ConnectAsync"/> has run (e.g. from the Weasel command line) by falling
    /// back to the PostgreSQL message store registered for Wolverine's own persistence.
    /// </summary>
    internal string ResolveConnectionString(IWolverineRuntime runtime)
    {
        var store = ResolveStore(runtime);
        return store.Settings.ConnectionString ?? store.NpgsqlDataSource.ConnectionString;
    }

    /// <summary>
    /// The PostgreSQL message store that holds the NServiceBus queue tables, resolved like
    /// <see cref="ResolveConnectionString"/>
    /// </summary>
    internal PostgresqlMessageStore ResolveStore(IWolverineRuntime runtime)
    {
        if (Store is not null)
        {
            return Store;
        }

        if (runtime.Storage is PostgresqlMessageStore store)
        {
            return store;
        }

        if (runtime.Storage is MultiTenantedMessageStore mt && mt.Main is PostgresqlMessageStore s)
        {
            return s;
        }

        throw new InvalidOperationException(
            "The NServiceBus PostgreSQL interop transport requires PostgreSQL backed message persistence");
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("NServiceBus Queue");
        yield return new PropertyColumn("Count", Justify.Right);
    }
}
