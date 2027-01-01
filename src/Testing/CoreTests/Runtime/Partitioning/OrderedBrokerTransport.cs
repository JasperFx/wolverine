using JasperFx.Core;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-7102. A broker in memory that treats deliveries the way RabbitMQ does, so a test can see how often a message was
/// delivered and in what order: a consumer holds up to <see cref="OrderedBrokerQueue.PreFetch" /> unsettled deliveries,
/// a deferred delivery goes to the END of the queue as a copy, and closing the consumer puts everything it had not settled
/// back where it was
/// </summary>
internal class OrderedBrokerTransport : TransportBase<OrderedBrokerQueue>
{
    public const string ProtocolName = "orderedbroker";

    public OrderedBrokerTransport() : base(ProtocolName, "Ordered in-memory test broker", [])
    {
        Queues = new LightweightCache<string, OrderedBrokerQueue>(name => new OrderedBrokerQueue(name));
    }

    public LightweightCache<string, OrderedBrokerQueue> Queues { get; }

    public override Endpoint? ReplyEndpoint() => null;

    public override bool TryBuildBrokerUsage(out BrokerDescription description)
    {
        description = default!;
        return false;
    }

    protected override IEnumerable<OrderedBrokerQueue> endpoints() => Queues;

    protected override OrderedBrokerQueue findEndpointByUri(Uri uri) => Queues[uri.Host];
}

internal class OrderedBrokerTopology(WolverineOptions options, string baseName, int count)
    : PartitionedMessageTopology(options, PartitionSlots.Five, baseName, count)
{
    protected override Endpoint buildEndpoint(WolverineOptions options, string name)
    {
        var queue = options.Transports.GetOrCreate<OrderedBrokerTransport>().Queues[name];

        // What a transport's ConfigureListening() does for its slots
        queue.IsListener = true;
        return queue;
    }
}

internal class OrderedBrokerQueue : Endpoint
{
    private readonly object _gate = new();
    private readonly SortedList<long, BrokerMessage> _waiting = new();
    private long _tail;
    private int _deliveries;
    private int _refused;

    public OrderedBrokerQueue(string name) : base(new Uri($"{OrderedBrokerTransport.ProtocolName}://{name}"),
        EndpointRole.Application)
    {
        EndpointName = name;
        BrokerRole = "queue";
    }

    public int PreFetch { get; set; } = 5;

    /// <summary>Can this transport's deliveries stay unsettled for a while, as RabbitMQ's can?</summary>
    public bool KeepsUnsettledDeliveries { get; set; } = true;

    /// <summary>
    /// Deliver like a durable database queue: taking a message off the queue also writes it to the inbox, so there is nothing
    /// left to settle, and nothing to deliver again
    /// </summary>
    public bool DeliversFromInbox { get; set; }

    /// <summary>How many deliveries the receiver threw on. Each goes back to the queue, as RabbitMQ's consumer does it</summary>
    public int Refused => Volatile.Read(ref _refused);

    /// <summary>Holds the listener's StopAsync until it is completed</summary>
    public TaskCompletionSource? StopGate { get; set; }

    /// <summary>Runs before each listener is built, and may throw to fail the start (GH-7129)</summary>
    public Func<Task>? BeforeBuild { get; set; }

    public int Deliveries => Volatile.Read(ref _deliveries);

    // GH-7122. It delivers in order, so its slots catch up by a round trip
    internal override bool DeliversInOrderToOneConsumer => true;

    /// <summary>Forget what was delivered and refused so far</summary>
    public void ResetCounts()
    {
        lock (_gate) _deliveries = 0;
        Volatile.Write(ref _refused, 0);
    }

    public int Waiting
    {
        get
        {
            lock (_gate) return _waiting.Count;
        }
    }

    public OrderedBrokerListener? Current { get; private set; }

    protected override bool supportsMode(EndpointMode mode) => true;

    public void Publish(object message, string groupId)
    {
        append(new BrokerMessage(Guid.NewGuid(), message, groupId));
    }

    internal void append(BrokerMessage message)
    {
        lock (_gate) _waiting.Add(++_tail, message);
    }

