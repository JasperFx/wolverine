# Saga Storage

Wolverine can use registered EF Core `DbContext` types for [saga persistence](/guide/durability/) as long as the EF Core transactional support
is added to the application. There's absolutely nothing you need to do to enable this except for having a mapping for 
whatever `Saga` type you need to persist in a registered `DbContext` type. As long as your `DbContext`
with a mapping for a particular `Saga` type is registered in the IoC container for your application
and Wolverine's EF Core transactional support is active, Wolverine will be able to find and use
the correct `DbContext` type for your `Saga` at runtime.

You do *not* need to use the `WolverineOptions.AddSagaType<T>()` option with EF Core saga, that option
is strictly for the [lightweight saga storage](/guide/durability/sagas.html#lightweight-saga-storage) with the database-backed message stores. 

To make that concrete, let's say you've got a simplistic `Order` saga type like this:

<!-- snippet: sample_order_saga_for_efcore -->
<a id='snippet-sample_order_saga_for_efcore'></a>
```cs
public enum OrderStatus
{
    Pending = 0,
    CreditReserved = 1,
    CreditLimitExceeded = 2,
    Approved = 3,
    Rejected = 4
}

public class Order : Saga
{
    public string? Id { get; set; }
    public OrderStatus OrderStatus { get; set; } = OrderStatus.Pending;

    public object[] Start(
        OrderPlaced orderPlaced,
        ILogger logger
    )
    {
        Id = orderPlaced.OrderId;
        logger.LogInformation("Order {OrderId} placed", Id);
        OrderStatus = OrderStatus.Pending;
        return
        [
            new ReserveCredit(
                orderPlaced.OrderId,
                orderPlaced.CustomerId,
                orderPlaced.Amount
            )
        ];
    }

    public object[] Handle(
        CreditReserved creditReserved,
        ILogger logger
    )
    {
        OrderStatus = OrderStatus.CreditReserved;
        logger.LogInformation("Credit reserved for Order {OrderId}", Id);
        return [new ApproveOrder(creditReserved.OrderId, creditReserved.CustomerId)];
    }

    public void Handle(
        OrderApproved orderApproved,
        ILogger logger
    )
    {
        OrderStatus = OrderStatus.Approved;
        logger.LogInformation("Order {OrderId} approved", Id);
        MarkCompleted();
    }

    public object[] Handle(
        CreditLimitExceeded creditLimitExceeded,
        ILogger logger
    )
    {
        OrderStatus = OrderStatus.CreditLimitExceeded;
        return [new RejectOrder(creditLimitExceeded.OrderId)];
    }

    public void Handle(
        OrderRejected orderRejected,
        ILogger logger
    )
    {
        OrderStatus = OrderStatus.Rejected;
        logger.LogInformation("Order {OrderId} rejected", Id);
        MarkCompleted();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EFCoreSample/Order.cs#L29-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_saga_for_efcore' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And a matching `OrdersDbContext` that can persist that type like so:

<!-- snippet: sample_ordersdbcontext -->
<a id='snippet-sample_ordersdbcontext'></a>
```cs
public class OrdersDbContext : DbContext
{
    protected OrdersDbContext()
    {
    }

    public OrdersDbContext(DbContextOptions<OrdersDbContext> options) : base(options)
    {
    }

    public DbSet<Order> Orders { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Your normal EF Core mapping
        modelBuilder.Entity<Order>(map =>
        {
            map.ToTable("orders", "sample");
            map.HasKey(x => x.Id);
            map.Property(x => x.OrderStatus)
                .HasConversion(v => v.ToString(), v => Enum.Parse<OrderStatus>(v));
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EFCoreSample/Order.cs#L104-L130' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ordersdbcontext' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no other registration to do other than adding the `OrdersDbContext` to your IoC container and enabling
the Wolverine EF Core middleware as shown in the [getting started with EF Core](/guide/durability/efcore/#getting-started) section. 

The full sample is [EFCoreSample](https://github.com/JasperFx/CritterStackSamples/tree/main/EFCoreSample) in the CritterStackSamples repository.

## The LastModified Column <Badge type="tip" text="7.0" />

The base `Saga` type has a `LastModified` property (`DateTimeOffset`) that Wolverine sets on every insert and update.
Because it's a public property of your saga entity, EF Core maps it as a column by convention, so upgrading to 7.0
needs an EF Core migration that adds it. If you'd rather keep your schema as it is, ignore it in your model; Wolverine
still sets the property in memory:

```cs
modelBuilder.Entity<OrderSaga>().Ignore(x => x.LastModified);
```

Setting the property marks a loaded saga as modified, so Wolverine now writes the saga (and increments `Version`) for
every message it handles, even one that changed nothing else.

If you look for sagas by how long they have been idle, index the column in your model as well, since Wolverine does
not own your EF Core schema:

```cs
modelBuilder.Entity<OrderSaga>().HasIndex(x => x.LastModified);
```

## The CompletedAt Column <Badge type="tip" text="7.0" />

The base `Saga` type also has a nullable `CompletedAt` property, which Wolverine sets when a saga it is
[keeping after completion](/guide/durability/sagas#keeping-completed-sagas) completes. EF Core maps it as a column
by convention too, so add it in the same migration. If you never retain a saga type, you can ignore it instead:

```cs
modelBuilder.Entity<OrderSaga>().Ignore(x => x.CompletedAt);
```

A saga type that is retained needs the column: with `CompletedAt` ignored, Wolverine refuses to retain it at startup,
because the completion would never be saved.

## Other Saga Features in Your Mapping <Badge type="tip" text="7.0" />

Wolverine doesn't own your EF Core model, so a few saga features need a line in your mapping: <!-- Jeremy to review -->

* **Optimistic concurrency.** Map the saga's `Version` property as a concurrency token, like
  `map.Property(x => x.Version).IsConcurrencyToken()`. Wolverine increments `Version` whenever the saga changed, and
  EF Core then refuses to save over a newer copy. See [Saga Concurrency](/guide/durability/sagas#saga-concurrency).
* **Compensating sagas.** A [`CompensatingSaga`](/guide/durability/sagas#compensation-status-and-log) keeps its
  status, compensation log and undo stack in members EF Core can't map on its own. Call `map.MapCompensatingSaga()`
  from `Wolverine.EntityFrameworkCore` in the saga's entity mapping.
* **Timeouts that replace earlier ones.** For a saga that uses
  [`[ReplacesEarlierTimeouts]`](/guide/durability/sagas#replacing-earlier-timeouts), call `map.MapReplacingTimeouts()`,
  or EF Core doesn't keep the latest timeout ids and a superseded timeout is handled like any other.
* **Parent and child sagas.** For a saga that starts [child sagas](/guide/durability/saga-children) or is started as
  one, call `map.MapSagaLinks()` <Badge type="tip" text="7.2" />, or EF Core doesn't keep `Saga.SagaLinks`: the parent
  forgets which children it is waiting for, and a child never reports back. Since 7.3, Wolverine refuses a linked saga
  without the mapping with an `InvalidSagaException` instead.
  See [Where the links live](/guide/durability/saga-children#ef-core).
* **Actors.** An [actor](/guide/durability/actors#actors-in-ef-core) can be an entity in your `DbContext` too, and it
  must map a concurrency token.

## When to Use EF Core vs Lightweight Storage?

As to the question, when should you opt for lightweight storage where Wolverine just sticks serialized JSON into a single 
field for a saga versus using fullblown EF Core mapping? If you have any need to *also* persist other data with a `DbContext`
service while executing any of the `Saga` steps, use EF Core mapping with that same `DbContext` type so that Wolverine can
easily manage the changes in one single transaction. If you prefer having a flat table, maybe just because it'll be easier 
to monitor through normal database tooling, use EF Core. If you just want to go fast and don't want to mess with ORM mapping,
then use the lightweight storage with Wolverine. 

Do note that `AddSagaType<T>()` does **not** decide which storage a `Saga` uses -- it only registers the lightweight
table so that Wolverine can generate and migrate the schema for it. If a registered `DbContext` maps the `Saga` type,
EF Core still claims it. To use the lightweight storage for a saga, make sure no registered `DbContext` maps it. 
