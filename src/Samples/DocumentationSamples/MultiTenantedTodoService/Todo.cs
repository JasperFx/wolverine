using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Persistence;

namespace MultiTenantedTodoService;

// Every tenant has its own database, so there's nothing tenant specific about the document
public class Todo
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public bool IsComplete { get; set; }
}

public record CreateTodo(string Name);

public record DeleteTodo(Guid Id);

public record TodoCreated(Guid Id);

// The message handlers, for invoking or publishing these commands for a tenant
// with IMessageBus. The HTTP endpoints in TodoEndpoints.cs don't need them
public static class CreateTodoHandler
{
    // Wolverine opens the Marten session for the message's tenant, so the Todo
    // lands in that tenant's database, and TodoCreated carries the same tenant id
    public static (TodoCreated, IStorageAction<Todo>) Handle(CreateTodo command)
    {
        var todo = new Todo { Id = Guid.CreateVersion7(), Name = command.Name };
        return (new TodoCreated(todo.Id), Storage.Insert(todo));
    }
}

public static class DeleteTodoHandler
{
    public static IStorageAction<Todo> Handle(DeleteTodo command, [Entity] Todo todo) => Storage.Delete(todo);
}

public static class TodoCreatedHandler
{
    public static void Handle(TodoCreated created, IMessageContext context, ILogger logger)
    {
        logger.LogInformation("Todo {Id} was created for tenant {TenantId}", created.Id, context.TenantId);
    }
}
