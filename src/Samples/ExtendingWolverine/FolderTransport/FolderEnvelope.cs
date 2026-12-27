using Wolverine;

namespace FolderTransport;

#region sample_folder_envelope

/// <summary>
/// An incoming envelope that remembers the delivery it came from, so that it can be settled later, on any thread
/// </summary>
public class FolderEnvelope : Envelope
{
    public FolderEnvelope(string receipt)
    {
        Receipt = receipt;
    }

    public string Receipt { get; }
}

#endregion
