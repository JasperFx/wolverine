using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;
using Xunit;

namespace PostgresqlTests.Bugs;

/// <summary>
/// GH-6931, the root cause behind #6966. A retry scheduled by a native-ack or inline listener is parked in the inbox at
/// the address of the queue it came from. When the scheduled poller promoted one and found no listener circuit for that
/// address, it gave the envelope to the queue's sending agent. That agent has no outbox: the inbox row was deleted behind
/// a send that failed, and the message was in no table at all. #6966 closed the window at startup for the node-wide
/// poller; these cover what it left open. A listener of this node that is not running when the retry comes due now has
/// its rows released to any node, still Incoming, and inbox recovery runs them once the listener is accepting.
/// </summary>
[Collection("Postgresql")]
public class Bug_6931_due_retry_for_a_listener_that_is_not_running : IAsyncLifetime
{
    private readonly string theSchema = $"gh6931_{Guid.NewGuid().ToString("N")[..8]}";
    private readonly List<IHost> _hosts = [];
    private readonly List<(RefusingTransport Transport, Task<IHost> Starting)> _starting = [];
    private string? _tenantConnectionString;

    public async ValueTask InitializeAsync()
    {
        Gh6931RetryHandler.Reset();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(theSchema);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (transport, starting) in _starting)
        {
            transport.Initialized.TrySetResult();
            try
            {
                _hosts.Add(await starting);
            }
            catch (Exception)
            {
                // Reported by the test itself
            }
        }

        foreach (var host in _hosts.Distinct())
        {
            await host.StopAsync();
            host.Dispose();
        }

