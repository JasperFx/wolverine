using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;
using Wolverine.Marten;

namespace TodoWebService;

public record CreateTodoListRequest(string Title);

public record TodoListCreated(Guid ListId, string Title);

// An event sourced aggregate, built from its TodoListCreated event
public class TodoList
{
    public Guid Id { get; set; }
    public string Title { get; set; } = null!;

    public static TodoList Create(TodoListCreated created) => new() { Id = created.ListId, Title = created.Title };
}

public record TodoCreationResponse(Guid ListId) : CreationResponse("/api/todo-lists/" + ListId);

#region sample_using_start_stream_side_effect
public static class TodoListEndpoint
{
    [WolverinePost("/api/todo-lists")]
    public static (TodoCreationResponse, IStartStream) CreateTodoList(
        CreateTodoListRequest request
    )
    {
        var listId = Guid.CreateVersion7();
        var result = new TodoListCreated(listId, request.Title);
        var startStream = MartenOps.StartStream<TodoList>(listId, result);

        return (new TodoCreationResponse(listId), startStream);
    }
}

#endregion

public static class GetTodoListEndpoint
{
    // [ReadAggregate] builds the TodoList from its events, or writes a 404
    [WolverineGet("/api/todo-lists/{id}")]
    public static TodoList Get([ReadAggregate] TodoList list) => list;
}
