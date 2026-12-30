using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MQTTnet;
using MQTTnet.Protocol;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace Wolverine.MQTT.Tests;

public record Slow7119(int Number);

public record Other7119(int Number);

public record Ask7119(int Number);

public record Answer7119(int Number);

public class Paused7119
{
    public int Others;
    public int Handled;
    public int Answers;
    public int Timeouts;
    public bool Asks { get; init; }
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static class Paused7119Handler
{
    public static async Task Handle(Slow7119 message, Paused7119 state, IMessageBus bus, CancellationToken token)
    {
        await state.Gate.Task;

        if (state.Asks)
        {
            try
            {
                await bus.InvokeAsync<Answer7119>(new Ask7119(message.Number), token, 3.Seconds());
                Interlocked.Increment(ref state.Answers);
            }
            catch (TimeoutException)
            {
                Interlocked.Increment(ref state.Timeouts);
            }
        }

        Interlocked.Increment(ref state.Handled);
    }

    public static void Handle(Other7119 message, Paused7119 state) => Interlocked.Increment(ref state.Others);
}

public static class Ask7119Handler
{
    public static Answer7119 Handle(Ask7119 message) => new(message.Number);
}

/// <summary>
/// GH-7119, against a real broker: what still reaches a node while back pressure has stopped one of its listeners. The
/// broker counts the unacknowledged messages of the whole connection. If the client names no Receive Maximum, Mosquitto
/// allows 20, and one paused topic held up all the others and every reply. MQTTnet's own server has no such limit
/// </summary>
[Collection("mosquitto")]
public class mosquitto_while_a_listener_is_paused_7119
{
    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce)]
    public async Task other_topics_and_replies_still_arrive(MqttQualityOfServiceLevel quality)
    {
        var state = new Paused7119();
        await using var nodes = await Nodes.StartAsync(quality, state);

        // Both work before the pause
        await nodes.Sender.MessageBus().PublishAsync(new Other7119(0));
        await waitUntil(() => state.Others == 1);
        (await asksAsync(nodes)).ShouldBeTrue();

        var before = await nodes.PauseAsync(60);
        await nodes.PublishAsync(1500);
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);
        nodes.Arrived.ShouldBe(before + 1500);

        await nodes.Sender.MessageBus().PublishAsync(new Other7119(1));
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);
        var otherArrived = Volatile.Read(ref state.Others) == 2;
        var answered = await asksAsync(nodes);

        nodes.Agent.Status.ShouldBe(ListeningStatus.TooBusy);

        // Afterwards everything goes on
        state.Gate.SetResult();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < 10.Seconds() && Volatile.Read(ref state.Handled) < 1560)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        otherArrived.ShouldBeTrue("a message on another topic of the same connection");
        answered.ShouldBeTrue("the reply to a request this node sent");
        state.Handled.ShouldBe(quality == MqttQualityOfServiceLevel.AtMostOnce ? 80 : 1560);
    }

    [Fact]
    public async Task handlers_that_wait_for_a_reply_can_still_empty_a_paused_listener()
    {
        var state = new Paused7119 { Asks = true };
        await using var nodes = await Nodes.StartAsync(MqttQualityOfServiceLevel.AtLeastOnce, state);

        await nodes.PauseAsync(60);
        await nodes.PublishAsync(1200);
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);

        var watch = Stopwatch.StartNew();
        state.Gate.SetResult();
        while (watch.Elapsed < 60.Seconds() && nodes.Agent.Status == ListeningStatus.TooBusy)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        state.Timeouts.ShouldBe(0);
        nodes.Agent.Status.ShouldBe(ListeningStatus.Accepting);
    }

    private static async Task<bool> asksAsync(Nodes nodes)
    {
        try
        {
            await nodes.Receiver.MessageBus()
                .InvokeAsync<Answer7119>(new Ask7119(1), TestContext.Current.CancellationToken, 5.Seconds());
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 20.Seconds()) throw new TimeoutException();
            await Task.Delay(50);
        }
    }

    /// <summary>One node that listens to two topics and asks, and one that sends and answers</summary>
    private sealed class Nodes : IAsyncDisposable
    {
        private int _arrived;
        private int _sent;
        private Paused7119 _state = null!;

        public IHost Receiver { get; private set; } = null!;
        public IHost Sender { get; private set; } = null!;
        public IListeningAgent Agent { get; private set; } = null!;
        public int Arrived => Volatile.Read(ref _arrived);

        public static async Task<Nodes> StartAsync(MqttQualityOfServiceLevel quality, Paused7119 state)
        {
            var id = Guid.NewGuid().ToString("N");
            var (slow, other, asks) = ($"slow7119/{id}", $"other7119/{id}", $"asks7119/{id}");
            var nodes = new Nodes { _state = state };

            nodes.Sender = await Host.CreateDefaultBuilder().UseWolverine(opts =>
            {
                opts.ServiceName = "sender" + id;
                connect(opts);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Ask7119Handler));
                opts.ListenToMqttTopic(asks);
                opts.PublishMessage<Slow7119>().ToMqttTopic(slow).QualityOfService(quality).SendInline();
                opts.PublishMessage<Other7119>().ToMqttTopic(other).SendInline();
            }).StartAsync(TestContext.Current.CancellationToken);

            nodes.Receiver = await Host.CreateDefaultBuilder().UseWolverine(opts =>
            {
                opts.ServiceName = "receiver" + id;
                connect(opts);
                opts.Services.AddSingleton(state);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Paused7119Handler));
                opts.ListenToMqttTopic(slow).QualityOfService(quality).BufferedInMemory(new BufferingLimits(20, 10))
                    .MaximumParallelMessages(5);
                opts.ListenToMqttTopic(other);
                opts.PublishMessage<Ask7119>().ToMqttTopic(asks).SendInline();
            }).StartAsync(TestContext.Current.CancellationToken);

            nodes.Agent = nodes.Receiver.GetRuntime().Endpoints.ActiveListeners()
                .Single(x => x.Endpoint.Uri.ToString().Contains(slow));
            nodes.Receiver.GetRuntime().Options.Transports.GetOrCreate<MqttTransport>().Client
                .ApplicationMessageReceivedAsync += args =>
            {
                if (args.ApplicationMessage.Topic == slow) Interlocked.Increment(ref nodes._arrived);
                return Task.CompletedTask;
            };

            return nodes;
        }

        // The broker counts the reply topic too. One of its own for each application, as both are node 1 here
        private static void connect(WolverineOptions opts)
        {
            opts.UseMqtt(x => x.WithClientOptions(c =>
                    c.WithTcpServer(MosquittoContainerFixture.Host, MosquittoContainerFixture.Port)))
                .ScopeReplyTopicToApplication();
        }

        public async Task PublishAsync(int count)
        {
            var bus = Sender.MessageBus();
            for (var i = 0; i < count; i++) await bus.PublishAsync(new Slow7119(_sent++));
        }

        /// <summary>Returns how many messages had arrived when back pressure stopped the listener</summary>
        public async Task<int> PauseAsync(int count)
        {
            await PublishAsync(count);
            await waitUntil(() => Agent.Status == ListeningStatus.TooBusy && Arrived == count);
            return Arrived;
        }

        public async ValueTask DisposeAsync()
        {
            _state.Gate.TrySetResult();
            await Sender.StopAsync(CancellationToken.None);
            await Receiver.StopAsync(CancellationToken.None);
            Sender.Dispose();
            Receiver.Dispose();
        }
    }
}
