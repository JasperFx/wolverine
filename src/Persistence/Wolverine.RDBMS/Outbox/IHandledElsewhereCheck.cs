namespace Wolverine.RDBMS.Outbox;

/// <summary>
/// GH-6866. The message stores that can write the GH-5423 "handled elsewhere" check for a caller that runs its own
/// mark-as-handled inside somebody else's transaction (<see cref="PendingInboxMark" />, for Polecat and Fisher).
/// Internal so <see cref="IMessageDatabase" /> keeps its public shape.
/// </summary>
internal interface IHandledElsewhereCheck
{
    MarkAsHandledStatement BuildHandledElsewhereCheck(Envelope envelope, DateTimeOffset keepUntil,
        string idExpression, string uriExpression, string keepUntilExpression);
}
