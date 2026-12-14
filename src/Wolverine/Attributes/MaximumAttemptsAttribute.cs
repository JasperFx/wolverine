using Wolverine.ErrorHandling;
using JasperFx.CodeGeneration;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Attributes;

/// <summary>
///     Specify the maximum number of attempts to process a received message
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class MaximumAttemptsAttribute : ModifyHandlerChainAttribute, IFailurePolicyAttribute
{
    private readonly int _attempts;

    public MaximumAttemptsAttribute(int attempts)
    {
        _attempts = attempts;
    }

    public override void Modify(HandlerChain chain, GenerationRules rules)
    {
        Configure(chain);
    }

    /// <summary>
    ///     GH-6575. On a Wolverine.Http endpoint, caps the number of times the request is attempted, retries included
    /// </summary>
    public void Configure(IWithFailurePolicies chain)
    {
        chain.Failures.MaximumAttempts = _attempts;
    }
}