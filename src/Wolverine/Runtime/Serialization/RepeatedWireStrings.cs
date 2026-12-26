using System.Text;

namespace Wolverine.Runtime.Serialization;

/// <summary>
///     Hands back one shared instance of the strings that nearly every serialized envelope repeats: the header keys,
///     the content type, the message type, the source and the destination. Reading each of them as a new string was
///     the largest allocation of receiving an envelope.
///     <para>
///     The cache is bounded, in the number of entries and in the length of each, and a new value replaces an old
///     one, so values chosen by a sender can only cost a lookup. It needs no lock: an entry never changes the text it
///     was created with, and a lost race merely reads the string again.
///     </para>
/// </summary>
internal static class RepeatedWireStrings
{
    internal const int MaximumLength = 128;
    private const int Slots = 1024;

    private static readonly Entry?[] _entries = new Entry?[Slots];

    /// <summary>
    ///     Reads the next string exactly as <see cref="BinaryReader.ReadString" /> does. Only for values that repeat
    ///     from one envelope to the next: an id would push the useful entries out.
    /// </summary>
    public static string ReadString(BinaryReader reader)
    {
        Span<byte> buffer = stackalloc byte[MaximumLength];
        return tryReadShort(reader, buffer, out var utf8) ? find(utf8).Value : reader.ReadString();
    }

    /// <summary>
    ///     The next string as an absolute <see cref="Uri" />, which is immutable and so can be shared as well. When
    ///     the text is not one, <paramref name="uri" /> is null and <paramref name="text" /> has what was read.
    /// </summary>
    public static void ReadUri(BinaryReader reader, out Uri? uri, out string text)
    {
        Span<byte> buffer = stackalloc byte[MaximumLength];
        if (!tryReadShort(reader, buffer, out var utf8))
        {
            text = reader.ReadString();
            Uri.TryCreate(text, UriKind.Absolute, out uri);
            return;
        }

        var entry = find(utf8);
        text = entry.Value;
        uri = entry.Uri;
        if (uri == null && Uri.TryCreate(text, UriKind.Absolute, out uri))
        {
            // Finish parsing before other listeners can use this Uri. ToString can skip
            // creating the host string for a canonical DNS name, so ask for it too.
            _ = uri.ToString();
            _ = uri.Host;
            entry.Uri = uri;
        }
    }

    /// <summary>
    ///     The next string as a <see cref="Guid" />, without creating the string. False when it is not one.
    /// </summary>
    public static bool TryReadGuid(BinaryReader reader, out Guid value)
    {
        Span<byte> buffer = stackalloc byte[MaximumLength];
        if (!tryReadShort(reader, buffer, out var utf8))
        {
            return Guid.TryParse(reader.ReadString(), out value);
        }

        Span<char> chars = stackalloc char[MaximumLength];
        return Guid.TryParse(chars[..Encoding.UTF8.GetChars(utf8, chars)], out value);
    }

    // Leaves the reader where it was when the string is empty, longer than the buffer or malformed, so that
    // BinaryReader.ReadString handles it, and reports it, in its own way
    private static bool tryReadShort(BinaryReader reader, Span<byte> buffer, out ReadOnlySpan<byte> utf8)
    {
        var stream = reader.BaseStream;
        var start = stream.Position;
        var length = reader.Read7BitEncodedInt();

        if (length <= 0 || length > buffer.Length || length > stream.Length - stream.Position)
        {
            stream.Position = start;
            utf8 = default;
            return false;
        }

        stream.ReadExactly(buffer[..length]);
        utf8 = buffer[..length];
        return true;
    }

    private static Entry find(ReadOnlySpan<byte> utf8)
    {
        var hash = new HashCode();
        hash.AddBytes(utf8);
        var slot = hash.ToHashCode() & (Slots - 1);

        // Two places for each string, so that two strings in constant use do not evict one another
        var first = _entries[slot];
        if (first != null && utf8.SequenceEqual(first.Utf8)) return first;

        var second = _entries[slot ^ 1];
        if (second != null && utf8.SequenceEqual(second.Utf8)) return second;

        var entry = new Entry(utf8.ToArray(), Encoding.UTF8.GetString(utf8));
        if (first != null) _entries[slot ^ 1] = first;
        _entries[slot] = entry;
        return entry;
    }

    private sealed class Entry(byte[] utf8, string value)
    {
        public readonly byte[] Utf8 = utf8;
        public readonly string Value = value;
        public volatile Uri? Uri;
    }
}
