using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using StackExchange.Redis;
using Wolverine.Redis.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Redis.Tests;

// GH-7051. A purge (AutoPurgeOnStartup, ResetResourceState(), PurgeAsync()) deleted the stream key, and the consumer
// group with it, out from under a listener that was already running. A message sent before that listener's next poll
// recreated the stream without the group; the listener then got NOGROUP, recreated the group at "$", after the message,
// and never read it. Seen as an actor slot on a Redis stream whose first message straight after the host started (and
// the specifications' ResetResourceState()) was never handled
public class a_purge_under_a_running_listener_keeps_its_consumer_group_7051 : IAsyncLifetime
{
    private readonly string _streamKey = $"wolverine-tests-purge-7051-{Guid.NewGuid():N}";
    private readonly PurgeTracker _tracker = new();
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PurgeMessageHandler>();
                opts.Services.AddSingleton(_tracker);

                opts.UseRedisTransport(RedisContainerFixture.ConnectionString).AutoProvision();

                // A long idle wait between polls, so the purge and the send below both land between two polls
                opts.ListenToRedisStream(_streamKey, "purge-7051")
                    .BlockTimeout(10.Seconds())
                    .DefaultIncomingMessage<PurgeMessage>();

                opts.PublishMessage<PurgeMessage>().ToRedisStream(_streamKey);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_message_sent_right_after_a_purge_is_handled()
    {
        var runtime = _host.GetRuntime();
        var transport = runtime.Options.Transports.GetOrCreate<RedisTransport>();
        var endpoint = transport.StreamEndpoint(_streamKey, 0);
        var db = transport.GetDatabase(database: 0);

        // The listener has made its first (empty) read and is waiting out its idle time
        await waitForGroupAsync(db);
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);

        // What ResetResourceState() and AutoPurgeOnStartup do
        await endpoint.PurgeAsync(runtime.Logger);

        await _host.MessageBus().PublishAsync(new PurgeMessage("after the purge"));

        // The listener's next poll comes within its 10 second idle wait
        var handled = await _tracker.Handled.Task.WaitAsync(20.Seconds(), TestContext.Current.CancellationToken);
        handled.ShouldBe("after the purge");
    }

    [Fact]
    public async Task a_purge_empties_the_stream_and_keeps_the_consumer_group()
    {
        var runtime = _host.GetRuntime();
        var transport = runtime.Options.Transports.GetOrCreate<RedisTransport>();
        var endpoint = transport.StreamEndpoint(_streamKey, 0);
        var db = transport.GetDatabase(database: 0);

        await waitForGroupAsync(db);
        await db.StreamAddAsync(_streamKey, "payload", "{}");

        await endpoint.PurgeAsync(runtime.Logger);

        (await db.StreamLengthAsync(_streamKey)).ShouldBe(0);
        (await db.StreamGroupInfoAsync(_streamKey)).Select(x => x.Name).ShouldContain("purge-7051");
    }

    private async Task waitForGroupAsync(IDatabase db)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await db.KeyExistsAsync(_streamKey) &&
                (await db.StreamGroupInfoAsync(_streamKey)).Any(x => x.Name == "purge-7051"))
            {
                return;
            }

            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The listener never created its consumer group");
    }
}

public record PurgeMessage(string Text);

public class PurgeTracker
{
    public TaskCompletionSource<string> Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class PurgeMessageHandler
{
    public static void Handle(PurgeMessage message, PurgeTracker tracker) => tracker.Handled.TrySetResult(message.Text);
}
