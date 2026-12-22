using Alba;
using Shouldly;
using Wolverine;
using Wolverine.Http;
using Wolverine.Tracking;

namespace MultiTenantedTodoService.Tests;

public class tenants_over_http(AppFixture fixture) : IntegrationContext(fixture), IClassFixture<AppFixture>
{
    #region sample_testing_two_tenants
    [Fact]
    public async Task each_tenant_only_sees_its_own_data()
    {
        // The same request for two tenants
        await Host.Scenario(x =>
        {
            x.Post.Json(new CreateTodo("Mow the lawn")).ToUrl("/todoitems/tenant1");
            x.StatusCodeShouldBe(201);
        });

        await Host.Scenario(x =>
        {
            x.Post.Json(new CreateTodo("Wash the car")).ToUrl("/todoitems/tenant2");
            x.StatusCodeShouldBe(201);
        });

        // Each one reads back only its own Todo
        var first = await Host.GetAsJson<Todo[]>("/todoitems/tenant1");
        first!.Single().Name.ShouldBe("Mow the lawn");

        var second = await Host.GetAsJson<Todo[]>("/todoitems/tenant2");
        second!.Single().Name.ShouldBe("Wash the car");

        // And a tenant that did nothing has nothing
        (await Host.GetAsJson<Todo[]>("/todoitems/tenant3"))!.ShouldBeEmpty();
    }
    #endregion

    #region sample_testing_a_message_for_a_tenant
    [Fact]
    public async Task a_message_for_a_tenant()
    {
        var tracked = await Host.SendMessageAndWaitAsync(
            new CreateTodo("Paint the fence"),
            new DeliveryOptions { TenantId = "tenant2" });

        (await TodosFor("tenant2")).Single().Name.ShouldBe("Paint the fence");
        (await TodosFor("tenant1")).ShouldBeEmpty();

        // The cascaded TodoCreated message is for the same tenant
        tracked.Executed.SingleEnvelope<TodoCreated>().TenantId.ShouldBe("tenant2");
    }
    #endregion
}
