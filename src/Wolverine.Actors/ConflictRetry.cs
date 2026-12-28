using JasperFx;
using Wolverine.ErrorHandling;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255 / C2, GH-7023. The error handling every actor message gets for a <see cref="ConcurrencyException" />: one
///     immediate retry on the first attempt, against a fresh load of the actor. Every later attempt is left to the rules
///     after it, the application's own included. A plain <c>OnException&lt;ConcurrencyException&gt;().RetryOnce()</c>
///     on the chain moved the message to the error queue once its one retry was used, so the application's rules for a
///     <see cref="ConcurrencyException" /> never reached an actor
/// </summary>
internal static class ConflictRetry
{
    public static FailureRule Build()
    {
        var rule = new FailureRule(new TypeMatch<ConcurrencyException>());
        rule.AddSlot(RetryInlineContinuation.Instance);

        // Declines every attempt after the first, so FailureRuleCollection asks the next rule
        rule.InfiniteSource = LeaveToTheApplication.Instance;

        return rule;
    }

    internal sealed class LeaveToTheApplication : IContinuationSource
    {
        public static readonly LeaveToTheApplication Instance = new();

        public string Description => "Leave to the application's own error handling";

        public IContinuation? Build(Exception ex, Envelope envelope) => null;
    }
}
