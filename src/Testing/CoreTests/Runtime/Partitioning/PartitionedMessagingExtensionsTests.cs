using Wolverine.ComplianceTests;
using Wolverine.Runtime.Partitioning;
using Xunit;
namespace CoreTests.Runtime.Partitioning;

public class PartitionedMessagingExtensionsTests
{
    private readonly ITestOutputHelper _output;
    private readonly MessagePartitioningRules theRules;

    public PartitionedMessagingExtensionsTests(ITestOutputHelper output)
    {
        _output = output;
        theRules = new MessagePartitioningRules(new());
        theRules.ByMessage<ICoffee>(x => x.Name);
    }

    [Fact]
    public void slot_for_processing_is_consistent()
    {
        var ids = new string[]
        {
            "78dd3ab8-9eb4-4eb5-847a-24d6b260e176", 
            "400b7814-00c6-448c-bd6f-a10f271ba68d", 
            "b1562605-180d-429d-a109-123519b5a8f8",
            "4ad3fb5e-bffc-4f86-9ba6-e72fce936495",
            "20e34ef4-7231-489a-a730-601b43b3a7d8"
        };

        var expected = new int[] { 4, 1, 1, 2, 3 };
        
        for (int i = 0; i < ids.Length; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Message = new Coffee2(ids[i]);
            var slot = envelope.SlotForProcessing(5, theRules);
            slot.ShouldBe(expected[i]);
        }
   
    }
    
    
    [Fact]
    public void slot_for_sending_is_consistent()
    {
        var ids = new string[]
        {
            "78dd3ab8-9eb4-4eb5-847a-24d6b260e176", 
            "400b7814-00c6-448c-bd6f-a10f271ba68d", 
            "b1562605-180d-429d-a109-123519b5a8f8",
            "4ad3fb5e-bffc-4f86-9ba6-e72fce936495",
            "20e34ef4-7231-489a-a730-601b43b3a7d8"
        };

        var expected = new int[] { 3, 2, 3, 1, 4 };
        
        for (int i = 0; i < ids.Length; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Message = new Coffee2(ids[i]);
            var slot = envelope.SlotForSending(5, theRules);
            _output.WriteLine($"{i} was {slot}");
            
            slot.ShouldBe(expected[i]);
        }
   
    }

    // GH-6862: a message with no group id goes to a random slot, and every slot -- the last one
    // included -- has to be reachable. 4,000 picks over at most 9 slots miss a slot with a
    // probability below 1e-200, so this is deterministic in practice.
    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    public void ungrouped_messages_reach_every_slot_including_the_last(int slotCount)
    {
        var forProcessing = new int[slotCount];
        var forSending = new int[slotCount];

        for (var i = 0; i < 4000; i++)
        {
            // No grouping rule covers this message and it has no explicit GroupId
            var envelope = ObjectMother.Envelope();
            envelope.Message = new UngroupedMessage();

            var processingSlot = envelope.SlotForProcessing(slotCount, theRules);
            processingSlot.ShouldBeInRange(0, slotCount - 1);
            forProcessing[processingSlot]++;

            var sendingSlot = envelope.SlotForSending(slotCount, theRules);
            sendingSlot.ShouldBeInRange(0, slotCount - 1);
            forSending[sendingSlot]++;
        }

        for (var slot = 0; slot < slotCount; slot++)
        {
            forProcessing[slot].ShouldBeGreaterThan(0, $"SlotForProcessing never picked slot {slot} of {slotCount}");
            forSending[slot].ShouldBeGreaterThan(0, $"SlotForSending never picked slot {slot} of {slotCount}");
        }
    }

    public record UngroupedMessage;

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    public void valid_number_of_processing_slots_happy_path(int slotCount)
    {
        slotCount.AssertIsValidNumberOfProcessingSlots();
    }
    
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public void invalid_number_of_processing_slots_happy_path(int slotCount)
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
        {
            slotCount.AssertIsValidNumberOfProcessingSlots();
        });
    }
}