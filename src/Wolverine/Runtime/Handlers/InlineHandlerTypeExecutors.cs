using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Runtime.Handlers;

/// <summary>
///     The executors of the two places that run a received envelope inline, with no listening endpoint behind it: the
///     push receiver (GH-5016) and the <see cref="DurabilityMode.ServerlessWithOutbox" /> durability pass (GH-5028).
///     Since 7.0 a message type handled by several handler types has one handler chain per handler type (GH-5136), and
///     the endpoint-less executor of such a type, <see cref="MultipleChainInvoker" />, refuses to run a received
///     envelope. A listener relays it to each handler type's local queue instead (GH-5137), but neither inline path has
///     a queue to relay to. So an envelope of such a type is expanded into one copy per handler type, named by
///     <see cref="EnvelopeConstants.PartitionedHandlerTypeKey" /> with a deterministic id, exactly as a partitioned
///     slot does it (GH-5695). Each copy then runs, retries, dead-letters and deduplicates on its own, as it would on
///     its own local queue, and runs in its handler type's chain only
/// </summary>
internal class InlineHandlerTypeExecutors
{
    private readonly WolverineRuntime _runtime;
    private readonly LightweightCache<Type, IExecutor> _byMessageType;
    private ImHashMap<HandlerChain, IExecutor> _byChain = ImHashMap<HandlerChain, IExecutor>.Empty;

    public InlineHandlerTypeExecutors(WolverineRuntime runtime)
    {
        _runtime = runtime;
        _byMessageType = new LightweightCache<Type, IExecutor>(type => ((IExecutorFactory)runtime).BuildFor(type));
    }

    /// <summary>
    ///     The copies to run in place of <paramref name="envelope" />, one per handler type, or null when the envelope
    ///     runs as it is: its message type has at most one handler chain, it is a copy already, or its message type is
    ///     not known here (which the pipeline reports when it deserializes it)
    /// </summary>
    public IReadOnlyList<Envelope>? ExpandIfSeveralHandlerTypes(Envelope envelope)
    {
        if (envelope.TryGetHeader(EnvelopeConstants.PartitionedHandlerTypeKey, out _)) return null;

        var messageType = envelope.Message?.GetType();
        if (messageType == null &&
            (envelope.MessageType.IsEmpty() ||
             !_runtime.Options.HandlerGraph.TryFindMessageType(envelope.MessageType!, out messageType)))
        {
            return null;
        }

        if (_runtime.Handlers.GroupFor(messageType) is not { Chains.Count: > 1 } group) return null;

        return group.Chains.Select(chain => PartitionedSlotExpansion.CopyFor(envelope, chain)).ToArray();
    }

    /// <summary>
    ///     What runs <paramref name="envelope" />, whose message has been deserialized: the chain of the handler type a
    ///     copy names, otherwise the executor of its message type
    /// </summary>
    public IExecutor For(Envelope envelope)
    {
        var messageType = envelope.Message!.GetType();

        if (envelope.TryGetHeader(EnvelopeConstants.PartitionedHandlerTypeKey, out var key) &&
            _runtime.Handlers.GroupFor(messageType) is { Chains.Count: > 0 } group)
        {
            var chain = group.Chains.FirstOrDefault(x => PartitionedSlotExpansion.KeyFor(x) == key);
            if (chain == null) return new UnknownHandlerTypeExecutor(messageType, key!, group);

            if (_byChain.TryFind(chain, out var executor)) return executor;

            executor = Executor.Build(_runtime, _runtime.ExecutionPool, _runtime.Handlers,
                _runtime.Handlers.HandlerForChain(chain), _runtime.MessageTracking);
            _byChain = _byChain.AddOrUpdate(chain, executor);
            return executor;
        }

        return _byMessageType[messageType];
    }

    /// <summary>
    ///     A copy naming a handler type that does not handle its message type (any more): renamed or removed since the
    ///     copy was made. Dead-lettered rather than guessed at
    /// </summary>
    private class UnknownHandlerTypeExecutor : IExecutor
    {
        private readonly string _handlerType;
        private readonly MessageHandlerGroup _group;

        public UnknownHandlerTypeExecutor(Type messageType, string handlerType, MessageHandlerGroup group)
        {
            MessageType = messageType;
            _handlerType = handlerType;
            _group = group;
        }

        public Type MessageType { get; }

        public Task<IContinuation> ExecuteAsync(MessageContext context, CancellationToken cancellation)
        {
            var envelope = context.Envelope!;
            return Task.FromResult<IContinuation>(new MoveToErrorQueue(new InvalidOperationException(
                $"Envelope {envelope.Id} of message type {MessageType.FullNameInCode()} is a copy for handler type " +
                $"'{_handlerType}' (header '{EnvelopeConstants.PartitionedHandlerTypeKey}'), but that handler type does " +
                $"not handle it here. The handler types that do are {_group.DescribeHandlerTypes()}. Replay it once " +
                "the handler type is back, or delete it.")));
        }

        public Task<InvokeResult> InvokeAsync(MessageContext context, CancellationToken cancellation) =>
            throw new NotSupportedException();

        public Task InvokeInlineAsync(Envelope envelope, CancellationToken cancellation) =>
            throw new NotSupportedException();

        public Task InvokeAsync(object message, MessageBus bus, CancellationToken cancellation = default,
            TimeSpan? timeout = null, DeliveryOptions? options = null) => throw new NotSupportedException();

        public Task<T> InvokeAsync<T>(object message, MessageBus bus, CancellationToken cancellation = default,
            TimeSpan? timeout = null, DeliveryOptions? options = null) => throw new NotSupportedException();

        public IAsyncEnumerable<T> StreamAsync<T>(object message, MessageBus bus,
            CancellationToken cancellation = default, DeliveryOptions? options = null) =>
            throw new NotSupportedException();
    }
}
