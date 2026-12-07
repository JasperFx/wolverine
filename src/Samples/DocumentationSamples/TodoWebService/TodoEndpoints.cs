using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace TodoWebService;

public static class TodoEndpoints
{
    #region sample_get_to_json
    [WolverineGet("/todoitems")]
    public static Task<IReadOnlyList<Todo>> Get(IQuerySession session)
        => session.Query<Todo>().ToListAsync();

    #endregion

    [WolverineGet("/todoitems/complete")]
    public static Task<IReadOnlyList<Todo>> GetComplete(IQuerySession session)
        => session.Query<Todo>().Where(x => x.IsComplete).ToListAsync();

    #region sample_gettodo
    // [Entity] loads the Todo by the "id" route argument, and Wolverine
    // writes a 404 when there isn't one, so there's no code noise for that
    // case and OpenAPI still knows about both the 200 and the 404
    [WolverineGet("/todoitems/{id}")]
    public static Todo GetTodo([Entity] Todo todo) => todo;

    #endregion

    #region sample_posting_new_todo_with_middleware
    [WolverinePost("/todoitems")]
    public static (CreationResponse<Guid>, TodoCreated, IStorageAction<Todo>) Create(CreateTodo command)
    {
        var todo = new Todo { Id = Guid.CreateVersion7(), Name = command.Name };

        return (
            // The 201 response, with a Location header
            new CreationResponse<Guid>($"/todoitems/{todo.Id}", todo.Id),

            // An event to be processed later in the background. A "cascaded" message
            // goes through Wolverine's transactional outbox, so it's only sent
            // once the new Todo has been committed
            new TodoCreated(todo.Id),

            // Store the new Todo. Wolverine's Marten transactional middleware
            // commits it, so there's no SaveChangesAsync() call here
            Storage.Insert(todo));
    }

    #endregion

    [WolverineDelete("/todoitems/{id}")]
    public static IStorageAction<Todo> Delete([Entity] Todo todo) => Storage.Delete(todo);
}

#region sample_updatetodoendpoint
public static class UpdateTodoEndpoint
{
    // Wolverine calls this before the endpoint method. Anything other than
    // WolverineContinue.NoProblems stops the request with a 400 and these ProblemDetails
    public static ProblemDetails Validate(UpdateTodo command)
        => string.IsNullOrWhiteSpace(command.Name)
            ? new ProblemDetails { Detail = "A Todo needs a name", Status = 400 }
            : WolverineContinue.NoProblems;

    // [Entity] loads the Todo, or stops the request with a 404 if it doesn't exist
    [WolverinePut("/todoitems/{id}")]
    public static IStorageAction<Todo> Put(UpdateTodo command, [Entity] Todo todo)
    {
        todo.Name = command.Name;
        todo.IsComplete = command.IsComplete;
        return Storage.Update(todo);
    }
}

#endregion
