using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace ItemService.Items;

public static class CreateItemCommandHandler
{
    #region sample_handler_using_efcore
    // AutoApplyTransactions() in Program.cs sees the DbContext argument, and wraps
    // this handler in EF Core transactional middleware: it calls SaveChangesAsync()
    // and commits the cascaded ItemCreated through the outbox in the same transaction
    public static ItemCreated Handle(
        // This would be the message
        CreateItemCommand command,

        // Any other arguments are assumed
        // to be service dependencies
        ItemsDbContext db)
    {
        // Create a new Item entity
        var item = new Item
        {
            Id = Guid.CreateVersion7(),
            Name = command.Name
        };

        // Add the item to the current
        // DbContext unit of work
        db.Items.Add(item);

        // This event being returned
        // by the handler will be automatically sent
        // out as a "cascading" message
        return new ItemCreated(item.Id);
    }

    #endregion
}

public record CreateItemWithDbContextNotIntegratedWithOutbox(string Name);

public static class CreateItemWithDbContextNotIntegratedWithOutboxHandler
{
    // The same handler against the DbContext registered without Wolverine's integration
    public static ItemCreated Handle(CreateItemWithDbContextNotIntegratedWithOutbox command, ItemsDbContextWithoutOutbox db)
    {
        var item = new Item { Id = Guid.CreateVersion7(), Name = command.Name };
        db.Items.Add(item);
        return new ItemCreated(item.Id);
    }
}
