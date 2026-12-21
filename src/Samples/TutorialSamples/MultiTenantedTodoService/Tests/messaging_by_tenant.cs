using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace MultiTenantedTodoService.Tests;

public class messaging_by_tenant(AppFixture fixture) : IntegrationContext(fixture), IClassFixture<AppFixture>
{
    #region sample_invoking_by_tenant
    private static async Task invoking_by_tenant(IMessageBus bus)
    {
        // Invoke inline
        await bus.InvokeForTenantAsync("tenant1", new CreateTodo("Release Wolverine 1.0"));

        // Invoke with an expected result (request/response)
        var created =
            await bus.InvokeForTenantAsync<TodoCreated>("tenant2", new CreateTodo("Update the Documentation"));
    }

    #endregion

    #region sample_publish_by_tenant
    private static async Task publish_by_tenant(IMessageBus bus)
    {
        await bus.PublishAsync(new CreateTodo("Fix that last broken test"),
            new DeliveryOptions { TenantId = "tenant3" });
    }

    #endregion

    [Fact]
    public async Task invoke_for_a_tenant()
    {
        var tracked = await Host.ExecuteAndWaitAsync(context => invoking_by_tenant(context));

        (await TodosFor("tenant1")).Single().Name.ShouldBe("Release Wolverine 1.0");
        (await TodosFor("tenant2")).Single().Name.ShouldBe("Update the Documentation");
        (await TodosFor("tenant3")).ShouldBeEmpty();

        // The TodoCreated cascaded by the first invocation carries its tenant id along
        tracked.Executed.Envelopes().Single(x => x.Message is TodoCreated).TenantId.ShouldBe("tenant1");
    }

    [Fact]
    public async Task publish_for_a_tenant()
    {
        await Host.ExecuteAndWaitAsync(context => publish_by_tenant(context));

        (await TodosFor("tenant3")).Single().Name.ShouldBe("Fix that last broken test");
        (await TodosFor("tenant1")).ShouldBeEmpty();
    }
}
