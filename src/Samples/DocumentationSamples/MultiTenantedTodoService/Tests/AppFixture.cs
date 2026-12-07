using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;
using Alba;
using JasperFx.CommandLine;
using Marten;


namespace MultiTenantedTodoService.Tests;

public class AppFixture : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        // Program.cs ends with RunJasperFxCommands(), so tell JasperFx to start the host for Alba
        JasperFxEnvironment.AutoStartHost = true;
        Host = await AlbaHost.For<Program>();
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

[CollectionDefinition(nameof(AppCollection))]
public class AppCollection : ICollectionFixture<AppFixture>;

[Collection(nameof(AppCollection))]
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
