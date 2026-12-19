using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence;

namespace InMemoryMediator.Items;

public record CreateItemCommand(string Name);

public record ItemCreated(Guid Id);

#region sample_inmemorymediator_items
public static class ItemHandler
{
    // A pure function: it takes the message and says what should happen.
    // Wolverine's EF Core middleware (AutoApplyTransactions() in Program.cs)
    // saves the new Item, and sends the ItemCreated event through the outbox
    // when the transaction commits
    public static (ItemCreated, Insert<Item>) Handle(CreateItemCommand command)
    {
        // Create a new Item entity
        var item = new Item
        {
            Id = Guid.CreateVersion7(),
            Name = command.Name
        };

        // The ItemCreated event being returned is automatically
        // sent out as a "cascading" message, and the Insert<Item>
        // adds the item to the ItemsDbContext unit of work
        return (new ItemCreated(item.Id), Storage.Insert(item));
    }
}
#endregion

#region sample_inmemorymediator_itemcreated_handler
// Anybody who cares that a new Item was created
public static class ItemCreatedHandler
{
    public static void Handle(ItemCreated @event, ILogger logger)
        => logger.LogInformation("You created a new item with id {Id}", @event.Id);
}
#endregion
