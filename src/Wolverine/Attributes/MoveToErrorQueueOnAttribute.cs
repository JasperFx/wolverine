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
    ///     GH-6575. A message handler only: a Wolverine.Http endpoint refuses it at startup
    /// </summary>
    public void Configure(IWithFailurePolicies chain)
    {
        chain.OnExceptionOfType(_exceptionType).MoveToErrorQueue();
    }
}