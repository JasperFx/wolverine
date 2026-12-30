using System.Collections.Concurrent;
using System.Text.Json;
using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Runtime;
using Wolverine.Runtime.Batching;
using Wolverine.SignalR.Client;
using Wolverine.SignalR.Internals;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.SignalR.Tests;

public record BatchedReading7118(int Number) : WebSocketMessage;

public class BatchedReadings7118
{
    public int Handled;
    public int Batches;
    public bool UsesTheHub { get; init; }
    public ConcurrentBag<string> Calls { get; } = new();
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static class BatchedReading7118Handler
{
    public static async Task Handle(BatchedReading7118[] readings, BatchedReadings7118 batches, IMessageBus bus)
    {
        await batches.Gate.Task;
        if (batches.UsesTheHub)
        {
            await bus.PublishAsync(new ServerNews7118(readings.Length));
            await bus.InvokeAsync(new PlainCall7118("handler"));
        }

        Interlocked.Increment(ref batches.Batches);
        Interlocked.Add(ref batches.Handled, readings.Length);
    }
}

public record PlainCall7118(string From) : WebSocketMessage;

public record ServerNews7118(int Number) : WebSocketMessage;

public static class PlainCall7118Handler
{
    public static void Handle(PlainCall7118 call, BatchedReadings7118 batches) => batches.Calls.Add(call.From);
}

/// <summary>Counts what is put into batches</summary>
public class CountingBatcher7118 : IMessageBatcher
{
    public int Batched;

    public IEnumerable<Envelope> Group(IReadOnlyList<Envelope> envelopes)
    {
        Interlocked.Add(ref Batched, envelopes.Count);
        yield return new Envelope(envelopes.Select(x => (BatchedReading7118)x.Message!).ToArray(), envelopes);
    }

