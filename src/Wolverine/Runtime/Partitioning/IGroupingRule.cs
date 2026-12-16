namespace Wolverine.Runtime.Partitioning;

#region sample_igroupingrule
/// <summary>
/// Strategy for determining the GroupId of a message
/// </summary>
public interface IGroupingRule
{
    bool TryFindIdentity(Envelope envelope, out string groupId);
}

#endregion

/// <summary>
///     GH-6682. A built-in <see cref="IGroupingRule" /> that can say, without a message in hand, whether it gives a
///     message type a group id and which member of the message it reads, so the Event Model can report the order a
///     partitioned endpoint keeps. A custom rule says nothing, and is passed over.
/// </summary>
internal interface IDescribesGrouping
{
    /// <summary>Whether this rule groups <paramref name="messageType" />, and by which member, when it can name one.</summary>
    bool TryDescribeGrouping(Type messageType, out string? member);
}
