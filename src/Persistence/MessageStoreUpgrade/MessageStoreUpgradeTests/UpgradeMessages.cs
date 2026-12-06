namespace MessageStoreUpgrade;

// GH-6209. Compiled into both the Wolverine 6.x seeder and the 7.0 upgrade tests, so the rows 6.x writes carry the
// message type names 7.0 handles. Nothing Wolverine-specific in here: it has to compile against both versions.

/// <summary>Scheduled and stored for the durable local queue "upgrade"</summary>
public record UpgradeReminder(string Id);

/// <summary>A second message type on the same local queue, for cancelling by message type</summary>
public record UpgradeNotice(string Id);

/// <summary>Sent through the durable outbox to a TCP endpoint, which has no native scheduling</summary>
public record UpgradeOutbound(string Id);

public static class UpgradeNames
{
    public const string LocalQueue = "upgrade";

    /// <summary>The group id the seeder schedules its messages with. 6.x keeps it in the envelope body only</summary>
    public const string SixGroup = "booking/6x";

    /// <summary>The group id the 7.0 tests schedule with</summary>
    public const string SevenGroup = "booking/7x";
}