        foreach (var connectionString in new[] { Servers.PostgresConnectionString, _tenantConnectionString })
        {
            if (connectionString == null) continue;

            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await conn.DropSchemaAsync(theSchema);
        }
    }

    [Theory]
    [InlineData(DurabilityMode.Solo, EndpointMode.NativeAck)]
    [InlineData(DurabilityMode.Solo, EndpointMode.Inline)]
    [InlineData(DurabilityMode.Balanced, EndpointMode.NativeAck)]
    public async Task a_due_retry_for_a_listener_whose_start_failed_is_released_rather_than_sent(DurabilityMode mode,
        EndpointMode listenerMode)
    {
        var transport = new RefusingTransport(listenerMode);
        var host = await startHostAsync(transport, mode, Servers.PostgresConnectionString);
        _hosts.Add(host);
        var runtime = host.GetRuntime();

        // A listener this node is configured with, whose start failed: no circuit is registered for it
        var queue = (RefusingQueue)transport.GetOrCreateEndpoint(RefusingTransport.QueueUri);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            runtime.Endpoints.StartListenerAsync(queue, TestContext.Current.CancellationToken));
        runtime.Endpoints.FindListenerCircuit(RefusingTransport.QueueUri).ShouldBeNull();

        var message = new Gh6931RetryMessage(Guid.NewGuid());
        var envelopeId = await parkDueRetryAsync(runtime.Storage.Inbox, runtime, message);

        // Promoted by the poller (Scheduled -> Incoming, owned by this node), then released back to any node
        var row = await waitForRowAsync(Servers.PostgresConnectionString, envelopeId,
            r => r is { Status: "Incoming" } && r.OwnerId == TransportConstants.AnyNode, 30.Seconds());

        row.ShouldNotBeNull(
            "The promoted retry should still be in the inbox, Incoming and released to any node. If it is gone, it was handed to the queue's sending agent and its row deleted behind a send that failed");
        transport.Queue.SendAttempts.ShouldBe(0);
        Gh6931RetryHandler.Count(message.Id).ShouldBe(0);

        // The listener starts after all, and inbox recovery runs the retry there
        queue.RefuseToListen = false;
        await runtime.Endpoints.StartListenerAsync(queue, TestContext.Current.CancellationToken);

        await Gh6931RetryHandler.WaitForAsync(message.Id, 60.Seconds());

        // A few more recovery passes, to show it does not run a second time
        (await SpecAssert.ContinuallyAsync("Gh6931RetryHandler.Count(message.Id)", () => Gh6931RetryHandler.Count(message.Id), 1, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6931RetryHandler.Count(message.Id) stays 1 for 1.Seconds()");
        transport.Queue.SendAttempts.ShouldBe(0);
    }

    /// <summary>
    /// In Solo mode the tenant databases are polled by their durability agents, which start before the messaging
    /// transports. #6966 left this window open on purpose; the release covers it.
    /// </summary>
    [Fact]
    public async Task a_tenant_database_retry_due_while_the_transports_start_in_solo_mode_waits_for_the_listener()
    {
        var tenantConnectionString = await createTenantDatabaseAsync();

        var message = new Gh6931RetryMessage(Guid.NewGuid());

        // Leaves the row a previous run of this application would have, and builds the schemas on the way
        Guid envelopeId;
        using (var previous = await Host.CreateDefaultBuilder()
                   .UseWolverine(opts =>
                   {
                       opts.Discovery.DisableConventionalDiscovery();
                       opts.Durability.Mode = DurabilityMode.Solo;
                       opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                       opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, theSchema)
                           .RegisterStaticTenants(t => t.Register("red", tenantConnectionString));
                       opts.Services.AddResourceSetupOnStartup();
                   }).StartAsync(TestContext.Current.CancellationToken))
        {
            var runtime = previous.GetRuntime();
            var tenantDatabase =
                await ((MultiTenantedMessageStore)runtime.Storage).GetDatabaseAsync("red");

            envelopeId = await parkDueRetryAsync(tenantDatabase.Inbox, runtime, message, "red");
            await previous.StopAsync(TestContext.Current.CancellationToken);
        }

        // The transport does not finish initializing until the test lets it
        var transport = new RefusingTransport(EndpointMode.NativeAck, listenerAtStartup: true);
        var starting = startHostAsync(transport, DurabilityMode.Solo, Servers.PostgresConnectionString,
            tenantConnectionString);
        _starting.Add((transport, starting));

        try
        {
            var row = await waitForRowAsync(tenantConnectionString, envelopeId,
                r => r is { Status: "Incoming" } && r.OwnerId == TransportConstants.AnyNode, 30.Seconds());

            row.ShouldNotBeNull(
                "The tenant database's retry should still be in its inbox, Incoming and released to any node. If it is gone, it was handed to the queue's sending agent before the listener existed");
            starting.IsCompleted.ShouldBeFalse("The transports should still be starting");
            transport.Queue.SendAttempts.ShouldBe(0);
        }
        finally
        {
            transport.Initialized.TrySetResult();
        }

        await starting.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        await Gh6931RetryHandler.WaitForAsync(message.Id, 60.Seconds());

        (await SpecAssert.ContinuallyAsync("Gh6931RetryHandler.Count(message.Id)", () => Gh6931RetryHandler.Count(message.Id), 1, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Gh6931RetryHandler.Count(message.Id) stays 1 for 1.Seconds()");
        transport.Queue.SendAttempts.ShouldBe(0);
    }

    private async Task<string> createTenantDatabaseAsync()
    {
        const string databaseName = "gh6931_tenant";

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();

        if (!await conn.DatabaseExists(databaseName, ct: TestContext.Current.CancellationToken))
        {
            await new DatabaseSpecification().BuildDatabase(conn, databaseName);
        }

        var tenantConnectionString = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Database = databaseName
        }.ConnectionString;

        await using var tenantConn = new NpgsqlConnection(tenantConnectionString);
        await tenantConn.OpenAsync();
        await tenantConn.DropSchemaAsync(theSchema);

        _tenantConnectionString = tenantConnectionString;
        return tenantConnectionString;
    }

    private static async Task<Guid> parkDueRetryAsync(IMessageInbox inbox, IWolverineRuntime runtime,
        Gh6931RetryMessage message, string? tenantId = null)
    {
        // What ScheduleRetry leaves for a native-ack or inline listener: a Scheduled row at the queue's own address
        var envelope = new Envelope(message)
        {
            Destination = RefusingTransport.QueueUri,
            MessageType = typeof(Gh6931RetryMessage).ToMessageTypeName(),
            ContentType = EnvelopeConstants.JsonContentType,
            Serializer = runtime.Options.DefaultSerializer,
            Status = EnvelopeStatus.Scheduled,
            OwnerId = TransportConstants.AnyNode,
            ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(-1),
            Attempts = 1,
            TenantId = tenantId
        };

        await inbox.StoreIncomingAsync(envelope);

        return envelope.Id;
    }

    private Task<IHost> startHostAsync(RefusingTransport transport, DurabilityMode mode, string connectionString,
        string? tenantConnectionString = null)
    {
        var starting = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6931RetryHandler));
                opts.Policies.DisableConventionalLocalRouting();

                opts.Durability.Mode = mode;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();

                var persistence = opts.PersistMessagesWithPostgresql(connectionString, theSchema);
                if (tenantConnectionString != null)
                {
                    persistence.RegisterStaticTenants(t => t.Register("red", tenantConnectionString));
                }

                opts.Transports.Add(transport);
            }).StartAsync(TestContext.Current.CancellationToken);

        return starting;
    }

    private record InboxRow(string Status, int OwnerId);

    private async Task<InboxRow?> waitForRowAsync(string connectionString, Guid id, Func<InboxRow?, bool> condition,
        TimeSpan timeout)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();

        using var cts = new CancellationTokenSource(timeout);
        InboxRow? row = null;
        while (!cts.IsCancellationRequested)
        {
            row = await readRowAsync(conn, id);
            if (condition(row)) return row;

            await Task.Delay(100);
        }

        return condition(row) ? row : null;
    }

    private async Task<InboxRow?> readRowAsync(NpgsqlConnection conn, Guid id)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select status, owner_id from {theSchema}.wolverine_incoming_envelopes where id = @id";
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;

        return new InboxRow(reader.GetString(0), reader.GetInt32(1));
    }

    /// <summary>
    /// A broker whose queue this node listens to with native acks (or inline), and may not send to. Its listener can be
    /// made to refuse to start, and the transport to hold its initialization until the test lets it go.
    /// </summary>
    private class RefusingTransport : TransportBase<RefusingQueue>
    {
        public static readonly Uri QueueUri = new("gh6931-refusing://incoming");

        private readonly bool _listenerAtStartup;
        private readonly EndpointMode _listenerMode;
        private RefusingQueue? _queue;

        public RefusingTransport(EndpointMode listenerMode, bool listenerAtStartup = false)
            : base("gh6931-refusing", "GH-6931 refusing broker", [])
        {
            _listenerMode = listenerMode;
            _listenerAtStartup = listenerAtStartup;

            if (listenerAtStartup)
            {
                _queue = new RefusingQueue(QueueUri, listenerMode) { RefuseToListen = false };
            }
            else
            {
                // Nothing to wait for
                Initialized.TrySetResult();
            }
        }

        public TaskCompletionSource Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RefusingQueue Queue => _queue ?? throw new InvalidOperationException("The queue has not been created");

        protected override IEnumerable<RefusingQueue> endpoints() => _queue == null ? [] : [_queue];

        protected override RefusingQueue findEndpointByUri(Uri uri)
        {
            return _queue ??= new RefusingQueue(QueueUri, _listenerMode);
        }

        public override async ValueTask InitializeAsync(IWolverineRuntime runtime)
        {
            await Initialized.Task.WaitAsync(runtime.Cancellation);
            await base.InitializeAsync(runtime);
        }
    }

    private class RefusingQueue : Endpoint, IListener, ISender
    {
        private int _sendAttempts;

        public RefusingQueue(Uri uri, EndpointMode mode) : base(uri, EndpointRole.Application)
        {
            IsListener = true;
            Mode = mode;
        }

        public bool RefuseToListen { get; set; } = true;

        public int SendAttempts => _sendAttempts;

        protected override bool supportsNativeAck => true;

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        {
            if (RefuseToListen)
            {
                throw new InvalidOperationException("The broker refused the consumer");
            }

            return ValueTask.FromResult<IListener>(this);
        }

        protected override ISender CreateSender(IWolverineRuntime runtime) => this;

        public bool SupportsNativeScheduledSend => false;
        public Uri Destination => Uri;
        public Task<bool> PingAsync() => Task.FromResult(true);

        public ValueTask SendAsync(Envelope envelope)
        {
            Interlocked.Increment(ref _sendAttempts);
            throw new InvalidOperationException("ACCESS_REFUSED");
        }

        public Uri Address => Uri;
        public IHandlerPipeline? Pipeline => null;
        public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public record Gh6931RetryMessage(Guid Id);

public static class Gh6931RetryHandler
{
    private static ConcurrentDictionary<Guid, int> _counts = new();
    private static TaskCompletionSource<Guid> _handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset()
    {
        _counts = new ConcurrentDictionary<Guid, int>();
        _handled = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static int Count(Guid id) => _counts.TryGetValue(id, out var count) ? count : 0;

    public static Task WaitForAsync(Guid id, TimeSpan timeout) =>
        _handled.Task.WaitAsync(timeout, TestContext.Current.CancellationToken);

    public static void Handle(Gh6931RetryMessage message)
    {
        _counts.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
        _handled.TrySetResult(message.Id);
    }
}
