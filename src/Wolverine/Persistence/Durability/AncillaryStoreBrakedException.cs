using JasperFx;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-7158. Reported when a listener's write to an ancillary message store was held back by its write brake rather than
/// refused by the database itself: the store refused a write moments ago and is in its cool-down, so this write never
/// reached the network. The ancillary store's counterpart of <see cref="TenantDatabaseBrakedException" />
/// </summary>
/// <remarks>
/// A distinct type, so an operator reading a log of these can tell "the database is refusing connections" from
/// "Wolverine is holding back until it probes the store again"
/// </remarks>
public class AncillaryStoreBrakedException : Exception
{
    public AncillaryStoreBrakedException(string storeName)
        : base(
            $"The ancillary message store '{storeName}' refused a recent write and is in its retry cool-down, so this write was not attempted. See DurabilitySettings.TenantWriteBrakeCycle.")
    {
        HelpLink = WolverineErrorReference.For("ancillary-store-braked-exception");
        StoreName = storeName;
    }

    /// <summary>The name of the ancillary message store whose writes are held</summary>
    public string StoreName { get; }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
