# Building a Transport

A transport connects Wolverine to a message broker. This page builds a complete one, with everything Wolverine's own transports have:
request/reply, scheduled messages, dead letters, resource management, health checks and all four endpoint modes.

To keep it about Wolverine rather than about some broker, and to let you run it without installing anything, the broker is a directory on disk:
a queue is a folder, and a message is a file. All of the code is in
[src/Samples/ExtendingWolverine](https://github.com/JasperFx/wolverine/tree/main/src/Samples/ExtendingWolverine). It uses nothing but Wolverine's public
API, and passes the same compliance tests as the real transports.

::: warning
The folder transport is an example, not a product. Don't use it to run your business. For a queue without a broker, look at the
[database backed transports](/guide/messaging/transports/postgresql).
:::

::: tip
[Wolverine Internals](/guide/extending/) explains the types this page mentions without further introduction, such as `Envelope` and `IReceiver`.
:::

## What You Have to Write

```mermaid
classDiagram
    direction LR
    class FolderTransport {
        Connection, all endpoints
        ConnectAsync()
    }
    class FolderEndpoint {
        One queue
        BuildListenerAsync()
        CreateSender()
    }
    class FolderSender {
        SendAsync()
    }
    class FolderListener {
        CompleteAsync()
        DeferAsync()
    }

    BrokerTransport~TEndpoint~ <|-- FolderTransport
    Endpoint <|-- FolderEndpoint
    IBrokerQueue <|.. FolderEndpoint
    ISender <|.. FolderSender
    IListener <|.. FolderListener

    FolderTransport "1" o-- "*" FolderEndpoint
    FolderEndpoint ..> FolderSender : creates
    FolderEndpoint ..> FolderListener : creates
```

| Class | Job |
|-------|-----|
| [Sender](#the-sender) | Send one envelope |
| [Listener](#the-listener) | Receive messages, and settle them afterwards |
| [Endpoint](#the-endpoint) | The configuration of one queue, and the factory of the two above |
| [Transport](#the-transport) | The connection, and the collection of endpoints |
| [Extension methods](#the-configuration-api) | `UseFolderTransport()`, `ListenToFolder()` and `ToFolder()` |

Retries, circuit breaking, back pressure, buffering, the inbox and outbox, serialization and tracing are not in that list. Wolverine puts those around your
sender and listener.

## The Broker

First the part that takes the place of the broker's client library. The broker you have in mind probably offers the same things:

* any number of consumers can receive at once, and each message goes to only one of them
* a received message is *claimed* for a limited time, and comes back when the consumer does not settle it before then
* a message can be given a due time, before which nobody sees it

If yours lacks one of these, that decides which of the options further down you can offer.

<!-- snippet: sample_folder_queue_client -->
<a id='snippet-sample_folder_queue_client'></a>
```cs
/// <summary>
/// One message a consumer has claimed. The receipt is what settles it later
/// </summary>
public record FolderDelivery(string Receipt, byte[] Body);

/// <summary>
/// The "message broker". A queue is a directory with a sub directory per state, and a message is one file:
///
///   ready/{due time in ticks}-{message id}.msg      waiting for a consumer, not visible before its due time
///   claimed/{claim id}.{original file name}         held by one consumer, under a lease
///   errors/{...}.msg                                the dead letter queue
///   writing/{...}                                   half written files nobody else looks at
///
/// Nothing in this class knows about Wolverine. In a real transport it is the broker's own client library
/// </summary>
public class FolderQueue
{
    private const string Extension = ".msg";

    private readonly string _ready;
    private readonly string _claimed;
    private readonly string _errors;
    private readonly string _writing;

    public FolderQueue(string directory)
    {
        Directory = directory;
        _ready = Path.Combine(directory, "ready");
        _claimed = Path.Combine(directory, "claimed");
        _errors = Path.Combine(directory, "errors");
        _writing = Path.Combine(directory, "writing");
    }

    public string Directory { get; }

    private string[] stateDirectories => [_ready, _claimed, _errors, _writing];

    public bool Exists() => stateDirectories.All(System.IO.Directory.Exists);

    public void Create()
    {
        foreach (var directory in stateDirectories) System.IO.Directory.CreateDirectory(directory);
    }

    public void Delete()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
    }

    public void Purge()
    {
        foreach (var file in stateDirectories.Where(System.IO.Directory.Exists)
                     .SelectMany(System.IO.Directory.EnumerateFiles))
        {
            File.Delete(file);
        }
    }

    public int CountReady() => count(_ready);
    public int CountErrors() => count(_errors);

    private static int count(string directory) =>
        System.IO.Directory.Exists(directory) ? System.IO.Directory.EnumerateFiles(directory).Count() : 0;

    /// <summary>
    /// Publish a message. It becomes visible in one atomic step, so a consumer can never read half of one
    /// </summary>
    public Task PublishAsync(Guid id, byte[] body, DateTimeOffset due) => writeAsync(_ready, id, body, due);

    public Task PublishErrorAsync(Guid id, byte[] body, DateTimeOffset failedAt) =>
        writeAsync(_errors, id, body, failedAt);

    private async Task writeAsync(string directory, Guid id, byte[] body, DateTimeOffset time)
    {
        var temporary = Path.Combine(_writing, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(temporary, body);

        // A fixed width time makes "sorted by name" mean "sorted by due time"
        File.Move(temporary, Path.Combine(directory, $"{time.UtcTicks:D19}-{id:N}{Extension}"), overwrite: true);
    }

    /// <summary>
    /// Claim up to <paramref name="maximum" /> messages that are due. Any number of consumers can call this at once
    /// </summary>
    public async Task<IReadOnlyList<FolderDelivery>> ReceiveAsync(int maximum, DateTimeOffset now,
        CancellationToken token)
    {
        var deliveries = new List<FolderDelivery>();

        foreach (var file in System.IO.Directory.GetFiles(_ready, "*" + Extension).Order(StringComparer.Ordinal))
        {
            if (deliveries.Count == maximum || token.IsCancellationRequested) break;

            var name = Path.GetFileName(file);
            if (long.Parse(name.AsSpan(0, 19)) > now.UtcTicks) break;

            var receipt = Path.Combine(_claimed, $"{Guid.NewGuid():N}.{name}");
            try
            {
                // Start the lease, then claim. The rename is atomic: exactly one consumer wins it
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
                File.Move(file, receipt);
            }
            catch (FileNotFoundException)
            {
                continue; // Another consumer was faster
            }

            deliveries.Add(new FolderDelivery(receipt, await File.ReadAllBytesAsync(receipt, CancellationToken.None)));
        }

        return deliveries;
    }

    /// <summary>Settle a delivery for good. Harmless when its lease has been lost or it is already settled</summary>
    public void Acknowledge(string receipt) => File.Delete(receipt);

    /// <summary>Extend the lease. False when it was already lost</summary>
    public bool TryRenewLease(string receipt)
    {
        try
        {
            File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Move a delivery nobody can read to the dead letters, byte for byte</summary>
    public void Reject(string receipt) => File.Move(receipt, Path.Combine(_errors, originalName(receipt)), true);

    /// <summary>
    /// Put back whatever a crashed consumer was holding. Any consumer may do this on behalf of the others
    /// </summary>
    public void ReleaseExpiredLeases(TimeSpan leaseDuration)
    {
        foreach (var receipt in System.IO.Directory.GetFiles(_claimed))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(receipt) + leaseDuration > DateTime.UtcNow) continue;

                File.Move(receipt, Path.Combine(_ready, originalName(receipt)), true);
            }
            catch (FileNotFoundException)
            {
                // Settled, or released by somebody else, in the meantime
            }
        }
    }

    // {claim id}.{original file name}
    private static string originalName(string receipt) => Path.GetFileName(receipt)[33..];
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderQueue.cs#L3-L163' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_queue_client' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## The Sender

`ISender` sends one envelope. The one rule is to **let exceptions escape**. The sending agent around it needs them to
retry, to stop when the broker is down, and to keep the message in the outbox.

<!-- snippet: sample_folder_sender -->
<a id='snippet-sample_folder_sender'></a>
```cs
public class FolderSender : ISender
{
    private readonly FolderQueue _queue;
    private readonly TimeProvider _clock;

    public FolderSender(Uri destination, FolderQueue queue, TimeProvider clock)
    {
        Destination = destination;
        _queue = queue;
        _clock = clock;
    }

    public Uri Destination { get; }

    // The queue understands a due time, so Wolverine can hand scheduled messages straight over. Answer false, and
    // Wolverine keeps them itself (in the message store or in memory) and only calls SendAsync() once they are due
    public bool SupportsNativeScheduledSend => true;

    // Called while the sending circuit is broken, to find out whether it is worth trying again
    public Task<bool> PingAsync() => Task.FromResult(_queue.Exists());

    // Let failures throw! The sending agent around this class owns the retries, the circuit breaker and the outbox
    public async ValueTask SendAsync(Envelope envelope)
    {
        await _queue.PublishAsync(envelope.Id, EnvelopeSerializer.Serialize(envelope),
            envelope.ScheduledTime ?? _clock.GetUtcNow());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderSender.cs#L7-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_sender' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`SupportsNativeScheduledSend` is a promise. Say `true` only if the broker can hold any message until any time. With `false`, Wolverine
schedules messages itself.

### Mapping the Envelope

A folder has no message headers, so this sample writes the whole envelope with `EnvelopeSerializer`, Wolverine's own binary format. That is the simplest
thing that works, but only another Wolverine application can read it.

If your broker does have headers, derive from `EnvelopeMapper<TIncoming, TOutgoing>` instead. It maps all of Wolverine's metadata, and you only tell it how to
read and write one header:

```cs
public class AcmeEnvelopeMapper : EnvelopeMapper<AcmeMessage, AcmeMessage>
{
    public AcmeEnvelopeMapper(Endpoint endpoint) : base(endpoint)
    {
        // Use the broker's own properties where they exist
        MapProperty(x => x.Data!, (e, m) => e.Data = m.Body, (e, m) => m.Body = e.Data);
        MapProperty(x => x.ContentType!, (e, m) => e.ContentType = m.ContentType, (e, m) => m.ContentType = e.ContentType);
    }

    protected override void writeOutgoingHeader(AcmeMessage outgoing, string key, string value)
        => outgoing.Headers[key] = value;

    protected override bool tryReadIncomingHeader(AcmeMessage incoming, string key, out string? value)
        => incoming.Headers.TryGetValue(key, out value);
}
```

This also lets users replace the mapper to exchange messages with systems that don't use Wolverine. The
[NATS transport](https://github.com/JasperFx/wolverine/tree/main/src/Transports/NATS/Wolverine.Nats) is a good example to read.

### Sending in Batches

If the broker can take many messages in one call, implement `ISenderProtocol` and return a `BatchedSender` around it from the endpoint. The batched sender collects the envelopes,
and your protocol reports the outcome of each batch to an `ISenderCallback`.

## The Listener

A listener has two halves. The first one receives. It starts when it is constructed, and hands what it finds to the `IReceiver` it was given:

<!-- snippet: sample_folder_listener_receiving -->
<a id='snippet-sample_folder_listener_receiving'></a>
```cs
public class FolderListener : IListener, IReportReceiveLoopHealth,
    ISupportDeadLetterQueue, ISupportNativeScheduling, ISupportLeaseRenewal
{
    private readonly FolderEndpoint _endpoint;
    private readonly FolderQueue _queue;
    private readonly IReceiver _receiver;
    private readonly ILogger _logger;
    private readonly DurabilitySettings _settings;
    private readonly TimeProvider _clock;
    private readonly BackgroundReceiveLoop _loop;

    public FolderListener(FolderEndpoint endpoint, IWolverineRuntime runtime, IReceiver receiver)
    {
        _endpoint = endpoint;
        _queue = endpoint.Queue;
        _receiver = receiver;
        _settings = runtime.DurabilitySettings;

        // The application's clock, always registered. "Due" has to be decided on the clock that computed the due time
        _clock = runtime.Services.GetRequiredService<TimeProvider>();

        _logger = runtime.LoggerFactory.CreateLogger<FolderListener>();

        // Wolverine's own polling loop: back-off after errors, idle delay, heartbeat and clean shut down
        _loop = new BackgroundReceiveLoop(endpoint.Uri, _logger, tryReceiveAsync, runtime.Cancellation,
            IdleDelays.For(endpoint));
        _loop.Start();
    }

    public Uri Address => _endpoint.Uri;
    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // One pass of the loop. Returning false means "found nothing", and the loop waits before the next pass
    private async Task<bool> tryReceiveAsync(CancellationToken token)
    {
        _queue.ReleaseExpiredLeases(_endpoint.LeaseDuration);

        // An inline endpoint handles a batch one message at a time, inside the call to ReceivedAsync() below. Take only
        // one then, rather than sit on messages another node could be working on
        var maximum = _endpoint.Mode == EndpointMode.Inline ? 1 : _endpoint.MessageBatchSize;

        var deliveries = await _queue.ReceiveAsync(maximum, _clock.GetUtcNow(), token);
        if (deliveries.Count == 0) return false;

        var envelopes = new List<Envelope>(deliveries.Count);
        foreach (var delivery in deliveries)
        {
            var envelope = new FolderEnvelope(delivery.Receipt);
            try
            {
                EnvelopeSerializer.ReadEnvelopeData(envelope, delivery.Body);
                envelopes.Add(envelope);
            }
            catch (Exception e)
            {
                // Not even an envelope. No error policy can see it, so it is up to the listener to get it out of the way
                _logger.LogError(e, "Unreadable message in {Queue}, moving it to the dead letters", Address);
                _queue.Reject(delivery.Receipt);
            }
        }

        // Hand over to Wolverine. When this returns depends on the endpoint's mode, but it is always safe to ask for more
        await _receiver.ReceivedAsync(this, envelopes.ToArray());

        return true;
    }

    // Stop receiving, but stay able to settle whatever is still being handled
    public async ValueTask StopAsync() => await _loop.StopAsync(_settings.DrainTimeout);

    public ValueTask DisposeAsync() => _loop.DisposeAsync();

    // Lets health checks tell a quiet queue from a dead loop
    public ReceiveLoopStatus ReceiveLoopStatus => _loop.ReceiveLoopStatus;
    public DateTimeOffset? LastReceiveLoopActivityAt => _loop.LastReceiveLoopActivityAt;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderListener.cs#L11-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_listener_receiving' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This broker has to be polled, and `BackgroundReceiveLoop` takes care of what is easy to get wrong about that: a loop that survives every exception, waits
longer after each failure, and stops in time. A client library that calls *you* with each message doesn't need it. Then just call `ReceivedAsync()` from its callback.

An envelope needs to remember which delivery it came from, because it is settled later and on another thread. A subclass of `Envelope` is the easiest place
for that:

<!-- snippet: sample_folder_envelope -->
<a id='snippet-sample_folder_envelope'></a>
```cs
/// <summary>
/// An incoming envelope that remembers the delivery it came from, so that it can be settled later, on any thread
/// </summary>
public class FolderEnvelope : Envelope
{
    public FolderEnvelope(string receipt)
    {
        Receipt = receipt;
    }

    public string Receipt { get; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderEnvelope.cs#L5-L20' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_envelope' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The second half settles messages, when Wolverine says so:

<!-- snippet: sample_folder_listener_settling -->
<a id='snippet-sample_folder_listener_settling'></a>
```cs
// The message is done with: "ack"
public ValueTask CompleteAsync(Envelope envelope)
{
    if (envelope is FolderEnvelope e) _queue.Acknowledge(e.Receipt);
    return ValueTask.CompletedTask;
}

// Not handled, make it available again: "nack". Publish first and acknowledge second, so that a crash in between
// leaves two copies instead of none
public async ValueTask DeferAsync(Envelope envelope)
{
    await republishAsync(envelope, _clock.GetUtcNow());
}

public async Task<bool> TryRequeueAsync(Envelope envelope)
{
    await DeferAsync(envelope);
    return true;
}

// Serialized again, rather than renamed back, because the envelope has changed since: Attempts, for one
private async Task republishAsync(Envelope envelope, DateTimeOffset due)
{
    await _queue.PublishAsync(envelope.Id, EnvelopeSerializer.Serialize(envelope), due);
    await CompleteAsync(envelope);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderListener.cs#L91-L120' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_listener_settling' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

```mermaid
stateDiagram-v2
    state "ready/" as Ready
    state "claimed/" as Claimed
    state "errors/" as Errors

    [*] --> Ready: SendAsync()
    Ready --> Claimed: The receive loop
    Claimed --> [*]: CompleteAsync()
    Claimed --> Ready: DeferAsync()
    Claimed --> Ready: MoveToScheduledUntilAsync(),<br/>with a due time
    Claimed --> Errors: MoveToErrorsAsync()
    Claimed --> Ready: The lease expired
```

*When* Wolverine calls `CompleteAsync()` depends on the [endpoint mode](/guide/runtime#endpoint-types): after the handler for `Inline` and `NativeAck`,
but much earlier for `Buffered` and `Durable`. Your listener doesn't have to know.

::: warning
`StopAsync()` and `DisposeAsync()` are different things. After `StopAsync()` no new messages may come in, but Wolverine still settles the ones it has. Close the
connection in `DisposeAsync()`, not before.
:::

### Optional Capabilities

`IListener` is the minimum. More interfaces tell Wolverine what else the broker is good at, and without them Wolverine finds another way:

| Interface | Without it |
|-----------|------------|
| `ISupportDeadLetterQueue` | Dead letters go to the message store |
| `ISupportNativeScheduling` | Scheduled retries wait in the message store, or in memory |
| `ISupportLeaseRenewal` | In `NativeAck` mode, a message that is handled for too long is delivered twice |
| `IReportReceiveLoopHealth` | Health checks can't see that the receive loop has died |
| `IReportConnectionState` | Health checks can't see that the connection is lost |

<!-- snippet: sample_folder_listener_capabilities -->
<a id='snippet-sample_folder_listener_capabilities'></a>
```cs
// ISupportDeadLetterQueue: without it, or when it is not enabled, dead letters go to the message store
public bool NativeDeadLetterQueueEnabled => _endpoint.DeadLetterQueueEnabled;

public async Task MoveToErrorsAsync(Envelope envelope, Exception exception)
{
    // The standard exception-type, exception-message, failed-at... headers
    DeadLetterQueueConstants.StampFailureMetadata(envelope, exception);

    await _queue.PublishErrorAsync(envelope.Id, EnvelopeSerializer.Serialize(envelope),
        _clock.GetUtcNow());
    await CompleteAsync(envelope);
}

// ISupportNativeScheduling: used by the ScheduleRetry() error policies, and by ReScheduleAsync() in a handler.
// Not for a durable endpoint! Its inbox already knows this message id, so the copy published below would be
// discarded as a duplicate. The inbox schedules the retry instead
public bool NativeSchedulingEnabled => _endpoint.Mode != EndpointMode.Durable;

public async Task MoveToScheduledUntilAsync(Envelope envelope, DateTimeOffset time)
{
    envelope.ScheduledTime = time;
    await republishAsync(envelope, time);
}

// ISupportLeaseRenewal: in NativeAck mode Wolverine calls this for as long as messages wait or are being handled
public TimeSpan LeaseDuration => _endpoint.LeaseDuration;
public TimeSpan MaximumLeaseExtension => TimeSpan.FromHours(12);

public ValueTask<IReadOnlyList<Envelope>> RenewLeasesAsync(IReadOnlyList<Envelope> envelopes,
    CancellationToken token)
{
    // Report the ones that were lost
    IReadOnlyList<Envelope> lost = envelopes.OfType<FolderEnvelope>()
        .Where(x => !_queue.TryRenewLease(x.Receipt)).ToArray();

    return ValueTask.FromResult(lost);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderListener.cs#L122-L162' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_listener_capabilities' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Look at `NativeSchedulingEnabled` again. In `Durable` mode the inbox has already recorded the message's id, so a republished
copy is a duplicate to it, and is thrown away. The retry would be lost without any error. The compliance tests found this one while this page was being written.

## The Endpoint

An `Endpoint` holds the configuration of one address, and creates the sender and the listener. `IBrokerQueue` adds what is needed to create, check, purge
and delete the queue:

<!-- snippet: sample_folder_endpoint -->
<a id='snippet-sample_folder_endpoint'></a>
```cs
public class FolderEndpoint : Endpoint, IBrokerQueue, ISupportIdleDelay
{
    private readonly FolderTransport _transport;

    public FolderEndpoint(string queueName, FolderTransport transport, EndpointRole role = EndpointRole.Application)
        : base(new Uri($"{FolderTransport.ProtocolName}://{queueName}"), role)
    {
        _transport = transport;
        QueueName = queueName;
        EndpointName = queueName;
        BrokerRole = "queue";
    }

    public string QueueName { get; }

    // Resolved late, because UseFolderTransport() may come after the endpoint was mentioned
    public FolderQueue Queue => new(Path.Combine(_transport.RootDirectory, QueueName));

    // What users can configure. See FolderListenerConfiguration
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);
    public bool DeadLetterQueueEnabled { get; set; } = true;
    public TimeSpan? IdleDelay { get; set; }

    // ---- At run time ----

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        return ValueTask.FromResult<IListener>(new FolderListener(this, runtime, receiver));
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        // Wolverine can be asked to send to an address it first hears of after start up
        if (_transport.AutoProvision) Queue.Create();

        return new FolderSender(Uri, Queue, runtime.Services.GetRequiredService<TimeProvider>());
    }

    // ---- What the transport is capable of ----

    // Every delivery is settled on its own and in any order, which is what EndpointMode.NativeAck asks for...
    protected override bool supportsNativeAck => true;

    // ...and an unsettled delivery comes back when its lease expires, so FolderListener implements ISupportLeaseRenewal
    protected override bool holdsExpiringLease => true;

    public override DeadLetterStorageMode DeadLetterStorage =>
        DeadLetterQueueEnabled ? DeadLetterStorageMode.Native : DeadLetterStorageMode.Durable;

    // ---- Declaring the queue on the broker ----

    // At application start up
    public override async ValueTask InitializeAsync(ILogger logger)
    {
        // The reply queue belongs to Wolverine, so it is created whether or not the user asked for AutoProvision()
        if (_transport.AutoProvision || Role == EndpointRole.System) await SetupAsync(logger);
        if (_transport.AutoPurgeAllQueues) await PurgeAsync(logger);
    }

    // The rest is for "dotnet run -- resources" and AddResourceSetupOnStartup()
    public ValueTask<bool> CheckAsync() => ValueTask.FromResult(Queue.Exists());

    public ValueTask SetupAsync(ILogger logger)
    {
        Queue.Create();
        return ValueTask.CompletedTask;
    }

    public ValueTask TeardownAsync(ILogger logger)
    {
        Queue.Delete();
        return ValueTask.CompletedTask;
    }

    public ValueTask PurgeAsync(ILogger logger)
    {
        Queue.Purge();
        return ValueTask.CompletedTask;
    }

    public ValueTask<Dictionary<string, string>> GetAttributesAsync()
    {
        return ValueTask.FromResult(new Dictionary<string, string>
        {
            { "name", QueueName },
            { "count", Queue.CountReady().ToString() },
            { "errors", Queue.CountErrors().ToString() }
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderEndpoint.cs#L10-L103' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `Uri` is the identity of an endpoint. It appears in the message store, in logs and in the `ReplyUri` of messages, so choose its format with care. Remember that
`Uri` changes the host to lower case. If the names of your broker's queues are case-sensitive, put them in the path.

### Which Endpoint Modes?

Endpoints support `Inline`, `Buffered` and `Durable` without any help. Override `supportsMode()` to refuse one. `NativeAck` has to be opted into with `supportsNativeAck`, and only do
that when the broker lets you acknowledge every message *individually and in any order*. A broker that only remembers a position in a stream can't.
If unsettled messages come back after some time, override `holdsExpiringLease` too and implement `ISupportLeaseRenewal`.

## The Transport

`BrokerTransport<T>` connects at start up, with retries, and gives you [resource management](/guide/command-line) and name prefixes. Derive
from `TransportBase<T>` instead if there is no broker, as Wolverine's TCP transport does.

<!-- snippet: sample_folder_transport -->
<a id='snippet-sample_folder_transport'></a>
```cs
public class FolderTransport : BrokerTransport<FolderEndpoint>, IAsyncDisposable
{
    public const string ProtocolName = "folder";

    private readonly LightweightCache<string, FolderEndpoint> _queues;
    private FolderEndpoint? _replies;

    // Options.Transports.GetOrCreate<FolderTransport>() needs a constructor without arguments
    public FolderTransport() : base(ProtocolName, "Folders", ["folder"])
    {
        _queues = new LightweightCache<string, FolderEndpoint>(name => new FolderEndpoint(name, this));
    }

    /// <summary>The connection string of this transport</summary>
    public string RootDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "wolverine-folders");

    public FolderEndpoint QueueFor(string queueName)
    {
        // Applies PrefixIdentifiers(), then SanitizeIdentifier()
        var actualName = MaybeCorrectName(queueName);
        var endpoint = _queues[actualName];
        endpoint.EndpointName = queueName;
        return endpoint;
    }

    // The queue name is the host of the endpoint's Uri, and Uri lower cases that
    public override string SanitizeIdentifier(string identifier) => identifier.ToLowerInvariant();

    // ---- The two members every transport needs ----

    protected override IEnumerable<FolderEndpoint> endpoints() => _queues;

    // folder://orders => the "orders" queue, which may not have been mentioned before
    protected override FolderEndpoint findEndpointByUri(Uri uri) => _queues[uri.Host];

    // ---- What BrokerTransport adds ----

    public override Uri ResourceUri => new(Path.GetFullPath(RootDirectory));

    // Called at start up, and again by every resource command. Wolverine retries it when it throws
    public override ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        if (AutoProvision)
        {
            Directory.CreateDirectory(RootDirectory);
        }
        else if (!Directory.Exists(RootDirectory))
        {
            throw new DirectoryNotFoundException(
                $"The folder transport's root directory '{RootDirectory}' does not exist. Create it, or use AutoProvision()");
        }

        return ValueTask.CompletedTask;
    }

    // The columns "dotnet run -- resources list" shows, from FolderEndpoint.GetAttributesAsync()
    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Queue Name", "name");
        yield return new PropertyColumn("Messages", "count", Justify.Right);
        yield return new PropertyColumn("Dead Letters", "errors", Justify.Right);
    }

    // Every node gets a queue of its own that brings the answers to its InvokeAsync<T>() calls back to it
    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        if (_replies != null || !SystemReplyEndpoint.ShouldBuild(runtime)) return;

        var node = SystemReplyEndpoint.NodeIdentity(runtime);
        var name = SanitizeIdentifier($"wolverine.response.{runtime.Options.ServiceName}.{node}");

        _replies = new FolderEndpoint(name, this, EndpointRole.System)
        {
            IsListener = true,
            IsUsedForReplies = true
        };

        _queues[name] = _replies;
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new FolderHealthCheck(this, runtime.Services.GetRequiredService<TimeProvider>());
    }

    // Transports are disposed with the application. Nobody else will ever use this node's reply queue
    public ValueTask DisposeAsync()
    {
        _replies?.Queue.Delete();
        return ValueTask.CompletedTask;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderTransport.cs#L10-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_transport' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things here are easy to miss:

* `findEndpointByUri()` must **create** an endpoint it doesn't know. Replies go to addresses that only came in with a message.
* Without the *system endpoint* in `tryBuildSystemEndpoints()`, `InvokeAsync<T>()` can't get an answer from another process through this transport.
* The base classes implement interfaces for you. To change something, **override** the virtual member. Declaring a member with the same name again compiles, but
  Wolverine never calls it.

### Health Checks

`BuildHealthCheck()` above returns this:

<!-- snippet: sample_folder_health_check -->
<a id='snippet-sample_folder_health_check'></a>
```cs
public class FolderHealthCheck : WolverineTransportHealthCheck
{
    private readonly FolderTransport _transport;
    private readonly TimeProvider _clock;

    public FolderHealthCheck(FolderTransport transport, TimeProvider clock)
    {
        _transport = transport;
        _clock = clock;
    }

    public override string TransportName => _transport.Name;
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var reachable = Directory.Exists(_transport.RootDirectory);

        return Task.FromResult(new TransportHealthResult(TransportName, Protocol,
            reachable ? TransportHealthStatus.Healthy : TransportHealthStatus.Unhealthy,
            reachable ? null : $"Cannot reach '{_transport.RootDirectory}'",
            _clock.GetUtcNow()));
    }

    public override Task<long?> GetBrokerQueueDepthAsync(Uri endpointUri, CancellationToken cancellationToken = default)
    {
        var endpoint = _transport.Endpoints().OfType<FolderEndpoint>().FirstOrDefault(x => x.Uri == endpointUri);
        return Task.FromResult<long?>(endpoint?.Queue.CountReady());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderTransport.cs#L107-L140' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_health_check' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Make sure it only looks. A health check that connects or creates things hides the very problem it should report.

## The Configuration API

By convention there is one `Use...()` extension method for the connection, a `ListenTo...()`, and a `To...()` for publishing:

<!-- snippet: sample_folder_configuration_extensions -->
<a id='snippet-sample_folder_configuration_extensions'></a>
```cs
public static class FolderTransportExtensions
{
    public static FolderTransportExpression UseFolderTransport(this WolverineOptions options, string rootDirectory)
    {
        var transport = options.Transports.GetOrCreate<FolderTransport>();
        transport.RootDirectory = rootDirectory;
        return new FolderTransportExpression(transport, options);
    }

    public static FolderListenerConfiguration ListenToFolder(this WolverineOptions options, string queueName)
    {
        var endpoint = options.Transports.GetOrCreate<FolderTransport>().QueueFor(queueName);
        endpoint.IsListener = true;
        return new FolderListenerConfiguration(endpoint);
    }

    public static FolderSubscriberConfiguration ToFolder(this IPublishToExpression publishing, string queueName)
    {
        var transports = publishing.As<PublishingExpression>().Parent.Transports;
        var endpoint = transports.GetOrCreate<FolderTransport>().QueueFor(queueName);

        // This is what adds the subscription to the endpoint
        publishing.To(endpoint.Uri);
        return new FolderSubscriberConfiguration(endpoint);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderTransportExtensions.cs#L8-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_configuration_extensions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

What they return is what gives users `ProcessInline()`, `UseDurableInbox()`, `AutoProvision()` and all the others. You only add what is special about
your broker:

<!-- snippet: sample_folder_fluent_interface -->
<a id='snippet-sample_folder_fluent_interface'></a>
```cs
// Adds AutoProvision(), AutoPurgeOnStartup(), PrefixIdentifiers(), ConfigureListeners(), ConfigureSenders()
public class FolderTransportExpression : BrokerExpression<FolderTransport, FolderEndpoint, FolderEndpoint,
    FolderListenerConfiguration, FolderSubscriberConfiguration, FolderTransportExpression>
{
    public FolderTransportExpression(FolderTransport transport, WolverineOptions options) : base(transport, options)
    {
    }

    protected override FolderListenerConfiguration createListenerExpression(FolderEndpoint listenerEndpoint)
        => new(listenerEndpoint);

    protected override FolderSubscriberConfiguration createSubscriberExpression(FolderEndpoint subscriberEndpoint)
        => new(subscriberEndpoint);
}

// Adds ProcessInline(), BufferedInMemory(), UseDurableInbox(), ListenerCount(), Sequential() and so on
public class FolderListenerConfiguration : ListenerConfiguration<FolderListenerConfiguration, FolderEndpoint>
{
    public FolderListenerConfiguration(FolderEndpoint endpoint) : base(endpoint)
    {
    }

    /// <summary>
    /// How long a message may stay unsettled before another consumer gets it
    /// </summary>
    public FolderListenerConfiguration LeaseDuration(TimeSpan duration)
    {
        // Not applied here, but when the endpoint compiles. Your own configuration then wins over endpoint policies
        add(endpoint => endpoint.LeaseDuration = duration);
        return this;
    }

    /// <summary>
    /// Leave dead letters to Wolverine's message store instead of the queue's errors folder
    /// </summary>
    public FolderListenerConfiguration DisableDeadLetterQueueing()
    {
        add(endpoint => endpoint.DeadLetterQueueEnabled = false);
        return this;
    }
}

// Adds SendInline(), BufferedInMemory(), UseDurableOutbox(), CustomizeOutgoing(), CircuitBreaking() and so on
public class FolderSubscriberConfiguration : SubscriberConfiguration<FolderSubscriberConfiguration, FolderEndpoint>
{
    public FolderSubscriberConfiguration(FolderEndpoint endpoint) : base(endpoint)
    {
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/FolderTransport/FolderTransportExtensions.cs#L39-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_fluent_interface' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And that makes it look just like any other transport. This one is used together with the example [message store](/guide/extending/message-stores):

<!-- snippet: sample_using_folder_transport_and_json_file_store -->
<a id='snippet-sample_using_folder_transport_and_json_file_store'></a>
```cs
opts.PersistMessagesWithJsonFile(_storage.FilePath);

opts.UseFolderTransport(_root).AutoProvision();
opts.ListenToFolder("shipments").UseDurableInbox();
opts.PublishMessage<ShipOrder>().ToFolder("shipments").UseDurableOutbox();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/ExtendingWolverine.Tests/surviving_a_restart.cs#L39-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_folder_transport_and_json_file_store' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Testing It

Don't start with tests of your own. The project `Wolverine.ComplianceTests` in Wolverine's source code has the suite that all of Wolverine's transports have to pass. Write a fixture that configures a
sender and a receiver, and inherit the tests:

<!-- snippet: sample_folder_transport_compliance -->
<a id='snippet-sample_folder_transport_compliance'></a>
```cs
public class InlineFolderFixture : TransportComplianceFixture, IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}");

    public InlineFolderFixture() : base(new Uri("folder://receiver"), 30)
    {
        ExpectsTransportHealthCheck = true;
    }

    public async ValueTask InitializeAsync()
    {
        await ReceiverIs(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.ListenToFolder("receiver").ProcessInline();
        });

        await SenderIs(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.PublishAllMessages().ToFolder("receiver").SendInline();
        });
    }

    // Not a "new DisposeAsync()", which nothing would ever call
    protected override Task AfterDisposeAsync()
    {
        Directory.Delete(_root, true);
        return Task.CompletedTask;
    }
}

// This one line brings in all of the tests
public class inline_folder_compliance : TransportCompliance<InlineFolderFixture>;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/ExtendingWolverine.Tests/folder_transport_compliance.cs#L8-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_folder_transport_compliance' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Do this for **every endpoint mode** you support, as each takes another route through your listener. The sample does so for all four.
Then add tests for what is special about your broker, such as two consumers competing for one message, a lease that expires, and a message that can't be read.
[folder_transport_behavior.cs](https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/ExtendingWolverine.Tests/folder_transport_behavior.cs) has those.

## Checklist

* The sender throws when a message was not sent
* `DeferAsync()` publishes the new copy *before* it acknowledges the old one, so that a crash leaves two messages instead of none
* A message that can't be mapped to an envelope is moved out of the way, and doesn't stop the listener
* `StopAsync()` leaves the connection open, `DisposeAsync()` closes it
* `NativeSchedulingEnabled` is `false` for durable endpoints, unless the rescheduled copy gets a new id
* The compliance tests pass in every supported mode
* Time comes from the `TimeProvider` in the IoC container, so that users can [test with a fake clock](/guide/durability/time-provider)
