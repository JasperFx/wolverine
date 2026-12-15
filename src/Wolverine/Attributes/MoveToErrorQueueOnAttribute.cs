using JasperFx.CodeGeneration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Attributes;

/// <summary>
///     Move the message to the error queues on encountering the named Exception type
/// </summary>
public class MoveToErrorQueueOnAttribute : ModifyHandlerChainAttribute, IFailurePolicyAttribute
{
    private readonly Type _exceptionType;

    public MoveToErrorQueueOnAttribute(Type exceptionType)
    {
        _exceptionType = exceptionType;
    }

    public override void Modify(HandlerChain chain, GenerationRules rules)
    {
        Configure(chain);
    }

    /// <summary>
    ///     GH-6627. On a Wolverine.Http endpoint it means "let the exception bubble up": no retry, not even an
    ///     application-wide one, and the endpoint answers as it would with no policy (a 409 for a concurrency failure)
    /// </summary>
    public void Configure(IWithFailurePolicies chain)
    {
        chain.OnExceptionOfType(_exceptionType).MoveToErrorQueue();
    }
}