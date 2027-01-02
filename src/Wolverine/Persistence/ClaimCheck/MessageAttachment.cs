namespace Wolverine.Persistence;

/// <summary>
/// A file that travels with a message: its name, and where its content is in the <see cref="IClaimCheckStore"/>.
/// </summary>
/// <param name="Name">What the file is called on its message. Unique there, and case sensitive.</param>
/// <param name="Token">Refers to the content, for example to delete it with <see cref="IClaimCheckStore.DeleteAsync"/>.</param>
public sealed record MessageAttachment(string Name, ClaimCheckToken Token)
{
    /// <summary>MIME content type of the file.</summary>
    public string ContentType => Token.ContentType;

    /// <summary>Size of the file in bytes.</summary>
    public long Length => Token.Length;
}
