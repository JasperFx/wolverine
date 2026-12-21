using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Http;
using Wolverine.SqlServer;
using Wolverine.Tracking;
using Xunit;

namespace TutorialSamples.EfCore;

public class HelpDeskHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var connectionString = Servers.SqlServerConnectionString;
        var builder = TutorialHost.CreateBuilder();

        #region sample_efcore_tutorial_bootstrapping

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

        #endregion

        builder.Services.ConfigureWolverine(opts => opts.OnlyDiscover("TutorialSamples.EfCore"));
        builder.Services.AddWolverineHttp();

        Host = await AlbaHost.For(builder, app =>
        {
            TicketRoutes.Map(app);
            app.MapWolverineEndpoints(opts => opts.OnlyDiscover("TutorialSamples.EfCore"));
        });
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class efcore_tutorial(HelpDeskHost fixture) : IClassFixture<HelpDeskHost>
{
    private IAlbaHost theHost => fixture.Host;

    private async Task<Ticket?> loadTicket(Guid id)
    {
        await using var scope = theHost.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketsDbContext>();
        return await db.Tickets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
    }

    #region sample_efcore_tutorial_test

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

    #endregion

    [Fact]
    public async Task assigning_a_ticket_that_does_not_exist_does_nothing()
    {
        var tracked = await theHost.InvokeMessageAndWaitAsync(new AssignTicket(Guid.NewGuid(), "Moss"));
        tracked.Sent.MessagesOf<TicketAssigned>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/tickets")]
    [InlineData("/tickets/import")]
    public async Task opening_a_ticket_over_http(string url)
    {
        IScenarioResult result = null!;
        var tracked = await theHost.ExecuteAndWaitAsync(async () =>
        {
            result = await theHost.Scenario(x =>
            {
                x.Post.Json(new OpenTicket("No dial tone")).ToUrl(url);
                x.StatusCodeShouldBe(201);
            });
        });

        var ticketId = tracked.Executed.SingleMessage<TicketOpened>().TicketId;
        (await loadTicket(ticketId))!.Title.ShouldBe("No dial tone");

        var read = await theHost.GetAsJson<Ticket>($"/tickets/{ticketId}");
        read!.Title.ShouldBe("No dial tone");
    }

    [Fact]
    public async Task a_missing_ticket_is_a_404()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/tickets/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }
}
