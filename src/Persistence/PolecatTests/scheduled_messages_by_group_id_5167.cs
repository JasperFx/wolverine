using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests;

/// <summary>
/// GH-5167, ported for GH-6360 from <c>MartenTests.scheduled_messages_by_group_id_5167</c>. A message scheduled to a
/// durable local queue inside a Polecat session is written to the inbox by the Polecat transaction's own insert,
/// which has to carry the GroupId for scheduled message management to find it
/// </summary>
public class scheduled_messages_by_group_id_5167 : IAsyncLifetime
{
    private const string SchemaName = "gh5167_polecat";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh5167PolecatHandler));

                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = Servers.SqlServerConnectionString;
                        m.DatabaseSchemaName = SchemaName;
                    })
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = SchemaName);

                opts.PublishMessage<Gh5167PolecatReminder>().ToLocalQueue("gh5167").UseDurableInbox();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task a_message_scheduled_in_a_polecat_session_is_found_by_its_group_id()
    {
        await using (var scope = theHost.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IPolecatOutbox>();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            outbox.Enroll(session);

            await outbox.ScheduleAsync(new Gh5167PolecatReminder("1"), 1.Hours(),
                new DeliveryOptions { GroupId = "booking/1" });
            await outbox.ScheduleAsync(new Gh5167PolecatReminder("2"), 1.Hours(),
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

public record Gh5167PolecatReminder(string BookingId);

public static class Gh5167PolecatHandler
{
    public static void Handle(Gh5167PolecatReminder message)
    {
    }
}
