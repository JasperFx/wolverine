using CoreTests.Runtime;
using JasperFx.Core;
using NSubstitute;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

// GH-7132. The rules of a slot's wait for its old owner, without a database: while another live node still owns messages
// at the slot's addresses, the node that has just taken the slot reads and recovers nothing, at most for the
// StaleNodeTimeout
public class global_partition_catch_up_waits_for_the_old_owner_7132
{
    private const int ThisNode = 3;
    private const int TheOldOwner = 5;

    private readonly MockWolverineRuntime theRuntime = new();
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly LocalQueue theSlot = new("slot7132");
    private readonly Uri theCompanion = new("local://global-slot7132/");
    private readonly GlobalPartitionCatchUp theCatchUp;
    private readonly List<WolverineNode> theNodes = new();
    private int _handedBack;

    public global_partition_catch_up_waits_for_the_old_owner_7132()
    {
        theRuntime.DurabilitySettings.AssignedNodeNumber = ThisNode;
        theRuntime.DurabilitySettings.StaleNodeTimeout = 1.Minutes();

        theStore.Role.Returns(MessageStoreRole.Main);
        theStore.Uri.Returns(new Uri("wolverinedb://main"));
        theRuntime.StoresOverride = new MessageStoreCollection(theRuntime, [theStore], []);
        theRuntime.Storage.Nodes.LoadAllNodesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<WolverineNode>>(theNodes.ToArray()));

        ownersAre();
        theCatchUp = new GlobalPartitionCatchUp(theSlot, theRuntime);
    }

    private void ownersAre(params int[] owners)
    {
        theStore.FindOwnersOfIncomingAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>(owners));
    }

    private void aNode(int number, DateTimeOffset heartbeat)
    {
        theNodes.Add(new WolverineNode { NodeId = Guid.NewGuid(), AssignedNodeNumber = number, LastHealthCheck = heartbeat });
    }

    private Task<bool> beginAsync()
    {
        theCatchUp.Begin(recoversSlot: true, recoversCompanion: true, waitsForTheOldOwner: true);
        return theCatchUp.WaitForTheOldOwnerAsync([theSlot.Uri, theCompanion], () => Interlocked.Increment(ref _handedBack),
            CancellationToken.None);
    }

    private static async Task waitFor(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition() && DateTimeOffset.UtcNow < deadline) await Task.Delay(25);
        condition().ShouldBeTrue();
    }

    [Fact]
    public async Task no_wait_when_no_other_node_owns_anything_there()
    {
        (await beginAsync()).ShouldBeTrue();

        theCatchUp.WaitsForTheOldOwner.ShouldBeFalse();
    }

    [Fact]
    public async Task no_wait_for_rows_this_node_owns()
    {
        ownersAre(ThisNode);
        aNode(ThisNode, DateTimeOffset.UtcNow);

        (await beginAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task no_wait_for_a_node_that_counts_as_gone()
    {
        ownersAre(TheOldOwner);
        aNode(TheOldOwner, DateTimeOffset.UtcNow.Subtract(2.Minutes()));

        (await beginAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task no_wait_for_a_node_that_is_no_longer_in_the_node_table()
    {
        ownersAre(TheOldOwner);

        (await beginAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task waits_while_a_live_node_owns_messages_there_and_goes_on_once_it_has_handed_them_back()
    {
        ownersAre(TheOldOwner);
        aNode(TheOldOwner, DateTimeOffset.UtcNow);

        (await beginAsync()).ShouldBeFalse();
        theCatchUp.WaitsForTheOldOwner.ShouldBeTrue();
        theCatchUp.HoldsReads.ShouldBeTrue();

        // Nothing a recovery pass finds counts meanwhile
        theCatchUp.RecoveryFoundNothing(companion: false);
        theCatchUp.RecoveryFoundNothing(companion: true);
        var started = theCatchUp.StartRead(20);
        theCatchUp.FinishRead(started, 0);
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        // The old owner hands back
        ownersAre();
        await waitFor(() => !theCatchUp.WaitsForTheOldOwner);
        _handedBack.ShouldBe(1);
        theCatchUp.HoldsReads.ShouldBeTrue("nothing the old owner handed back has been recovered yet");

        theCatchUp.RecoveryFoundNothing(companion: false);
        theCatchUp.RecoveryFoundNothing(companion: true);
        theCatchUp.HoldsReads.ShouldBeFalse();

        started = theCatchUp.StartRead(20);
        theCatchUp.FinishRead(started, 0);
        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public async Task a_recovery_pass_that_started_before_the_wait_ended_does_not_count()
    {
        ownersAre(TheOldOwner);
        aNode(TheOldOwner, DateTimeOffset.UtcNow);

        (await beginAsync()).ShouldBeFalse();
        var tooEarly = theCatchUp.StartRecoveryPass();

        ownersAre();
        await waitFor(() => !theCatchUp.WaitsForTheOldOwner);

        theCatchUp.RecoveryFoundNothing(false, tooEarly);
        theCatchUp.RecoveryPassFinished(true, tooEarly);
        theCatchUp.HoldsReads.ShouldBeTrue();
    }

    [Fact]
    public void reads_wait_for_a_pass_of_each_address_whatever_it_found()
    {
        theCatchUp.Begin(recoversSlot: true, recoversCompanion: true);
        theCatchUp.HoldsReads.ShouldBeTrue();

        theCatchUp.RecoveryPassFinished(false, theCatchUp.StartRecoveryPass());
        theCatchUp.HoldsReads.ShouldBeTrue();

        // A pass that recovered messages, or could not read a store, lets the reads go on as well
        theCatchUp.RecoveryPassFinished(true, theCatchUp.StartRecoveryPass());
        theCatchUp.HoldsReads.ShouldBeFalse();
        theCatchUp.IsCaughtUp.ShouldBeFalse();
    }

    [Fact]
    public void a_slot_without_recovery_holds_no_read()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);

        theCatchUp.HoldsReads.ShouldBeFalse();
    }

    [Fact]
    public async Task the_wait_ends_after_the_stale_node_timeout()
    {
        theRuntime.DurabilitySettings.StaleNodeTimeout = 500.Milliseconds();
        ownersAre(TheOldOwner);
        aNode(TheOldOwner, DateTimeOffset.UtcNow.AddHours(1));

        (await beginAsync()).ShouldBeFalse();

        await waitFor(() => !theCatchUp.WaitsForTheOldOwner);
        _handedBack.ShouldBe(1);
    }

    [Fact]
    public async Task an_inbox_that_cannot_be_read_waits_until_the_stale_node_timeout()
    {
        theRuntime.DurabilitySettings.StaleNodeTimeout = 500.Milliseconds();
        theStore.FindOwnersOfIncomingAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<int>>>(_ => throw new TimeoutException("the database is down"));

        (await beginAsync()).ShouldBeFalse();

        await waitFor(() => !theCatchUp.WaitsForTheOldOwner);
    }

    [Fact]
    public async Task beginning_again_ends_the_last_wait()
    {
        ownersAre(TheOldOwner);
        aNode(TheOldOwner, DateTimeOffset.UtcNow);

        (await beginAsync()).ShouldBeFalse();

        // The slot is stopped, and taken again with nothing held
        theCatchUp.Stop();
        ownersAre();
        (await beginAsync()).ShouldBeTrue();

        await Task.Delay(GlobalPartitionCatchUp.HandBackRecheck * 3, TestContext.Current.CancellationToken);
        _handedBack.ShouldBe(0);
    }
}
