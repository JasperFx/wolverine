using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Http;
using Wolverine.Persistence;

namespace TutorialSamples.EfCore;

#region sample_efcore_tutorial_dbcontext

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

#endregion

#region sample_efcore_tutorial_classic_handler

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

#endregion

#region sample_efcore_tutorial_pure_function_handler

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

#endregion

#region sample_efcore_tutorial_entity_handler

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

#endregion

#region sample_efcore_tutorial_endpoints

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

#endregion

public static class TicketRoutes
{
    public static void Map(IEndpointRouteBuilder app)
    {
        #region sample_efcore_tutorial_dbcontext_outbox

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

        #endregion
    }
}

// Stands in for whatever tells the customer
public static class TicketNotificationsHandler
{
    public static readonly ConcurrentBag<object> Sent = [];

    public static void Handle(TicketOpened message) => Sent.Add(message);
    public static void Handle(TicketAssigned message) => Sent.Add(message);
    public static void Handle(TicketClosed message) => Sent.Add(message);
}
