using JasperFx.Core;

namespace Wolverine.Runtime.Partitioning;

internal class MessageGrouping<T> : IGroupingRule, IDescribesGrouping
{
    private readonly Func<T, string> _strategy;

    public MessageGrouping(Func<T, string> strategy)
    {
        _strategy = strategy;
    }

    public bool TryFindIdentity(Envelope envelope, out string groupId)
    {
        if (envelope.Message is T message)
        {
            groupId = _strategy(message);
            return groupId.IsNotEmpty();
        }

        groupId = null!;
        return false;
    }

    // GH-6682: the strategy is a function, so the member it reads cannot be named
    public bool TryDescribeGrouping(Type messageType, out string? member)
    {
        member = null;
        return typeof(T).IsAssignableFrom(messageType);
    }
}
