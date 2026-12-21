namespace Wolverine.Attributes;

#region sample_deliverwithinattribute
/// <summary>
///     Directs Wolverine that any message of this type must be
///     delivered within the supplied number of seconds, or it
///     should be discarded
/// </summary>
public class DeliverWithinAttribute : ModifyEnvelopeAttribute
{
    private readonly int _seconds;

    public DeliverWithinAttribute(int seconds)
    {
        _seconds = seconds;
    }

    public override void Modify(Envelope envelope)
    {
        // GH-6821: the application's clock, which MessageRoute stamps on every outgoing envelope.
        // wall clock: only an envelope modified outside routing has no Clock
        envelope.DeliverBy = (envelope.Clock?.GetUtcNow() ?? DateTimeOffset.UtcNow).AddSeconds(_seconds);
    }
}

#endregion