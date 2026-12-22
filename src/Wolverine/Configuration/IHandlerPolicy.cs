using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using Wolverine.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Configuration;

/// <summary>
///     Generic middleware chain policy that spans messaging and HTTP endpoints
/// </summary>
public interface IChainPolicy : IWolverinePolicy
{
    /// <summary>
    ///     Called during bootstrapping to alter how the message handlers are configured
    /// </summary>
    /// <param name="chains"></param>
    /// <param name="rules"></param>
    /// <param name="container">The application's underlying IoC Container</param>
    void Apply(IReadOnlyList<IChain> chains, GenerationRules rules, IServiceContainer container);
}

/// <summary>
///     GH-6886. A policy that has to see the middleware every other registered policy adds, whatever order they were
///     registered in, so it runs after them. It still runs before the policies that read
///     <see cref="IChain.IsTransactional" /> last of all, such as eager idempotency for non-transactional chains.
/// </summary>
internal interface IRunsAfterOtherPolicies;

/// <summary>
///     GH-6886. Kept among a chain's <see cref="IChain.Tags" /> by something that has to see the chain's frames once every
///     policy, attribute and implied middleware method has added its own, just before the code is generated.
/// </summary>
internal interface IFinalizesChain
{
    void FinalizeChain(IChain chain);
}

internal static class ChainFinalizerExtensions
{
    /// <summary>
    ///     GH-6886. Runs the <see cref="IFinalizesChain" /> kept in the chain's tags
    /// </summary>
    public static void ApplyFinalizers(this IChain chain)
    {
        foreach (var finalizer in chain.Tags.Values.OfType<IFinalizesChain>().ToArray())
        {
            finalizer.FinalizeChain(chain);
        }
    }
}

internal class HandlerChainPolicy : IHandlerPolicy
{
    private readonly IChainPolicy _inner;

    public HandlerChainPolicy(IChainPolicy inner)
    {
        _inner = inner;
    }

    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        _inner.Apply(chains, rules, container);
    }
}

#region sample_ihandlerpolicy
/// <summary>
///     Use to apply your own conventions or policies to message handlers
/// </summary>
public interface IHandlerPolicy : IWolverinePolicy
{
    /// <summary>
    ///     Called during bootstrapping to alter how the message handlers are configured
    /// </summary>
    /// <param name="chains"></param>
    /// <param name="rules"></param>
    /// <param name="container">The application's underlying IoC Container</param>
    void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container);
}

#endregion

