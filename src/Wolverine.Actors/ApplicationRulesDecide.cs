using Wolverine.ErrorHandling;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     GH-7023. Ends the built-in retry of an actor's message. A failure rule that is out of attempts moves the message
///     to the error queue, and an actor's own rule comes before the application's, so the application's rules were never
///     asked about a message from the actor's mailbox. This source declines every failure instead, which hands it on to
///     the next rule. Attempts count across rules, so that rule is asked for its second attempt
/// </summary>
internal class ApplicationRulesDecide : IContinuationSource
{
    public string Description => "Leave it to the application's error handling";

    public IContinuation? Build(Exception ex, Envelope envelope) => null;
}
