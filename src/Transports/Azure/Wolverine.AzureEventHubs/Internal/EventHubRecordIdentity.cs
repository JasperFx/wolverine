using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Derives the id of an event that arrives without one from its place in the hub, so the durable inbox recognizes a
/// redelivery of it. Uses the sequence number, because geo-replication changes the format of offsets.
///
/// <para>The id is a version 5 UUID (RFC 9562) over the broker, hub, consumer group, partition, sequence number and
/// enqueued time. The consumer group is part of it because two groups must each handle the event once. The enqueued time
/// is, because a hub that is deleted and created again numbers its events from zero again, and the inbox would discard
/// new events as duplicates of the old hub's.</para>
/// </summary>
internal sealed class EventHubRecordIdentity
{
    /// <summary>
    /// Never change this: events still retained in a durable inbox would be handled again after the upgrade
    /// </summary>
    internal static readonly Guid Namespace = new("8d1f3a52-6c0e-4b7b-9a45-27e1c6f0b93d");

    private const int NamespaceLength = 16;
    private readonly byte[] _prefix;

    public EventHubRecordIdentity(string broker, string hubName, string consumerGroup)
    {
        using var prefix = new MemoryStream();
        prefix.Write(Namespace.ToByteArray(bigEndian: true));
        writeComponent(prefix, broker);
        writeComponent(prefix, hubName);
        writeComponent(prefix, consumerGroup);
        _prefix = prefix.ToArray();
    }

    public Guid IdFor(string partitionId, long sequenceNumber, DateTimeOffset enqueuedTime)
    {
        using var name = new MemoryStream(_prefix.Length + 32);
        name.Write(_prefix);
        writeComponent(name, partitionId);

        Span<byte> number = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(number, sequenceNumber);
        name.Write(number);
        BinaryPrimitives.WriteInt64BigEndian(number, enqueuedTime.UtcTicks);
        name.Write(number);

        // SHA-1 is what the RFC prescribes for version 5. This is an identifier, not a security boundary
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        SHA1.HashData(name.GetBuffer().AsSpan(0, (int)name.Length), hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash[..NamespaceLength], bigEndian: true);
    }

    // Length prefixed, so that no two different sets of names run together into the same bytes
    private static void writeComponent(MemoryStream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }
}
