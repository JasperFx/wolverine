using Wolverine.Http;
using Wolverine.Persistence;

namespace InMemoryMediator.Items;

#region sample_inmemorymediator_http_endpoint
public static class ItemEndpoints
{
    // The first value in the tuple is the HTTP response, a 201 with a Location header.
    // ItemCreated is published and the Insert<Item> is saved, the same as in ItemHandler
    [WolverinePost("/items")]
    public static (CreationResponse<Guid>, ItemCreated, Insert<Item>) Post(CreateItemCommand command)
    {
        var item = new Item
        {
            Id = Guid.CreateVersion7(),
            Name = command.Name
        };

        return (
            new CreationResponse<Guid>($"/items/{item.Id}", item.Id),
            new ItemCreated(item.Id),
            Storage.Insert(item));
    }
}
#endregion
