using Wolverine.ComplianceTests;
using Wolverine.Runtime.Scheduled;
using Xunit;

namespace CoreTests.Runtime.Scheduled;

// GH-6187. A scheduled send held in Wolverine's store is wrapped, and the wrapper's id is derived from the real
// envelope's, so cancelling by the real id finds it
public class scheduled_send_wrapper_ids
{
    [Fact]
    public void the_wrapper_id_is_derived_from_the_real_envelope_id()
    {
        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddHours(1);

        var wrapper = envelope.ForScheduledSend(null);

        wrapper.Id.ShouldNotBe(envelope.Id);
        wrapper.Id.ShouldBe(EnvelopeIds.ScheduledSendWrapperIdFor(envelope.Id));
        wrapper.Message.ShouldBeSameAs(envelope);
    }

    [Fact]
    public void every_byte_differs_from_the_real_id()
    {
        var id = Guid.NewGuid();
        var real = id.ToByteArray();
        var derived = EnvelopeIds.ScheduledSendWrapperIdFor(id).ToByteArray();

        for (var i = 0; i < 16; i++)
        {
            derived[i].ShouldNotBe(real[i]);
        }

        EnvelopeIds.ScheduledSendWrapperIdFor(id).ShouldBe(EnvelopeIds.ScheduledSendWrapperIdFor(id));
    }
}
