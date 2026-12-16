using JasperFx.Core;

namespace Wolverine.Runtime.Partitioning;

internal class TenantGroupingRule : IGroupingRule, IDescribesGrouping
{
    // GH-6682
    public bool TryDescribeGrouping(Type messageType, out string? member)
    {
        member = "TenantId";
        return true;
    }

    // TODO -- possibly correct the tenant id casing?
    
    public bool TryFindIdentity(Envelope envelope, out string groupId)
    {
        if (envelope.TenantId.IsNotEmpty())
        {
            groupId = envelope.TenantId;
            return true;
        }

        groupId = null!;
        return false;
    }
}