using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Postgresql;
using Xunit;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Tracking;
using Wolverine.Util;

namespace PersistenceTests.Bugs;

public class schedule_execution_outside_of_message_handler
{
    [Fact]
    public async Task try_it_out()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "wolverine");
                opts.Policies.UseDurableLocalQueues();
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);

        
        var bus = host.MessageBus();
        await bus.ScheduleAsync(new MyGuy("Hey"), 10.Minutes());

        // The message is due ten minutes out, so the minute this used to sleep watched nothing happen. What scheduling
        // outside a message handler has to do is persist the scheduled envelope: wait for that instead
        var messageType = typeof(MyGuy).ToMessageTypeName();
        var storage = host.GetRuntime().Storage;
        (await Polling.UntilAsync(async () => (await storage.Admin.AllIncomingAsync())
                    .Any(x => x.MessageType == messageType && x.Status == EnvelopeStatus.Scheduled), 30.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("The message scheduled outside a handler was never stored as a scheduled envelope");
    }
}

public record MyGuy(string Name);

public static class MyGuyHandler
{
    public static void Handle(MyGuy guy) => Debug.WriteLine("Got my guy " + guy.Name);
}