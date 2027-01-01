using Npgsql;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Postgresql.Transport;

internal class TenantedPostgresqlQueue : Endpoint, IDatabaseBackedEndpoint
{
    private readonly PostgresqlQueue _parent;
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _databaseName;
    private readonly Wolverine.Persistence.Durability.IMessageStore? _store;
    private PostgresqlQueueSender _sender = null!;

    /// <param name="store">
    ///     GH-7163. The message store of the database this endpoint listens to, whose inbox holds its rows
    /// </param>
    public TenantedPostgresqlQueue(PostgresqlQueue parent, NpgsqlDataSource dataSource, string databaseName,
        Wolverine.Persistence.Durability.IMessageStore? store = null) : base(PostgresqlQueue.ToUri(parent.Name, databaseName), EndpointRole.Application)
    {
        _parent = parent;
        _dataSource = dataSource;
        _databaseName = databaseName;
        _store = store;
        BrokerRole = "queue";

        mirrorListenerSettings(parent);
    }

    /// <summary>
    /// GH-7163. This endpoint listens to one database for its queue, so it listens the way the queue was configured to.
    /// It used to keep an endpoint's defaults: buffered rather than durable, competing consumers rather than exclusive,
    /// and the default parallelism under ListenWithStrictOrdering(). As a durable single node listener it recovers the
    /// inbox rows at its own address on the node that runs it, which the durability agent leaves to it
    /// </summary>
    private void mirrorListenerSettings(PostgresqlQueue parent)
    {
        Mode = parent.Mode;
        ListenerScope = parent.ListenerScope;
        MaxDegreeOfParallelism = parent.MaxDegreeOfParallelism;
        BufferingLimits = parent.BufferingLimits;
        MessageType = parent.MessageType;
        TelemetryEnabled = parent.TelemetryEnabled;
        if (parent.DefaultSerializer != null) DefaultSerializer = parent.DefaultSerializer;
    }

    protected override bool supportsMode(EndpointMode mode)
    {
        return mode == EndpointMode.Durable || mode == EndpointMode.BufferedInMemory;
    }

    /// <summary>
    /// GH-7163. This endpoint's rows are only ever in the inbox of the database it listens to, so its own inbox recovery
    /// looks there and nowhere else. Sweeping every store would cost each of N tenant listeners N queries per pass. The
    /// database can be reached under another store name than this endpoint's (a tenant sharing the main database), so a
    /// store counts as this endpoint's by the database it points at, too
    /// </summary>
    internal override IReadOnlyList<Uri> InboxAddressesIn(Wolverine.Persistence.Durability.IMessageStore store)
    {
        if (store.Name == _databaseName) return [Uri];
        if (_store != null && store.Uri == _store.Uri) return [Uri];
        return [];
    }

    public override async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        _sender = new PostgresqlQueueSender(_parent, _dataSource, _databaseName,
            runtime.LoggerFactory.CreateLogger<PostgresqlQueueSender>());
        var listener = new PostgresqlQueueListener(_parent, runtime, receiver, _dataSource, _databaseName);
        await listener.StartAsync();
        return listener;
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        throw new NotSupportedException();
    }

    public Task ScheduleRetryAsync(Envelope envelope, CancellationToken cancellation)
    {
        return _sender.ScheduleRetryAsync(envelope, cancellation);
    }

    /// <summary>
    /// Cheap connectivity ping against the per-tenant database. Used by
    /// <see cref="StickyPostgresqlQueueListenerAgent.CheckHealthAsync"/> to surface
    /// per-tenant DB reachability as a health signal.
    /// </summary>
    internal async Task PingDatabaseAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            await cmd.ExecuteScalarAsync(cancellationToken);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    /// <summary>
    /// Returns the row count of the parent queue table on this tenant's database. Used
    /// by <see cref="StickyPostgresqlQueueListenerAgent.CheckHealthAsync"/> to surface
    /// per-tenant queue depth as a health signal.
    /// </summary>
    internal async Task<long> GetQueueDepthAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select count(*) from {_parent.QueueTable.Identifier}";
            var raw = await cmd.ExecuteScalarAsync(cancellationToken);
            return raw switch
            {
                long l => l,
                int i => i,
                _ => Convert.ToInt64(raw)
            };
        }
        finally
        {
            await conn.CloseAsync();
        }
    }
}
