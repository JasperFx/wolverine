using Shouldly;
using Wolverine.Configuration;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

public class determining_valid_response_types
{
    [Theory]
    [InlineData(typeof(ItemCreated), true)]
    [InlineData(typeof(string), true)]
    [InlineData(typeof(Events), false)]
    [InlineData(typeof(OutgoingMessages), false)]
    [InlineData(typeof(IAsyncEnumerable<object>), false)]
    [InlineData(typeof(IEnumerable<object>), false)]
    [InlineData(typeof(object[]), false)]
    [InlineData(typeof(SpecialReturnType), false)]
    // GH-5684. A collection of side effects is executed, not written out as the response body
    [InlineData(typeof(IEnumerable<IMartenOp>), false)]
    [InlineData(typeof(List<IMartenOp>), false)]
    [InlineData(typeof(IMartenOp[]), false)]
    [InlineData(typeof(List<ItemCreated>), true)]
    // GH-6647. Wolverine's non-body return types: an endpoint returning one of these first answers 204
    [InlineData(typeof(EventsToAppend), false)]
    [InlineData(typeof(ISideEffect), false)]
    [InlineData(typeof(IMartenOp), false)]
    [InlineData(typeof(StoreDoc<ItemCreated>), false)]
    [InlineData(typeof(IStartStream), false)]
    [InlineData(typeof(IStorageAction<ItemCreated>), false)]
    [InlineData(typeof(Insert<ItemCreated>), false)]
    [InlineData(typeof(UnitOfWork<ItemCreated>), false)]
    [InlineData(typeof(AppendEvents), false)]
    [InlineData(typeof(StartStream), false)]
    // ...but the response types that carry a body stay bodies
    [InlineData(typeof(CreationResponse), true)]
    [InlineData(typeof(AcceptResponse), true)]
    public void is_valid_response_type(Type type, bool canBeResponse)
    {
        HttpChain.IsValidResponseType(type).ShouldBe(canBeResponse);
    }

    public class SpecialReturnType : IWolverineReturnType;
}