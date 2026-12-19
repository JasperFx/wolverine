# Wolverine with EF Core, Start to Finish

You don't need Marten to get the most out of Wolverine. If your application keeps its data with Entity Framework Core,
Wolverine gives you the same things on top of it: handlers with no persistence code in them, a transaction around each
message, and a transactional outbox so that a message is only sent if your data was saved.

In this tutorial we'll build a small help desk on EF Core and SQL Server, one piece at a time:

1. Wire up Wolverine and a `DbContext`
2. Write a handler that uses the `DbContext`, with a transaction and an outbox around it
3. Take the `DbContext` out of the handler altogether
4. Expose it over HTTP
5. Use the outbox from code Wolverine doesn't run
6. Test all of it

Everything here works the same way on PostgreSQL, MySQL and Oracle, with that database's own
`PersistMessagesWith...()` method.

## The Model

A ticket, and a `DbContext` for it:

<!-- snippet: sample_efcore_tutorial_dbcontext -->
<a id='snippet-sample_efcore_tutorial_dbcontext'></a>
```cs
public enum TicketStatus
{
    Open,
    Assigned,
    Closed
}

public class Ticket
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public TicketStatus Status { get; set; }
    public string? AssignedTo { get; set; }
    public string? Resolution { get; set; }
}

// An ordinary DbContext. Nothing in it knows about Wolverine
public class TicketsDbContext(DbContextOptions<TicketsDbContext> options) : DbContext(options)
{
    public DbSet<Ticket> Tickets => Set<Ticket>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Ticket>(map =>
        {
            map.ToTable("tickets", "helpdesk");
            map.HasKey(x => x.Id);
            map.Property(x => x.Status).HasConversion<string>();
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/Tickets.cs#L13-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_dbcontext' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Wiring It Up

You need two packages besides EF Core's own provider:

```bash
dotnet add package WolverineFx.EntityFrameworkCore
dotnet add package WolverineFx.SqlServer
```

And this configuration:

<!-- snippet: sample_efcore_tutorial_bootstrapping -->
<a id='snippet-sample_efcore_tutorial_bootstrapping'></a>
```cs
builder.Host.UseWolverine(opts =>
{
    // Wolverine's inbox and outbox tables, in the same database as the tickets
    opts.PersistMessagesWithSqlServer(connectionString, "helpdesk_messages");

    // Lets Wolverine's transactional middleware work with a DbContext
    opts.UseEntityFrameworkCoreTransactions();

    // Any handler or endpoint that uses a DbContext, [Entity] or a storage
    // action runs in a transaction. No attribute needed
    opts.Policies.AutoApplyTransactions();

    // Wolverine builds the tables for the DbContext's model at startup.
    // Leave this out if you use EF Core's own migrations
    opts.UseEntityFrameworkCoreWolverineManagedMigrations();
});

builder.Services.AddDbContext<TicketsDbContext>(
    x => x.UseSqlServer(connectionString),

    // Important. With the options as a singleton, Wolverine can build
    // the DbContext itself and skip the IoC container for each message
    optionsLifetime: ServiceLifetime.Singleton);

// Build the message tables and the ticket table at startup
builder.Services.AddResourceSetupOnStartup();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/efcore_tutorial.cs#L26-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_bootstrapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Line by line:

* **`PersistMessagesWithSqlServer()`** puts Wolverine's inbox and outbox tables in the *same database* as your own
  tables. That's the whole trick of an outbox: the outgoing message is written in the same database transaction as your
  data, so the two can't disagree.
* **`UseEntityFrameworkCoreTransactions()`** teaches Wolverine's transactional middleware about `DbContext`.
* **`AutoApplyTransactions()`** applies that middleware to every handler and endpoint that touches persistence. Without
  it, you'd mark each one with `[Transactional]`.
