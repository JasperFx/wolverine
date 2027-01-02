using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharedPersistenceModels.Items;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace EfCoreTests.Bugs;

/// <summary>
/// GH-7172. A durability pass runs rows that are already in the inbox. When the handler is transactional, its commit has to mark
/// that row as handled. Inserting a second row for the same id hits the primary key and rolls the handler's work back.
/// The message is then dead-lettered (Wolverine-mapped DbContext) or silently discarded as a duplicate of itself
/// (plain DbContext).
/// </summary>
[Collection("postgresql")]
public class Bug_7172_durability_pass_rolls_back_transactional_handler
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The inbox row is written through the change tracker for a Wolverine-mapped DbContext, and with raw SQL otherwise
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task the_work_of_a_transactional_handler_is_committed(bool wolverineMapped, bool scheduled)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(StoreItemInPassHandler));

                if (wolverineMapped)
                {
                    opts.Services.AddDbContextWithWolverineIntegration<ItemsDbContext>(o =>
                        o.UseNpgsql(Servers.PostgresConnectionString));
                }
                else
                {
                    opts.Services.AddDbContext<ItemsDbContext>(o => o.UseNpgsql(Servers.PostgresConnectionString));
                }

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "pass_transactional");
                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(Token);

        await host.ResetResourceState(Token);

        var message = new StoreItemInPass(Guid.NewGuid());

        if (scheduled)
        {
            await host.MessageBus().ScheduleAsync(message, 1.Seconds());
            await Task.Delay(1500, Token);
        }
        else
        {
            await host.MessageBus().PublishAsync(message);
        }

        var report = await host.RunDurabilityPassAsync(30.Seconds(), Token);

        // The handler ran once, in the step under test
        (scheduled ? report.ScheduledReleased : report.IncomingRecovered).ShouldBe(1);
        StoreItemInPassHandler.Handled[message.Id].ShouldBe(1);

        using var scope = host.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ItemsDbContext>();
        (await dbContext.Items.FindAsync([message.Id], Token)).ShouldNotBeNull("The handler's work was rolled back");

        var row = (await host.GetRuntime().Storage.Admin.AllIncomingAsync()).ShouldHaveSingleItem();
        row.Status.ShouldBe(EnvelopeStatus.Handled);

        await host.StopAsync(Token);
    }
}

public record StoreItemInPass(Guid Id);

public static class StoreItemInPassHandler
{
    public static readonly ConcurrentDictionary<Guid, int> Handled = new();

    [Transactional]
    public static void Handle(StoreItemInPass message, ItemsDbContext dbContext)
    {
        Handled.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        dbContext.Items.Add(new Item { Id = message.Id, Name = "durability pass" });
    }
}
