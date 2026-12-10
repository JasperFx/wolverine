using Fisher;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;

namespace FisherTests;

/// <summary>
/// GH-5167, ported for GH-6360 from <c>MartenTests.scheduled_messages_by_group_id_5167</c>. A message scheduled to a
/// durable local queue inside a Fisher session is written to the inbox by the Fisher transaction's own insert, which
/// has to carry the GroupId for scheduled message management to find it
/// </summary>
public class scheduled_messages_by_group_id_5167 : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("gh5167");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh5167FisherHandler));

                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();

                opts.PublishMessage<Gh5167FisherReminder>().ToLocalQueue("gh5167").UseDurableInbox();
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theDatabase.Dispose();
    }

    [Fact]
    public async Task a_message_scheduled_in_a_fisher_session_is_found_by_its_group_id()
    {
        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IFisherOutbox>();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            outbox.Enroll(session);

            await outbox.ScheduleAsync(new Gh5167FisherReminder("1"), 1.Hours(),
                new DeliveryOptions { GroupId = "booking/1" });
            await outbox.ScheduleAsync(new Gh5167FisherReminder("2"), 1.Hours(),
                new DeliveryOptions { GroupId = "booking/2" });

            await session.SaveChangesAsync(Token);
        }

        var scheduled = theHost.GetRuntime().Storage.ScheduledMessages;

        var booking1 = await scheduled.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);
        booking1.TotalCount.ShouldBe(1);
        booking1.Messages.Single().GroupId.ShouldBe("booking/1");

        await scheduled.CancelAsync(new ScheduledMessageQuery { GroupId = "booking/1" }, Token);

        (await scheduled.QueryAsync(new ScheduledMessageQuery(), Token))
            .Messages.Single().GroupId.ShouldBe("booking/2");
    }
}

public record Gh5167FisherReminder(string BookingId);

public static class Gh5167FisherHandler
{
    public static void Handle(Gh5167FisherReminder message)
    {
    }
}
