using System.Xml;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Postgresql;
using Xunit;
using System.Collections.Concurrent;
using Shouldly;
using Wolverine.ComplianceTests;

namespace Wolverine.RabbitMQ.Tests.Bugs;

public class Bug_1716_weird_serialization_issue
{
    [Fact]
    public async Task try_to_reproduce()
    {
        using var host1 = await startHost();

        // A name of this run's own, so a message left in the queue or the store by an earlier run cannot answer for it
        var name = "what-" + Guid.NewGuid();

        var bus = host1.MessageBus();
        // GH-7077: 3 s out, not 15. Still due only after host1 has stopped, so host2 has to recover it; the other 12 s
        // were waiting and nothing else
        await bus.ScheduleAsync(new Bug1716(name), DateTimeOffset.UtcNow.AddSeconds(3));
        await host1.StopAsync(TestContext.Current.CancellationToken);

        // GH-1716 was a scheduled envelope whose time-to-send could not be read back. The second node has to recover it
        // once it comes due and handle it: wait for that, rather than sleeping for two minutes and asserting nothing
        using var host2 = await startHost();
        (await Polling.UntilAsync(() => Bug1716Handler.Handled.ContainsKey(name), 2.Minutes(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("The second node never handled the scheduled message the first one stored");
    }

    [Fact]
    public void try_to_deserialize_date_string()
    {
        var time = DateTimeOffset.Parse("2025-10-11 21:58:51.345464 Z");
        //var time = XmlConvert.ToDateTime("2025-10-11 21:58:51:345464 Z", XmlDateTimeSerializationMode.Utc);
    }

    private async Task<IHost> startHost()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh1716");
                opts.UseRabbitMq().AutoProvision();
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.Policies.UseDurableInboxOnAllListeners();

                opts.PublishAllMessages().ToRabbitQueue("gh1716");
                opts.ListenToRabbitQueue("gh1716");
            }).StartAsync();
    }
}

public record Bug1716(string Name);

public static class Bug1716Handler
{
    public static readonly ConcurrentDictionary<string, bool> Handled = new();

    public static void Handle(Bug1716 message)
    {
        Handled[message.Name] = true;
    }
}