    public Type BatchMessageType => typeof(BatchedReading7118[]);
}

/// <summary>
/// GH-7118. SignalR listeners are not under back pressure, so nothing limited the messages waiting in their batches, and
/// what a client sees while they are at the limit
/// </summary>
public class batches_are_limited_7118
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task no_more_messages_wait_in_batches_than_the_limit(bool inline)
    {
        var port = PortFinder.GetAvailablePort();
        var batches = new BatchedReadings7118();
        var batcher = new CountingBatcher7118();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(opts => opts.ListenLocalhost(port));
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(batches);
        builder.Host.UseWolverine(opts =>
        {
            opts.ServiceName = "Server";
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BatchedReading7118Handler));

            var hub = opts.UseSignalR().BufferedInMemory(new BufferingLimits(20, 10));
            if (inline) hub.ProcessInline();

            opts.BatchMessagesOf<BatchedReading7118>(x =>
            {
                x.BatchSize = 10;
                x.TriggerTime = 100.Milliseconds();
                x.Batcher = batcher;
            });
        });

        await using var app = builder.Build();
        app.MapWolverineSignalRHub();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = "Client";
            opts.Discovery.DisableConventionalDiscovery();
            opts.UseClientToSignalR(port);
            opts.PublishMessage<BatchedReading7118>().ToSignalRWithClient(port);
        }).StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var bus = client.MessageBus();

            // A hub call that waits holds up its sender, so not awaited here
            var sending = Task.Run(async () =>
            {
                for (var i = 0; i < 100; i++) await bus.PublishAsync(new BatchedReading7118(i));
            }, TestContext.Current.CancellationToken);

            await waitUntil(() => Volatile.Read(ref batcher.Batched) >= 20);

            // Longer than the 2 seconds back pressure takes to notice
            await Task.Delay(4.Seconds(), TestContext.Current.CancellationToken);
            Volatile.Read(ref batcher.Batched).ShouldBe(20);

            batches.Gate.SetResult();
            await sending;
            await waitUntil(() => Volatile.Read(ref batches.Handled) == 100);
        }
        finally
        {
            batches.Gate.TrySetResult();
            await client.StopAsync(CancellationToken.None);
            await app.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// At the limit: the connections stay up past their timeouts, and what the server sends arrives. An inline endpoint
    /// holds up only the connection that sends the batched messages, a buffered one holds up every message that comes in
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task what_clients_see_while_messages_wait_for_a_batch(bool inline)
    {
        var port = PortFinder.GetAvailablePort();
        var batches = new BatchedReadings7118();
        await using var app = buildServer(port, inline, batches);
        await app.StartAsync(TestContext.Current.CancellationToken);

        var news = 0;
        var dropped = 0;
        await using var sender = await connectAsync(port, () => Interlocked.Increment(ref news),
            () => Interlocked.Increment(ref dropped));
        await using var bystander = await connectAsync(port, () => { }, () => Interlocked.Increment(ref dropped));

        try
        {
            var limit = app.Services.GetRequiredService<IWolverineRuntime>().Options.Transports
                .GetOrCreate<SignalRTransport>().BatchMemberLimit;

            for (var i = 0; i < 100; i++) await sendAsync(sender, new BatchedReading7118(i));
            await sendAsync(sender, new PlainCall7118("sender"));

            // Every lane of a buffered endpoint is waiting then
            var lanes = inline ? 1 : theLanes;
            await waitUntil(() => limit.Held == 20 && limit.Waiting == lanes);
            await sendAsync(bystander, new PlainCall7118("bystander"));

            // Twice the timeout of both sides
            await Task.Delay(6.Seconds(), TestContext.Current.CancellationToken);

            dropped.ShouldBe(0);
            sender.State.ShouldBe(HubConnectionState.Connected);
            bystander.State.ShouldBe(HubConnectionState.Connected);
            batches.Calls.ShouldBe(inline ? ["bystander"] : []);

            await app.MessageBus().PublishAsync(new ServerNews7118(1));
            await waitUntil(() => Volatile.Read(ref news) == 1);

            batches.Gate.SetResult();
            await waitUntil(() => Volatile.Read(ref batches.Handled) == 100 && batches.Calls.Count == 2);
        }
        finally
        {
            batches.Gate.TrySetResult();
            await app.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// The batches run on their own queue, so they finish with every lane of the hub's listener waiting, and make room.
    /// Also when their handler sends to the hub, and invokes a message that otherwise arrives through that listener
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task it_never_locks_up(bool inline)
    {
        var port = PortFinder.GetAvailablePort();
        var batches = new BatchedReadings7118 { UsesTheHub = true };
        await using var app = buildServer(port, inline, batches);
        await app.StartAsync(TestContext.Current.CancellationToken);

        var news = 0;
        await using var client = await connectAsync(port, () => Interlocked.Increment(ref news), () => { });

        try
        {
            var limit = app.Services.GetRequiredService<IWolverineRuntime>().Options.Transports
                .GetOrCreate<SignalRTransport>().BatchMemberLimit;

            for (var i = 0; i < 500; i++)
            {
                await sendAsync(client, new BatchedReading7118(i));
                if (i % 50 == 0) await sendAsync(client, new PlainCall7118("client"));
            }

            await waitUntil(() => limit.Held == 20 && limit.Waiting == (inline ? 1 : theLanes));
            batches.Gate.SetResult();

            await waitUntil(() => Volatile.Read(ref batches.Handled) == 500 &&
                                  batches.Calls.Count(x => x == "client") == 10 &&
                                  Volatile.Read(ref news) == Volatile.Read(ref batches.Batches));

            batches.Calls.Count(x => x == "handler").ShouldBe(batches.Batches);
            await waitUntil(() => limit.Held == 0 && limit.Waiting == 0);
        }
        finally
        {
            batches.Gate.TrySetResult();
            await app.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>A stop does not wait for the batches, and a waiting message is not queued again and again</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_stop_ends_the_wait(bool inline)
    {
        var port = PortFinder.GetAvailablePort();
        var batches = new BatchedReadings7118();
        await using var app = buildServer(port, inline, batches);
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var sender = await connectAsync(port, () => { }, () => { });

        try
        {
            var runtime = (WolverineRuntime)app.Services.GetRequiredService<IWolverineRuntime>();
            var limit = runtime.Options.Transports.GetOrCreate<SignalRTransport>().BatchMemberLimit;
            var agent = runtime.Endpoints.ActiveListeners().OfType<ListeningAgent>()
                .Single(x => x.Endpoint is SignalRTransport);

            for (var i = 0; i < 40; i++) await sendAsync(sender, new BatchedReading7118(i));
            await waitUntil(() => limit.Held == 20 && limit.Waiting > 0);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            await agent.StopAndDrainAsync();
            watch.Elapsed.ShouldBeLessThan(5.Seconds());

            // Whatever else was on its way in gives up at once, and nothing more gets into a batch
            await waitUntil(() => limit.Waiting == 0);
            limit.Held.ShouldBe(20);
        }
        finally
        {
            batches.Gate.TrySetResult();
            await app.StopAsync(CancellationToken.None);
        }
    }

    private const int theLanes = 4;

    private static WebApplication buildServer(int port, bool inline, BatchedReadings7118 batches)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(opts => opts.ListenLocalhost(port));
        builder.Services.AddSingleton(batches);
        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BatchedReading7118Handler))
                .IncludeType(typeof(PlainCall7118Handler));

            var hub = opts.UseSignalR(x =>
            {
                x.KeepAliveInterval = 500.Milliseconds();
                x.ClientTimeoutInterval = 3.Seconds();
            }).BufferedInMemory(new BufferingLimits(20, 10));

            if (inline)
            {
                hub.ProcessInline();
            }
            else
            {
                hub.MaximumParallelMessages(theLanes);
            }

            opts.PublishMessage<ServerNews7118>().ToSignalR();
            opts.BatchMessagesOf<BatchedReading7118>(x =>
            {
                x.BatchSize = 10;
                x.TriggerTime = 100.Milliseconds();
            });
        });

        var app = builder.Build();
        app.MapWolverineSignalRHub();
        return app;
    }

    // A plain SignalR client, for its connection to be the only thing between the test and the hub
    private static async Task<HubConnection> connectAsync(int port, Action onMessage, Action onDropped)
    {
        var connection = new HubConnectionBuilder().WithUrl($"http://localhost:{port}/messages").Build();
        connection.KeepAliveInterval = 500.Milliseconds();
        connection.ServerTimeout = 3.Seconds();
        connection.On<string>("ReceiveMessage", _ => onMessage());
        connection.Closed += _ =>
        {
            onDropped();
            return Task.CompletedTask;
        };

        await connection.StartAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    // Send, not Invoke: it does not wait for the hub method to return
    private static Task sendAsync<T>(HubConnection connection, T message)
    {
        var json = JsonSerializer.Serialize(new
        {
            specversion = "1.0",
            id = Guid.NewGuid(),
            type = typeof(T).ToMessageTypeName(),
            data = message
        }, JsonSerializerOptions.Web);

        return connection.SendAsync("ReceiveMessage", json, TestContext.Current.CancellationToken);
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 20.Seconds()) throw new TimeoutException();
            await Task.Delay(50);
        }
    }
}
