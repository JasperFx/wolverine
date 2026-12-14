namespace Wolverine.ErrorHandling;

/// <summary>
///     GH-6575. An error handling attribute that configures the failure policies of whatever chain it is placed on: a
///     message handler, or an HTTP endpoint in Wolverine.Http. <c>[RetryNow]</c>, <c>[MaximumAttempts]</c>,
///     <c>[ScheduleRetry]</c>, <c>[RequeueOn]</c> and <c>[MoveToErrorQueueOn]</c> all implement it. An HTTP endpoint
///     only accepts the ones whose actions mean something for a request; Wolverine.Http refuses the others at startup.
/// </summary>
public interface IFailurePolicyAttribute
{
    /// <summary>
    ///     Add this attribute's rules to the chain's failure policies
    /// </summary>
    void Configure(IWithFailurePolicies chain);
}
