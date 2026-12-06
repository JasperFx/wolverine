using JasperFx.Core;

namespace Wolverine;

/// <summary>
/// The id generators behind <see cref="EnvelopeIdGeneration.NewId"/> and
/// <see cref="EnvelopeIdGeneration.NewIdSqlServerOrder"/>, both from JasperFx's <see cref="SequentialGuid"/>.
/// </summary>
/// <remarks>
/// <see cref="SequentialGuid"/> keeps NewId's layout (a 100 ns timestamp, a 6-byte worker id and a 16-bit
/// sequence), but its worker id is 6 random bytes drawn once per process rather than the machine's network
/// identity, so two processes on one machine (or two containers that share a network identity) do not draw the
/// same ids. It writes the sequence big-endian in both orders, so more than 256 ids in one 100 ns tick still sort
/// in the order they were drawn (GH-5626). Both orders come from one shared generator, so ids of either order are
/// unique against each other.
/// </remarks>
internal static class EnvelopeIds
{
    /// <summary>
    /// Ordered by time the way .NET and PostgreSQL compare GUIDs
    /// </summary>
    public static Guid NextSequentialGuid() => SequentialGuid.NextPostgresOrder();

    /// <summary>
    /// Ordered by time the way SQL Server compares a <c>uniqueidentifier</c>
    /// </summary>
    public static Guid NextGuid() => SequentialGuid.NextSqlServerOrder();

    private static readonly byte[] _scheduledSendMask = new Guid("6a1f4c2e-9b7d-4e85-a3c1-5d27f0e8b941").ToByteArray();

    /// <summary>
    /// GH-6187. The id of the wrapper envelope that holds a scheduled send in Wolverine's own store until it is due,
    /// derived from the real envelope's id. Cancelling or rescheduling by the real message's id can then find the
    /// stored wrapper without reading every wrapper's body. Every byte is changed, so the wrapper id can never be the
    /// real envelope's id or land next to another id a sequential generator draws.
    /// </summary>
    public static Guid ScheduledSendWrapperIdFor(Guid envelopeId)
    {
        Span<byte> bytes = stackalloc byte[16];
        envelopeId.TryWriteBytes(bytes);
        for (var i = 0; i < 16; i++)
        {
            bytes[i] ^= _scheduledSendMask[i];
        }

        return new Guid(bytes);
    }
}
