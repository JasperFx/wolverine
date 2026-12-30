using ActorTests.Specs.TwoOwners;
using Bobcat;
using JasperFx.Core;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

/// <summary>
///     An auction whose slot two nodes own. This is one of them; the other is played by what it does to the message store,
///     behind the back of this one, which keeps the copy it has in memory
/// </summary>
public abstract class TwoOwnersSpec(TwoOwnersSpecHost app) : ActorSpec(app)
{
    protected readonly Guid theAuction = Guid.NewGuid();

    protected IActorStore theStore => App.Host.GetRuntime().Storage.Actors;

    protected string theUri => UriOf(typeof(Auction), theAuction).ToString();

    [Given("the other node has closed the auction {id}, which this node does not know")]
    public async Task GivenTheOtherNodeClosed(Guid id)
    {
        var storage = await SagaSupport<Guid, Auction>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage)
        {
            await storage.DeleteAsync((await storage.LoadAsync(id, CancellationToken.None))!, CancellationToken.None);
            await storage.SaveChangesAsync(CancellationToken.None);
        }

        await theStore.CompleteAsync(theUri, Clock.GetUtcNow(), null, CancellationToken.None);
    }

    protected async Task savedByTheOtherNodeAsync(Guid id, Action<Auction> change)
    {
        var storage = await SagaSupport<Guid, Auction>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage)
        {
            var auction = (await storage.LoadAsync(id, CancellationToken.None))!;
            change(auction);
            await storage.UpdateAsync(auction, CancellationToken.None);
            await storage.SaveChangesAsync(CancellationToken.None);
        }
    }
}
