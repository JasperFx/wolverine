using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;
using Xunit;

namespace PostgresqlTests.Bugs;

/// <summary>
/// GH-6931. The scheduled message poller used to start before the messaging transports. A retry scheduled by a
/// native-ack listener is parked at the address of the queue it came from, so one that was already due when the host
/// started was promoted before that listener existed and handed to the queue's sending agent instead. That agent has no
/// outbox: the inbox row was deleted behind a send that failed, and the message was in no table at all.
/// </summary>
[Collection("Postgresql")]
public class Bug_6931_scheduled_poll_waits_for_the_listeners : IAsyncLifetime
{
    private const string SchemaName = "gh6931";

    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        Gh6931Handler.Handled = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(SchemaName);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Theory]
    [InlineData(DurabilityMode.Solo)]
    [InlineData(DurabilityMode.Balanced)]
    public async Task a_retry_already_due_at_startup_runs_on_a_listener_that_is_slow_to_start(DurabilityMode mode)
    {
        var message = new Gh6931Message(Guid.NewGuid());
        await parkDueRetryAsync(message);

        // Several polls fit in the time the transport takes to initialize
        var transport = new SlowStartingTransport(2.Seconds());
        _host = await startHostAsync(transport, mode);

        (await Gh6931Handler.Handled.Task.WaitAsync(20.Seconds(), TestContext.Current.CancellationToken))
            .ShouldBe(message.Id);

        // Nothing was sent back to the queue it came from
        transport.Queue.SendAttempts.ShouldBe(0);
    }

    private async Task parkDueRetryAsync(Gh6931Message message)
    {
        // Leaves the row a previous run of this application would have, and builds the schema on the way
        using var previous = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var envelope = new Envelope(message)
        {
            Destination = SlowStartingTransport.QueueUri,
            MessageType = typeof(Gh6931Message).ToMessageTypeName(),
            ContentType = EnvelopeConstants.JsonContentType,
            Serializer = previous.GetRuntime().Options.DefaultSerializer,
            Status = EnvelopeStatus.Scheduled,
            OwnerId = TransportConstants.AnyNode,
            ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(-1),
            Attempts = 1
        };

        await previous.GetRuntime().Storage.Inbox.StoreIncomingAsync(envelope);
        await previous.StopAsync(TestContext.Current.CancellationToken);
    }

    private static Task<IHost> startHostAsync(SlowStartingTransport transport, DurabilityMode mode)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6931Handler));
                opts.Policies.DisableConventionalLocalRouting();

                opts.Durability.Mode = mode;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Transports.Add(transport);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A broker that takes a while to connect to, with one native-ack queue this node may not send to</summary>
    private class SlowStartingTransport(TimeSpan startup) : TransportBase<SlowStartingQueue>("gh6931", "GH-6931", [])
    {
        public static readonly Uri QueueUri = new("gh6931://incoming");

        public SlowStartingQueue Queue { get; } = new(QueueUri);

        protected override IEnumerable<SlowStartingQueue> endpoints() => [Queue];

        protected override SlowStartingQueue findEndpointByUri(Uri uri) => Queue;

        public override async ValueTask InitializeAsync(IWolverineRuntime runtime)
        {
            await Task.Delay(startup, runtime.Cancellation);
            await base.InitializeAsync(runtime);
        }
    }

    private class SlowStartingQueue : Endpoint, IListener, ISender
    {
        private int _sendAttempts;

        public SlowStartingQueue(Uri uri) : base(uri, EndpointRole.Application)
        {
            IsListener = true;
            Mode = EndpointMode.NativeAck;
        }

        public int SendAttempts => _sendAttempts;

        protected override bool supportsNativeAck => true;

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver) =>
            ValueTask.FromResult<IListener>(this);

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

public record Gh6931Message(Guid Id);

public static class Gh6931Handler
{
    public static TaskCompletionSource<Guid> Handled { get; set; } = new();

    public static void Handle(Gh6931Message message) => Handled.TrySetResult(message.Id);
}
