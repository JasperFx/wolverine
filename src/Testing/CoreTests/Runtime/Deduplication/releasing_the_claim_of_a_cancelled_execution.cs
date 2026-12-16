using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Xunit;

namespace CoreTests.Runtime.Deduplication;

// The generated failure path releases the claim with the execution's own token. When cancelling that token is
// what failed the execution, e.g. a SkipWhileRunning() occurrence at shutdown, the release must still happen.
public class releasing_the_claim_of_a_cancelled_execution
{
    [Fact]
    public async Task the_claim_is_released_although_the_execution_was_cancelled()
    {
        var store = Substitute.For<IDeduplicationStore>();
        var runtime = new MockWolverineRuntime();
        runtime.Storage.Deduplication.Returns(store);
        var deduplicator = new MessageDeduplicator(runtime, NullLogger<MessageDeduplicator>.Instance);

        await deduplicator.ReleaseAsync("cancelled", null, new CancellationToken(canceled: true));

        await store.Received(1).ReleaseAsync("cancelled", Arg.Is<CancellationToken>(x => !x.IsCancellationRequested));
    }
}
