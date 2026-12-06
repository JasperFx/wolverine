using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace ItemService.Items;

public class Item
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}

public record CreateItemCommand(string Name);

// Cascaded from every way of creating an item in this sample
public record ItemCreated(Guid Id);

public static class ItemCreatedHandler
{
    public static void Handle(ItemCreated @event, ILogger logger)
        => logger.LogInformation("You created a new item with id {ItemId}", @event.Id);
}