* **`UseEntityFrameworkCoreWolverineManagedMigrations()`** has Wolverine create and update the tables for your model at
  startup, with no migration files. Leave it out if you already use EF Core's migrations. Pick one or the other, see
  [Weasel vs EF Core Migrations](/guide/durability/efcore/migrations#weasel-vs-ef-core-migrations).
* **`optionsLifetime: ServiceLifetime.Singleton`** looks like a detail, and isn't. With singleton options Wolverine can
  create the `DbContext` in its generated code and skip the IoC container on every message.

## A Handler with a DbContext

Here's the kind of handler you'd write first, with the `DbContext` as a parameter:

<!-- snippet: sample_efcore_tutorial_classic_handler -->
<a id='snippet-sample_efcore_tutorial_classic_handler'></a>
```cs
public record CloseTicket(Guid TicketId, string Resolution);

public record TicketClosed(Guid TicketId, string Resolution);

public static class CloseTicketHandler
{
    // The DbContext is just a parameter. Wolverine sees it, and wraps this
    // handler in a transaction
    public static async Task<TicketClosed?> Handle(
        CloseTicket command,
        TicketsDbContext db,
        CancellationToken cancellation)
    {
        var ticket = await db.Tickets.FindAsync([command.TicketId], cancellation);
        if (ticket is null || ticket.Status == TicketStatus.Closed) return null;

        ticket.Status = TicketStatus.Closed;
        ticket.Resolution = command.Resolution;

        // No SaveChangesAsync() here. Wolverine calls it after this method returns,
        // and the TicketClosed message goes out with that same commit
        return new TicketClosed(ticket.Id, command.Resolution);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/Tickets.cs#L49-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_classic_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Look at what isn't there. There's no `SaveChangesAsync()`, no transaction, and nothing that sends `TicketClosed`.
Wolverine saw the `DbContext` parameter and generated the code around this method. In order, it:

1. Creates the `TicketsDbContext` and starts a transaction
2. Calls `Handle()`
3. Writes the `TicketClosed` message to the outbox table, in that transaction
4. Calls `SaveChangesAsync()` and commits
5. Only then sends `TicketClosed` on its way

If anything throws before step 4, nothing was saved and nothing is sent. If the process dies right after step 4, the
message is still in the outbox table, and Wolverine sends it when the application comes back. That's the guarantee you
can't get by calling `SaveChangesAsync()` and then `PublishAsync()` yourself, in either order.

::: tip
You can read the generated code for any handler with `dotnet run -- codegen preview`. It's ordinary C#, and it's the
best way to see exactly what Wolverine does around your method.
:::

## Taking the DbContext Out

That handler still needs a database to test. Most don't have to. This one says what should happen and leaves the doing
to Wolverine:

<!-- snippet: sample_efcore_tutorial_pure_function_handler -->
<a id='snippet-sample_efcore_tutorial_pure_function_handler'></a>
```cs
public record OpenTicket(string Title);

public record TicketOpened(Guid TicketId, string Title);

public static class OpenTicketHandler
{
    // No DbContext at all. Insert<Ticket> tells Wolverine to add the ticket to
    // the DbContext that maps Ticket, and TicketOpened is a cascading message
    public static (TicketOpened, Insert<Ticket>) Handle(OpenTicket command)
    {
        var ticket = new Ticket { Id = Guid.CreateVersion7(), Title = command.Title };

        return (new TicketOpened(ticket.Id, ticket.Title), Storage.Insert(ticket));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/Tickets.cs#L78-L96' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_pure_function_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Insert<Ticket>` is a [storage action](/guide/durability/efcore/operations). Wolverine finds the `DbContext` that maps
`Ticket`, adds the ticket to it, and saves it in the same transaction as before. `Storage` also has `Update()`,
`Delete()` and `Store()`, and `Nothing()` for when a handler decides to do nothing after all. The test for this
handler is one line that calls it.

Most handlers need to load something first. `[Entity]` does that:

<!-- snippet: sample_efcore_tutorial_entity_handler -->
<a id='snippet-sample_efcore_tutorial_entity_handler'></a>
```cs
public record AssignTicket(Guid TicketId, string Agent);

public record TicketAssigned(Guid TicketId, string Agent);

public static class AssignTicketHandler
{
    // [Entity] loads the Ticket whose id is AssignTicket.TicketId, and the handler
    // doesn't run at all when there is no such ticket
    public static (TicketAssigned, Update<Ticket>) Handle(AssignTicket command, [Entity] Ticket ticket)
    {
        ticket.Status = TicketStatus.Assigned;
        ticket.AssignedTo = command.Agent;

        return (new TicketAssigned(ticket.Id, command.Agent), Storage.Update(ticket));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/Tickets.cs#L98-L117' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_entity_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine looks for the ticket's id on the message by name, `TicketId` or `Id`, loads the ticket through the
`DbContext`, and passes it in. If there's no such ticket, the handler doesn't run. See
[`[Entity]`](/guide/durability/efcore/operations#entity) for the other ways to say where the id comes from and what to
do when the row is missing.

Which style should you use? Take the `DbContext` when the handler needs a real query: a filter, a join, a set-based
update. Use `[Entity]` and storage actions when it loads a row by id and changes it, which is most of them. Both run in
the same transaction with the same outbox.

## Over HTTP

The same conventions work in [Wolverine.HTTP](/guide/http/) endpoints:

<!-- snippet: sample_efcore_tutorial_endpoints -->
<a id='snippet-sample_efcore_tutorial_endpoints'></a>
```cs
public static class TicketEndpoints
{
    // 404 when there is no such ticket
    [WolverineGet("/tickets/{id}")]
    public static Ticket Get([Entity] Ticket ticket) => ticket;

    // The first value is the HTTP response. The others are what they were
    // in the message handler: a row to insert, and a message for the outbox
    [WolverinePost("/tickets")]
    public static (CreationResponse<Guid>, Insert<Ticket>, TicketOpened) Post(OpenTicket command)
    {
        var ticket = new Ticket { Id = Guid.CreateVersion7(), Title = command.Title };

        return (
            new CreationResponse<Guid>($"/tickets/{ticket.Id}", ticket.Id),
            Storage.Insert(ticket),
            new TicketOpened(ticket.Id, ticket.Title));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/Tickets.cs#L119-L141' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In an endpoint, a missing `[Entity]` is a 404. The message in the tuple goes through the outbox just as it does from a
message handler, so the 201 response and the `TicketOpened` message can't disagree either.

## Outside of Wolverine

Sometimes the code that saves data isn't a Wolverine handler or endpoint: a Minimal API route you haven't converted, an
MVC controller, a hosted service. You can still have the outbox there. Ask for `IDbContextOutbox<T>` in place of the
`DbContext`:

<!-- snippet: sample_efcore_tutorial_dbcontext_outbox -->
<a id='snippet-sample_efcore_tutorial_dbcontext_outbox'></a>
```cs
// Code that Wolverine doesn't run: a Minimal API route, an MVC controller,
// a background service
app.MapPost("/tickets/import", async (OpenTicket command, IDbContextOutbox<TicketsDbContext> outbox) =>
{
    var ticket = new Ticket { Id = Guid.CreateVersion7(), Title = command.Title };

    outbox.DbContext.Tickets.Add(ticket);

    // Held until the commit below, then sent
    await outbox.PublishAsync(new TicketOpened(ticket.Id, ticket.Title));

    // Saves the ticket and the outgoing message in one transaction,
    // then sends the message
    await outbox.SaveChangesAndFlushMessagesAsync();

    return Results.Created($"/tickets/{ticket.Id}", ticket.Id);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/Tickets.cs#L147-L167' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_dbcontext_outbox' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It has the `DbContext` on it, and the whole `IMessageBus` API. Messages you publish through it wait until
`SaveChangesAndFlushMessagesAsync()`. If you call plain `SaveChangesAsync()` here, the ticket is saved and the message
is never sent, so this is the one place where you do have to remember. See
[Outbox Outside of Wolverine Handlers](/guide/durability/efcore/outbox-and-inbox#outbox-outside-of-wolverine-handlers).

::: info
The [JasperFx AI Skills](https://ai-skills.jasperfx.net) pack can help you convert
[MVC Core](https://ai-skills.jasperfx.net/skills/wolverine-converting-from-mvc-core) or
[Minimal API](https://ai-skills.jasperfx.net/skills/wolverine-converting-from-minimal-api) code to idiomatic
Wolverine.HTTP endpoints, and the code you end up with will be simpler: no `IDbContextOutbox<T>`, and no
`SaveChangesAndFlushMessagesAsync()` to remember. You can
[buy the AI Skills here](https://jasperfx.net/our-products/#ai-skills).
:::

## Testing It

The pure function handlers need no host. For the rest, start the application against a real database and use a
[tracked session](/guide/testing#integration-testing-with-tracked-sessions), which waits for everything a message set off:

<!-- snippet: sample_efcore_tutorial_test -->
<a id='snippet-sample_efcore_tutorial_test'></a>
```cs
[Fact]
public async Task a_ticket_from_open_to_closed()
{
    // Doesn't return until the ticket is saved and TicketOpened has been handled
    var tracked = await theHost.InvokeMessageAndWaitAsync(new OpenTicket("The printer is on fire"));
    var ticketId = tracked.Executed.SingleMessage<TicketOpened>().TicketId;

    tracked = await theHost.InvokeMessageAndWaitAsync(new AssignTicket(ticketId, "Moss"));
    tracked.Executed.SingleMessage<TicketAssigned>().Agent.ShouldBe("Moss");

    tracked = await theHost.InvokeMessageAndWaitAsync(new CloseTicket(ticketId, "Turned it off and on again"));
    tracked.Executed.SingleMessage<TicketClosed>().TicketId.ShouldBe(ticketId);

    var ticket = await loadTicket(ticketId);
    ticket!.Status.ShouldBe(TicketStatus.Closed);
    ticket.AssignedTo.ShouldBe("Moss");
    ticket.Resolution.ShouldBe("Turned it off and on again");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/EfCore/efcore_tutorial.cs#L81-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_tutorial_test' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That test goes through the transaction, the outbox and the handlers for the published messages, against SQL Server. We'd
avoid EF Core's in-memory provider for tests like this, because it has no transactions, and the transaction is the thing
under test.

## Where to Go from Here

This tutorial stayed on the main road. The EF Core integration has more:

| If you need | Read |
|---|---|
| A long-running workflow stored in your `DbContext` | [Sagas with EF Core](/guide/durability/efcore/sagas) |
| A database per tenant, or one database with a tenant id on each row | [Multi-Tenancy with EF Core](/guide/durability/efcore/multi-tenancy) |
| `ExecuteUpdateAsync()`, raw SQL, and when Wolverine opens an explicit transaction | [Transactional Middleware](/guide/durability/efcore/transactional-middleware) |
| Fewer database round trips for the outbox | [Mapping the envelope tables](/guide/durability/efcore/outbox-and-inbox#manually-adding-envelope-mapping) |
| Domain events raised from your entities | [Domain Events](/guide/durability/efcore/domain-events) |
| Queries you can reuse and test on their own | [Query Plans](/guide/durability/efcore/query-plans) |
| Several reads in one round trip | [Batched Queries](/guide/durability/efcore/batch-queries) |
| Seed data, and resetting data between tests | [Initial Data](/guide/durability/efcore/initial-data) |
| EF Core for some data and Marten for the rest | [Combining EF Core with Marten](/guide/durability/efcore/#combining-ef-core-with-marten) |

::: tip
Whether to make the queues themselves durable, so that a message waiting in a local queue survives a restart, is a
separate decision from everything on this page. It costs a database write per message. See
[Durable Messaging](/guide/durability/) before turning it on everywhere.
:::

And two tutorials that build on this one:

* [Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/)
* [Vertical Slice Architecture](/tutorials/vertical-slice-architecture)
