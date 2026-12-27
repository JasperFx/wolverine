namespace Wolverine;

/// <summary>
/// Just identifies a named broker for the case of needing to connect a single
/// Wolverine application to multiple message brokers of the same type. The name is the
/// Uri scheme of the broker's endpoints, so like any Uri scheme it is not case sensitive
/// and is always lower cased
/// </summary>
/// <param name="Name"></param>
public record BrokerName(string Name)
{
    // System.Uri lower cases the scheme of every endpoint Uri. A name kept as "Internal" would never
    // match the "internal" scheme that endpoints are looked up by
    private readonly string _name = Name.ToLowerInvariant();

    public string Name
    {
        get => _name;
        init => _name = value.ToLowerInvariant();
    }
}
