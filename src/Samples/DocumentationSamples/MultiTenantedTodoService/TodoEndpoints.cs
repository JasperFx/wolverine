using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Marten;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace MultiTenantedTodoService;

// Every route starts with the {tenant} argument that Program.cs tells Wolverine to read the tenant
// id from, and the IQuerySession or IDocumentSession Wolverine opens is for that tenant's database
public static class TodoEndpoints
{
    #region sample_get_all_todos
    // The "tenant" route argument would be the route
    [WolverineGet("/todoitems/{tenant}")]
    public static Task<IReadOnlyList<Todo>> Get(string tenant, IQuerySession session)
    {
        return session.Query<Todo>().ToListAsync();
    }

    #endregion

    [WolverineGet("/todoitems/{tenant}/complete")]
    public static Task<IReadOnlyList<Todo>> GetComplete(IQuerySession session)
        => session
            .Query<Todo>()
            .Where(x => x.IsComplete)
            .ToListAsync();

    // [Entity] loads the Todo from the tenant's database, or writes a 404
    [WolverineGet("/todoitems/{tenant}/{id}")]
    public static Todo GetTodo([Entity] Todo todo) => todo;

    #region sample_calling_invoke_for_tenant_async_with_expected_result
    [WolverinePost("/todoitems/{tenant}")]
    public static (CreationResponse<TodoCreated>, IStorageAction<Todo>) Create(
        // Only need this to express the location of the newly created
        // Todo object
        string tenant,
        CreateTodo command)
    {
        var todo = new Todo { Id = Guid.CreateVersion7(), Name = command.Name };

        return (
            CreationResponse.For(new TodoCreated(todo.Id), $"/todoitems/{tenant}/{todo.Id}"),

            // Inserted into the detected tenant's database by
            // Wolverine's transactional middleware
            Storage.Insert(todo));
    }

    #endregion

    #region sample_invoke_for_tenant
    // While this is still valid....
    [WolverineDelete("/todoitems/{tenant}/{id}/longhand")]
    public static async Task Delete(
        string tenant,
        Guid id,
        IMessageBus bus)
    {
        // Invoke inline for the specified tenant
        await bus.InvokeForTenantAsync(tenant, new DeleteTodo(id));
    }

    // Wolverine.HTTP detects the tenant id itself, so
    // this short hand works without the extra jump through
    // "Wolverine as Mediator"
    [WolverineDelete("/todoitems/{tenant}/{id}")]
    public static IStorageAction<Todo> Delete([Entity] Todo todo)
    {
        // Just say this document is to be deleted,
        // and Wolverine middleware takes care of the rest
        // including the multi-tenancy detection
        return Storage.Delete(todo);
    }

    #endregion
}
