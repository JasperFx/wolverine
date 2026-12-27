# Multi-Tenancy with Wolverine

::: tip
For a holistic overview of multi-tenancy across all of Wolverine, see the [Multi-Tenancy Tutorial](/tutorials/multi-tenancy).
:::

Wolverine has first class support for multi-tenancy by tracking the tenant id as message metadata. When invoking a message
inline, you can execute that message for a specific tenant with this syntax:

<!-- snippet: sample_invoking_by_tenant -->
<a id='snippet-sample_invoking_by_tenant'></a>
```cs
private static async Task invoking_by_tenant(IMessageBus bus)
{
    // Invoke inline
    await bus.InvokeForTenantAsync("tenant1", new CreateTodo("Release Wolverine 1.0"));

    // Invoke with an expected result (request/response)
    var created =
        await bus.InvokeForTenantAsync<TodoCreated>("tenant2", new CreateTodo("Update the Documentation"));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Tests/messaging_by_tenant.cs#L12-L23' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_invoking_by_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When using this syntax, any [cascaded messages](/guide/handlers/cascading) will also be tagged with the same tenant id.
This functionality is valid with both messages executed locally and messages that are executed remotely depending on 
the routing rules for that particular message.

To publish a message for a particular tenant id and ultimately pass the tenant id on to the message handler, use
the `DeliveryOptions` approach:

<!-- snippet: sample_publish_by_tenant -->
<a id='snippet-sample_publish_by_tenant'></a>
```cs
private static async Task publish_by_tenant(IMessageBus bus)
{
    await bus.PublishAsync(new CreateTodo("Fix that last broken test"),
        new DeliveryOptions { TenantId = "tenant3" });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Tests/messaging_by_tenant.cs#L25-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publish_by_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A tenant id in `DeliveryOptions` is corrected through the application's
[`TenantIdStyle`](https://shared-libs.jasperfx.net/configuration/tenant-id-case) before the message is routed, as
a tenant id set on `IMessageBus.TenantId` is <Badge type="tip" text="7.5" />. With `TenantIdStyle.ForceLowerCase`,
`new DeliveryOptions { TenantId = "Contoso" }` sends the message for the tenant `contoso`, so a
[partitioning rule that groups by tenant id](/guide/messaging/partitioning#specifying-grouping-rules) gives every
message of one tenant the same group id whichever casing it was sent with. Before 7.5 the tenant id was only corrected
when the message was handled, after its group id had been worked out. A tenant's own broker (a tenant-specific
transport) is found by the corrected tenant id too, so register it in the casing your `TenantIdStyle` produces.

The full sample is [MultiTenantedTodoService](https://github.com/JasperFx/CritterStackSamples/tree/main/MultiTenantedTodoService) in the CritterStackSamples repository.

::: tip
If you're using a separate database per tenant, it's worth reading
[When a Tenant Database Is Down](/guide/durability/#when-a-tenant-database-is-down) before you go to
production. One tenant's database being unreachable does *not* stop Wolverine from serving your other
tenants, but there are a couple of behaviors there that are much easier to understand ahead of time than
during an outage.
:::

[Wolverine's End to End Multi-Tenancy](https://jasperfx.net/news/multi-tenancy-end-to-end-with-wolverine) follows a tenant id from the HTTP request to the database and the outbox.

## Cascading Messages

As a convenience, you can embed tenant id information into outgoing cascading messages with these helpers:

<!-- snippet: sample_using_tenant_id_and_cascading_messages -->
<a id='snippet-sample_using_tenant_id_and_cascading_messages'></a>
```cs
public static IEnumerable<object> Handle(IncomingMessage message)
{
    yield return new Message1().WithTenantId("one");
    yield return new Message2().WithTenantId("one");

    yield return new Message3().WithDeliveryOptions(new DeliveryOptions
    {
        ScheduleDelay = 5.Minutes(),
        TenantId = "two"
    });
    
    // Long hand
    yield return new Message4().WithDeliveryOptions(new DeliveryOptions
    {
        TenantId = "one"
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/using_group_ids.cs#L28-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_tenant_id_and_cascading_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Referencing the TenantId <Badge type="tip" text="3.6" />

Let's say that you want to reference the current tenant id in your Wolverine message handler or Wolverine HTTP endpoint,
but you don't want to inject the Wolverine `IMessageContext` or `Envelope` into your methods, but instead would like
an easy way to just "push" the current tenant id into your handler methods. Maybe this is for ease of writing unit tests,
or conditional logic, or some other reason.

To that end, you can inject the `JasperFx.MultiTenancy.TenantId` into any Wolverine message handler or HTTP endpoint method
to get easy access to the tenant id. There's really nothing to it other than just pulling that type in as a parameter
argument to a message handler:

<!-- snippet: sample_injecting_tenant_id -->
<a id='snippet-sample_injecting_tenant_id'></a>
```cs
public static class SomeCommandHandler
{
    // Wolverine is keying off the type, the parameter name
    // doesn't really matter
    public static void Handle(SomeCommand command, TenantId tenantId)
    {
        Debug.WriteLine($"I got a command {command} for tenant {tenantId.Value}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/multi_tenancy.cs#L147-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_injecting_tenant_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In tests, you can create that `TenantId` value just by:

```csharp
var tenantId = new TenantId("tenant1");
```

and then just pass the value into the method under test.
