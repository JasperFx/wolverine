using Alba;
using IntegrationTests;
using Marten;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TutorialSamples;
using Wolverine;

namespace MultiTenantedTodoService.Tests;

public class AppFixture : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = TutorialHost.CreateBuilder();

        // The connection strings that appsettings.json or Aspire would supply: Wolverine's
        // main database, and a database for each tenant
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:postgres"] = database("tutorial_todos_main"),
            ["ConnectionStrings:tenant1"] = database("tutorial_todos_tenant1"),
            ["ConnectionStrings:tenant2"] = database("tutorial_todos_tenant2"),
            ["ConnectionStrings:tenant3"] = database("tutorial_todos_tenant3")
        });

        TodoServiceProgram.Configure(builder);
        builder.Services.ConfigureWolverine(opts => opts.OnlyDiscover("MultiTenantedTodoService"));

        Host = await AlbaHost.For(builder, app =>
            TodoServiceProgram.MapEndpoints(app, opts => opts.OnlyDiscover("MultiTenantedTodoService")));
    }

    private static string database(string name)
        => new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = name }.ConnectionString;

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public abstract class IntegrationContext(AppFixture fixture) : IAsyncLifetime
{
    protected static readonly string[] Tenants = ["tenant1", "tenant2", "tenant3"];

    protected IAlbaHost Host => fixture.Host;

    // Every test starts with no Todos in any tenant's database
    public async ValueTask InitializeAsync()
    {
        foreach (var tenant in Tenants)
        {
            await using var session = Host.DocumentStore().LightweightSession(tenant);
            session.DeleteWhere<Todo>(x => true);
            await session.SaveChangesAsync();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected async Task<IReadOnlyList<Todo>> TodosFor(string tenant)
    {
        await using var session = Host.DocumentStore().QuerySession(tenant);
        return await session.Query<Todo>().ToListAsync();
    }
}
