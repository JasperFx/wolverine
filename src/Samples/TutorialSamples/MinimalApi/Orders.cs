using Marten;

namespace TutorialSamples.MinimalApi;

public class Order
{
    public Guid Id { get; set; }
    public string ProductName { get; set; } = "";
    public string? CustomerEmail { get; set; }
}

public record CreateOrder(string ProductName, string? CustomerEmail = null);
public record UpdateOrder(Guid Id, string ProductName);
public record DeleteOrder(Guid Id);
public record OrderConfirmation(string ProductName);

public record OrderCreated(Guid OrderId);
public record NotifyWarehouse(Guid OrderId);
public record SendConfirmationEmail(string? Address);

public interface IOrderRepository
{
    Task<Order?> GetByIdAsync(Guid id);
    Task SaveAsync(Order order);
    Task<IReadOnlyList<Order>> GetPageAsync(int page, int pageSize, CancellationToken token);
}

public class OrderRepository(IDocumentSession session) : IOrderRepository
{
    public Task<Order?> GetByIdAsync(Guid id) => session.LoadAsync<Order>(id);

    public async Task SaveAsync(Order order)
    {
        session.Store(order);
        await session.SaveChangesAsync();
    }

    public Task<IReadOnlyList<Order>> GetPageAsync(int page, int pageSize, CancellationToken token)
        => session.Query<Order>().OrderBy(x => x.ProductName)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(token);
}

// Where the messages of these samples go
public static class OrderMessageHandler
{
    public static void Handle(OrderCreated message) { }
    public static void Handle(NotifyWarehouse message) { }
    public static void Handle(SendConfirmationEmail message) { }
}

// For MapPostToWolverine() and its siblings
public static class OrderCommandHandler
{
    public static OrderConfirmation Handle(CreateOrder command) => new(command.ProductName);

    public static void Handle(UpdateOrder command, IDocumentSession session)
        => session.Store(new Order { Id = command.Id, ProductName = command.ProductName });

    public static void Handle(DeleteOrder command, IDocumentSession session)
        => session.Delete<Order>(command.Id);
}