    internal bool TryTake(out long position, out BrokerMessage message)
    {
        lock (_gate)
        {
            if (_waiting.Count == 0)
            {
                position = 0;
                message = null!;
                return false;
            }

            position = _waiting.GetKeyAtIndex(0);
            message = _waiting.GetValueAtIndex(0);
            _waiting.RemoveAt(0);
            _deliveries++;
            return true;
        }
    }

    internal void NoteRefused() => Interlocked.Increment(ref _refused);

    internal void PutBack(IEnumerable<KeyValuePair<long, BrokerMessage>> unsettled)
    {
        lock (_gate)
        {
            foreach (var pair in unsettled) _waiting.Add(pair.Key, pair.Value);
        }
    }

    public override async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        if (BeforeBuild != null) await BeforeBuild();

        Current = KeepsUnsettledDeliveries
            ? new HoldingOrderedBrokerListener(this, receiver)
            : new OrderedBrokerListener(this, receiver);
        return Current;
    }

    protected override ISender CreateSender(IWolverineRuntime runtime) => new OrderedBrokerSender(this);
}

internal record BrokerMessage(Guid Id, object Body, string GroupId);

internal class OrderedBrokerEnvelope : Envelope
{
    public long Position { get; init; }
}

/// <summary>With the marker RabbitMQ's listener carries</summary>
internal class HoldingOrderedBrokerListener(OrderedBrokerQueue queue, IReceiver receiver)
    : OrderedBrokerListener(queue, receiver), ISupportDelayedRequeue;

internal class OrderedBrokerListener : IListener
{
    private readonly OrderedBrokerQueue _queue;
    private readonly IReceiver _receiver;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private readonly SortedList<long, BrokerMessage> _unsettled = new();
    private bool _closed;

    public OrderedBrokerListener(OrderedBrokerQueue queue, IReceiver receiver)
    {
        _queue = queue;
        _receiver = receiver;
        _ = Task.Run(consumeAsync);
    }

    public Uri Address => _queue.Uri;
    public IHandlerPipeline? Pipeline => _receiver.Pipeline;
    public IReceiver Receiver => _receiver;

    private async Task consumeAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            Envelope? envelope = null;
            lock (_gate)
            {
                if (!_closed && _unsettled.Count < _queue.PreFetch && _queue.TryTake(out var position, out var message))
                {
                    if (!_queue.DeliversFromInbox) _unsettled.Add(position, message);
                    envelope = new OrderedBrokerEnvelope
                    {
                        Id = message.Id, Message = message.Body, GroupId = message.GroupId, Position = position,
                        MessageType = message.Body.GetType().ToMessageTypeName(),
                        WasPersistedInInbox = _queue.DeliversFromInbox
                    };
                }
            }

            if (envelope == null)
            {
                await Task.Delay(1.Milliseconds());
                continue;
            }

            try
            {
                await _receiver.ReceivedAsync(this, [envelope]);
            }
            catch (Exception)
            {
                _queue.NoteRefused();
                if (trySettle(envelope, out var message))
                {
                    _queue.PutBack([new(((OrderedBrokerEnvelope)envelope).Position, message)]);
                }
            }
        }
    }

    private bool trySettle(Envelope envelope, out BrokerMessage message)
    {
        lock (_gate) return _unsettled.Remove(((OrderedBrokerEnvelope)envelope).Position, out message!);
    }

    public ValueTask CompleteAsync(Envelope envelope)
    {
        trySettle(envelope, out _);
        return ValueTask.CompletedTask;
    }

    public ValueTask DeferAsync(Envelope envelope)
    {
        if (trySettle(envelope, out var message)) _queue.append(message);
        return ValueTask.CompletedTask;
    }

    public async ValueTask StopAsync()
    {
        if (_queue.StopGate is { } gate) await gate.Task;
        await _stopping.CancelAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _queue.PutBack(_unsettled.ToArray());
            _unsettled.Clear();
        }
    }
}

internal class OrderedBrokerSender(OrderedBrokerQueue queue) : ISender
{
    public bool SupportsNativeScheduledSend => false;
    public Uri Destination => queue.Uri;
    public Task<bool> PingAsync() => Task.FromResult(true);

    public ValueTask SendAsync(Envelope envelope)
    {
        queue.append(new BrokerMessage(envelope.Id, envelope.Message!, envelope.GroupId ?? string.Empty));
        return ValueTask.CompletedTask;
    }
}
