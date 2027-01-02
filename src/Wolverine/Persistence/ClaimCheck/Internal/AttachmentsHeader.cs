using System.Globalization;

namespace Wolverine.Persistence.ClaimCheck.Internal;

/// <summary>
/// Reads and writes <see cref="ClaimCheckHeaders.AttachmentsHeaderName"/>: one entry for each file, separated by
/// commas, of <c>{name}|{id}|{contentType}|{length}</c>. The text is percent-encoded, so a file name can be in any
/// language and the header is still ASCII, which is all that some transports carry.
/// </summary>
internal static class AttachmentsHeader
{
    private const char EntrySeparator = ',';
    private const char FieldSeparator = '|';

    public static void Add(Dictionary<string, string?> headers, MessageAttachment attachment)
    {
        var entry = string.Join(FieldSeparator,
            Uri.EscapeDataString(attachment.Name),
            Uri.EscapeDataString(attachment.Token.Id),
            Uri.EscapeDataString(attachment.ContentType),
            attachment.Length.ToString(CultureInfo.InvariantCulture));

        headers[ClaimCheckHeaders.AttachmentsHeaderName] =
            headers.TryGetValue(ClaimCheckHeaders.AttachmentsHeaderName, out var existing) &&
            !string.IsNullOrEmpty(existing)
                ? existing + EntrySeparator + entry
                : entry;
    }

    public static IReadOnlyList<MessageAttachment> Read(IReadOnlyDictionary<string, string?> headers)
    {
        if (!headers.TryGetValue(ClaimCheckHeaders.AttachmentsHeaderName, out var value) ||
            string.IsNullOrEmpty(value))
        {
            return [];
        }

        var attachments = new List<MessageAttachment>();
        foreach (var entry in value.Split(EntrySeparator))
        {
            // More fields than there are today is a newer sender, whose extra ones are of no use here
            var fields = entry.Split(FieldSeparator);
            if (fields.Length < 4 ||
                !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            {
                throw new FormatException(
                    $"Header '{ClaimCheckHeaders.AttachmentsHeaderName}' has an entry that is not an attachment: '{entry}'.");
            }

            attachments.Add(new MessageAttachment(
                Uri.UnescapeDataString(fields[0]),
                new ClaimCheckToken(Uri.UnescapeDataString(fields[1]), Uri.UnescapeDataString(fields[2]), length)));
        }

        return attachments;
    }
}
