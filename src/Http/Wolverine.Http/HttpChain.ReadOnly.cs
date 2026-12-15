using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Runtime;

namespace Wolverine.Http;

public partial class HttpChain : IMayBeReadOnlyChain
{
    /// <summary>
    ///     GH-6571. True for a read that changes nothing: a GET or QUERY endpoint (<see cref="IsReadOnlyEndpoint" />)
    ///     that returns nothing but its response body -- no cascaded messages, side effects or storage actions, from
    ///     the endpoint or from its middleware -- and does not take <see cref="IMessageBus" /> or
    ///     <see cref="IMessageContext" />. <c>AutoApplyTransactions()</c> leaves such an endpoint out of the
    ///     transaction, so it gets no <c>SaveChangesAsync</c>, no outbox flush and, with nothing to commit, no 409
    ///     conflict mapping in its code or its OpenAPI description. <c>[Transactional]</c> still applies.
    /// </summary>
    internal bool IsSideEffectFreeRead()
    {
        if (!IsReadOnlyEndpoint()) return false;

        if (ReturnsMoreThanItsResponseBody()) return false;

        // An endpoint that takes the message bus may publish, and the transaction is what makes that an outbox
        return !RelaysThroughMessageBus();
    }

    /// <summary>
    ///     Does this endpoint, or its middleware, return anything past its response body? Past the response body,
    ///     everything an endpoint returns is a cascaded message, a side effect or a storage action, all of which need
    ///     the transaction (GH-6571), and all of which can raise a concurrency failure when they are committed
    ///     (GH-6619).
    /// </summary>
    internal bool ReturnsMoreThanItsResponseBody()
    {
        var returned = HasResourceType() ? Method.Creates.Skip(1) : Method.Creates;
        if (returned.Any()) return true;

        var middlewareReturns = Middleware.Concat(Postprocessors).OfType<MethodCall>()
            .SelectMany(x => x.Creates);
        return middlewareReturns.Any(x => isCascadeOrSideEffect(x.VariableType));
    }

    bool IMayBeReadOnlyChain.IsReadOnly(IServiceContainer container) => IsSideEffectFreeRead();

    /// <summary>
    ///     GH-6549. Does this endpoint relay to message handlers through <see cref="IMessageBus" /> or
    ///     <see cref="IMessageContext" />? A handler's commit-time concurrency failure comes back out of
    ///     <c>InvokeAsync()</c>, so the conflict mapping covers these endpoints too.
    /// </summary>
    internal bool RelaysThroughMessageBus()
    {
        return ServiceDependencies(_parent.Container, Type.EmptyTypes).Any(usesMessageBus);
    }

    private static bool usesMessageBus(Type type)
    {
        return type == typeof(IMessageBus) || type == typeof(IMessageContext) || type == typeof(MessageContext);
    }

    private static bool isCascadeOrSideEffect(Type type)
    {
        return type.CanBeCastTo<IWolverineReturnType>()
               || type.CanBeCastTo<IEnumerable<ISideEffect>>()
               || type == typeof(IEnumerable<object>)
               || type == typeof(object[])
               || type.CanBeCastTo<IAsyncEnumerable<object>>();
    }
}
