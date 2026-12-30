using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
///     What a buffered (in memory) sender does with the messages it still holds when the application stops, and when
///     its sending is paused. The transport here is a fake one over the real <see cref="BatchedSender" />, which most
///     of the broker transports use
/// </summary>
public class buffered_senders_drain : IAsyncLifetime
{
    private readonly DrainProtocol theProtocol = new();
    private readonly DrainLoggerProvider theLogs = new();
    private readonly DrainGate theGate = new();
    private IHost _host = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        theProtocol.Release();
        theGate.Release.TrySetResult();
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task startAsync(Action<DrainEndpoint>? configure = null, Action<WolverineOptions>? options = null)
    {
        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().AddProvider(theLogs))
            .UseWolverine(opts =>
            {
                var transport = new DrainTransport(theProtocol, configure ?? (_ => { }));
                opts.Transports.Add(transport);

                opts.Discovery.DisableConventionalDiscovery().IncludeType<DrainHandler>();
                opts.Services.AddSingleton(theGate);
                opts.Durability.DrainTimeout = 10.Seconds();

                opts.PublishMessage<DrainMessage>().To("drain://one");
                options?.Invoke(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private async Task publishAsync(int count, int from = 0)
    {
        for (var i = from; i < from + count; i++)
        {
            await _host.MessageBus().PublishAsync(new DrainMessage(i));
        }
    }

    private SendingAgent agentFor(string uri = "drain://one") =>
        _host.GetRuntime().Endpoints.GetOrBuildSendingAgent(uri.ToUri()).ShouldBeAssignableTo<SendingAgent>()!;

    private static async Task waitUntilAsync(Func<bool> condition, string description)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 10.Seconds()) throw new TimeoutException($"Timed out waiting until {description}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private string[] lossWarnings() => theLogs.Entries
        .Where(x => x.Level == LogLevel.Warning && x.Message.Contains("lost")).Select(x => x.Message).ToArray();

    // ------------------------------ shutdown

    [Fact]
    public async Task a_batch_that_is_not_full_yet_is_sent_without_waiting_out_its_timeout()
    {
        await startAsync(e => e.MessageBatchTimeout = 1.Minutes());
        await publishAsync(10);

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 10));
        watch.Elapsed.ShouldBeLessThan(8.Seconds());
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task everything_waiting_behind_a_slow_broker_is_sent_once_and_in_order()
    {
        theProtocol.Delay = 50.Milliseconds();
        await startAsync(e => e.MessageBatchSize = 100);
        await publishAsync(1000);

        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 1000));
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task what_a_handler_cascades_while_the_local_queues_drain_is_sent()
    {
        await startAsync();
        await _host.MessageBus().PublishAsync(new DrainTrigger(5));
        await theGate.Entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var stopping = _host.StopAsync(TestContext.Current.CancellationToken);
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        theGate.Release.TrySetResult();
        await stopping;

        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 5));
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_batch_that_fails_once_during_the_shutdown_is_sent_again()
    {
        await startAsync(e => e.MessageBatchTimeout = 1.Minutes());
        theProtocol.FailuresToGo = 1;
        await publishAsync(10);

        await _host.StopAsync(TestContext.Current.CancellationToken);

        // A failed batch goes out again behind what was sent in the meantime, as it does without a shutdown
        theProtocol.Attempts.ShouldBeGreaterThan(1);
        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 10), ignoreOrder: true);
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task every_tenant_of_a_tenanted_sender_is_drained()
    {
        await startAsync(e =>
        {
            e.MessageBatchTimeout = 1.Minutes();
            e.IsTenanted = true;
        });

        foreach (var (tenant, number) in new[] { ("red", 0), ("blue", 1), ("red", 2) })
        {
            await _host.MessageBus().PublishAsync(new DrainMessage(number), new DeliveryOptions { TenantId = tenant });
        }

        await _host.MessageBus().PublishAsync(new DrainMessage(3));

        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe([0, 1, 2, 3], ignoreOrder: true);
    }

    [Fact]
    public async Task an_inline_send_that_failed_gets_its_next_attempt_before_the_host_stops()
    {
        theProtocol.FailuresToGo = 1;
        await startAsync(e => e.Mode = EndpointMode.Inline);

        // Answers normally, and leaves the message to be tried again in the background
        await publishAsync(1);
        theProtocol.Numbers.ShouldBeEmpty();

        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe([0]);
    }

    [Fact]
    public async Task with_the_broker_down_the_stop_does_not_hang_and_one_warning_says_what_is_lost()
    {
        theProtocol.FailuresToGo = int.MaxValue;
        await startAsync(e => e.PingIntervalForCircuitResume = 1.Hours());
        await publishAsync(10);
        await waitUntilAsync(() => agentFor().Latched, "the circuit is open");
        await publishAsync(20, 10);
        var attempts = theProtocol.Attempts;

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);
        watch.Elapsed.ShouldBeLessThan(8.Seconds());

        // The circuit watcher's pings already say that the broker is down
        theProtocol.Attempts.ShouldBe(attempts);

        var warning = lossWarnings().ShouldHaveSingleItem();
        warning.ShouldContain("30 ");
        warning.ShouldContain("drain://one");
        warning.ShouldContain(typeof(DrainMessage).FullName!);
    }

    [Fact]
    public async Task a_broker_that_never_answers_holds_the_stop_for_the_drain_timeout_at_most()
    {
        theProtocol.Hold();
        await startAsync(options: opts =>
        {
            opts.Durability.DrainTimeout = 1.Seconds();
            foreach (var name in new[] { "two", "three", "four" })
            {
                opts.PublishMessage<DrainMessage>().To($"drain://{name}");
            }
        });
        await publishAsync(5);

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);

        // One timeout for the four of them, not one each
        watch.Elapsed.ShouldBeInRange(900.Milliseconds(), 3.Seconds());
        lossWarnings().Length.ShouldBe(4);
        lossWarnings().ShouldAllBe(x => x.Contains("5 "));
    }

    [Fact]
    public async Task the_drain_ends_when_the_shutdown_token_of_the_host_is_cancelled()
    {
        theProtocol.Hold();
        await startAsync(options: opts => opts.Durability.DrainTimeout = 1.Minutes());
        await publishAsync(5);

        using var shutdown = new CancellationTokenSource(500.Milliseconds());
        var watch = Stopwatch.StartNew();
        await _host.GetRuntime().StopAsync(shutdown.Token);

        watch.Elapsed.ShouldBeLessThan(10.Seconds());
        lossWarnings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_handler_that_outlasts_the_drain_timeout_leaves_the_senders_their_time()
    {
        theProtocol.Delay = 100.Milliseconds();
        await startAsync(e =>
        {
            e.MessageBatchTimeout = 1.Minutes();
            e.MaximumEnvelopeRetryStorage = 1000;
        }, opts => opts.Durability.DrainTimeout = 2.Seconds());

        // Its handler goes on until this test is over
        await _host.MessageBus().PublishAsync(new DrainTrigger(5));
        await theGate.Entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        await publishAsync(950);

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);

        watch.Elapsed.ShouldBeInRange(1900.Milliseconds(), 8.Seconds());
        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 950));
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_quick_stop_stands_for_a_crash_and_drains_nothing()
    {
        await startAsync(e => e.MessageBatchTimeout = 1.Minutes());
        await publishAsync(10);

        _host.GetRuntime().StopMode = StopMode.Quick;
        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_wolverine_control_endpoint_does_not_hold_up_the_stop()
    {
        // A command for a node that has gone is no loss
        theProtocol.Hold();
        await startAsync(e => e.Role = EndpointRole.System);
        await publishAsync(5);

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);

        watch.Elapsed.ShouldBeLessThan(5.Seconds());
        lossWarnings().ShouldBeEmpty();
    }

    // ------------------------------ pause

    [Fact]
    public async Task a_pause_and_resume_sends_everything_once_and_in_order()
    {
        theProtocol.Hold();
        await startAsync(e =>
        {
            e.MessageBatchSize = 10;
            e.MaximumEnvelopeRetryStorage = 1000;
        });

        // One batch in flight, four behind it
        await publishAsync(50);
        await waitUntilAsync(() => theProtocol.Inside == 1, "a batch is in flight");

        await agentFor().PauseAsync(1.Hours());
        await publishAsync(50, 50);

        theProtocol.Release();
        await agentFor().ResumeSendingAsync();

        await waitUntilAsync(() => theProtocol.Numbers.Length >= 100, "all are sent");
        await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);
        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 100));
    }

    [Fact]
    public async Task the_messages_whose_failure_starts_a_pause_are_sent_after_it()
    {
        theProtocol.FailuresToGo = 1;
        await startAsync(e => e.MaximumEnvelopeRetryStorage = 1000,
            opts => opts.SendingFailure.OnException<DrainException>().PauseSending(500.Milliseconds()));

        await publishAsync(10);
        await waitUntilAsync(() => agentFor().Latched, "the rule paused the agent");
        await publishAsync(5, 10);

        await waitUntilAsync(() => !agentFor().Latched, "the pause is over");
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);

        // Each once. A message published at the moment the pause starts can get in among the failed ones
        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 15), ignoreOrder: true);
    }

    [Fact]
    public async Task an_inline_sender_cannot_be_paused_and_sends_the_message_again()
    {
        theProtocol.FailuresToGo = 1;
        await startAsync(e => e.Mode = EndpointMode.Inline,
            opts => opts.SendingFailure.OnException<DrainException>().PauseSending(500.Milliseconds()));

        await publishAsync(1);
        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe([0]);
    }

    [Fact]
    public async Task a_stop_during_a_pause_makes_one_last_attempt_with_what_was_held()
    {
        await startAsync(e => e.MaximumEnvelopeRetryStorage = 1000);
        await agentFor().PauseAsync(1.Hours());
        await publishAsync(250);
        theProtocol.Numbers.ShouldBeEmpty();

        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 250));
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task the_last_attempt_fails_when_the_broker_is_still_down_and_the_warning_counts_every_message()
    {
        theProtocol.FailuresToGo = int.MaxValue;
        await startAsync(e => e.MaximumEnvelopeRetryStorage = 1000,
            opts => opts.SendingFailure.OnException<DrainException>().PauseSending(1.Hours()));

        await publishAsync(10);
        await waitUntilAsync(() => agentFor().Latched, "the rule paused the agent");
        await publishAsync(5, 10);
        await waitUntilAsync(() => agentFor().QueueDepth == 0, "everything is held");
        var attempts = theProtocol.Attempts;

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);
        watch.Elapsed.ShouldBeLessThan(5.Seconds());

        theProtocol.Attempts.ShouldBeGreaterThan(attempts);
        lossWarnings().ShouldHaveSingleItem().ShouldStartWith("15 message(s) to drain://one");
    }

    [Fact]
    public async Task the_last_attempts_of_all_paused_senders_end_after_five_seconds()
    {
        await startAsync(options: opts =>
        {
            opts.Durability.DrainTimeout = 30.Seconds();
            opts.PublishMessage<DrainMessage>().To("drain://two");
        });
        await agentFor().PauseAsync(1.Hours());
        await agentFor("drain://two").PauseAsync(1.Hours());
        await publishAsync(5);
        theProtocol.Hold();

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);
        watch.Elapsed.ShouldBeInRange(4500.Milliseconds(), 9.Seconds());

        lossWarnings().Length.ShouldBe(2);
        lossWarnings().ShouldAllBe(x => x.StartsWith("5 message(s)") && x.Contains("5 were still on their way") &&
                                        x.Contains("may have arrived"));
    }

    // ------------------------------ GH-7145: a ScheduleRetry rule

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Inline)]
    public async Task every_scheduled_retry_of_the_rule_is_made_at_its_time(EndpointMode mode)
    {
        theProtocol.FailuresToGo = 2;
        await startAsync(e => e.Mode = mode,
            opts => opts.SendingFailure.OnException<DrainException>()
                .ScheduleRetry(500.Milliseconds(), 1500.Milliseconds()));

        await publishAsync(1);
        await waitUntilAsync(() => theProtocol.Numbers.Length > 0, "the message is sent");
        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe([0]);
        var times = theProtocol.AttemptTimes;
        times.Length.ShouldBe(3);
        times[1].Subtract(times[0]).ShouldBeInRange(450.Milliseconds(), 1300.Milliseconds());
        times[2].Subtract(times[1]).ShouldBeInRange(1450.Milliseconds(), 2500.Milliseconds());
    }

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_retry_that_is_not_due_at_the_stop_gets_one_last_attempt(EndpointMode mode)
    {
        theProtocol.FailuresToGo = 1;
        await startWithARetryInAnHourAsync(mode);

        await _host.StopAsync(TestContext.Current.CancellationToken);

        theProtocol.Numbers.ShouldBe([0]);
        lossWarnings().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_retry_whose_last_attempt_at_the_stop_fails_is_in_the_warning(EndpointMode mode)
    {
        theProtocol.FailuresToGo = int.MaxValue;
        await startWithARetryInAnHourAsync(mode);

        var watch = Stopwatch.StartNew();
        await _host.StopAsync(TestContext.Current.CancellationToken);

        watch.Elapsed.ShouldBeLessThan(5.Seconds());
        theProtocol.Attempts.ShouldBe(2);
        lossWarnings().ShouldHaveSingleItem().ShouldStartWith("1 message(s) to drain://one");
    }

    private async Task startWithARetryInAnHourAsync(EndpointMode mode)
    {
        await startAsync(e => e.Mode = mode,
            opts => opts.SendingFailure.OnException<DrainException>().ScheduleRetry(1.Hours()));
        await publishAsync(1);
        await waitUntilAsync(() => theProtocol.Attempts == 1, "the first attempt failed");
    }

    [Fact]
    public async Task a_retry_that_comes_due_during_a_pause_waits_for_the_end_of_the_pause()
    {
        theProtocol.FailuresToGo = 1;
        await startAsync(options: opts =>
            opts.SendingFailure.OnException<DrainException>().ScheduleRetry(1.Seconds()));
        await publishAsync(1);
        await waitUntilAsync(() => theProtocol.Attempts == 1, "the first attempt failed");
        await agentFor().PauseAsync(1.Hours());

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        theProtocol.Attempts.ShouldBe(1);

        await agentFor().ResumeSendingAsync();
        await waitUntilAsync(() => theProtocol.Numbers.Length > 0, "the message is sent");
        theProtocol.Numbers.ShouldBe([0]);
    }

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_message_that_expired_before_its_retry_is_discarded(EndpointMode mode)
    {
        theProtocol.FailuresToGo = 1;
        await startAsync(e => e.Mode = mode,
            opts => opts.SendingFailure.OnException<DrainException>().ScheduleRetry(1500.Milliseconds()));

        await _host.MessageBus().PublishAsync(new DrainMessage(0), new DeliveryOptions { DeliverWithin = 1.Seconds() });
        await waitUntilAsync(() => theProtocol.Attempts == 1, "the first attempt failed");
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);

        theProtocol.Attempts.ShouldBe(1);
        theProtocol.Numbers.ShouldBeEmpty();
    }

    // ------------------------------ GH-7150: the cleanup of idle sending agents

    // Only ever reached through EndpointFor(), so nothing else keeps its agent
    private static readonly Uri theIdleUri = new("drain://idle");

    private Task startWithAShortIdleTimeoutAsync(Action<DrainEndpoint>? configure = null,
        Action<WolverineOptions>? options = null)
    {
        return startAsync(configure, opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.SendingAgentIdleTimeout = 500.Milliseconds();
            options?.Invoke(opts);
        });
    }

    private async Task sendToIdleEndpointAsync(int count, DeliveryOptions? options = null)
    {
        for (var i = 0; i < count; i++)
        {
            await _host.MessageBus().EndpointFor(theIdleUri).SendAsync(new DrainMessage(i), options);
        }
    }

    private bool idleAgentIsActive() =>
        _host.GetRuntime().Endpoints.ActiveSendingAgents().Any(x => x.Destination == theIdleUri);

    [Fact]
    public async Task an_idle_agent_whose_pause_holds_messages_is_kept_until_it_sent_them()
    {
        await startWithAShortIdleTimeoutAsync();
        var agent = agentFor("drain://idle");
        await agent.PauseAsync(1.Hours());
        await sendToIdleEndpointAsync(5);

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        await agent.ResumeSendingAsync();

        await waitUntilAsync(() => theProtocol.Numbers.Length == 5, "the messages are sent");
        theProtocol.Numbers.ShouldBe(Enumerable.Range(0, 5));

        // For a whole idle timeout from then on, and no longer
        idleAgentIsActive().ShouldBeTrue();
        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
    }

    [Fact]
    public async Task an_idle_agent_whose_open_circuit_holds_messages_is_kept_until_it_sent_them()
    {
        theProtocol.FailuresToGo = int.MaxValue;
        await startWithAShortIdleTimeoutAsync(e => e.PingIntervalForCircuitResume = 200.Milliseconds());
        var agent = agentFor("drain://idle");
        await sendToIdleEndpointAsync(5);
        await waitUntilAsync(() => agent.Latched, "the circuit is open");

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        theProtocol.FailuresToGo = 0;

        await waitUntilAsync(() => theProtocol.Numbers.Length == 5, "the messages are sent");
        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
    }

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Inline)]
    public async Task an_idle_agent_with_a_message_waiting_for_its_retry_is_kept(EndpointMode mode)
    {
        theProtocol.FailuresToGo = 1;
        await startWithAShortIdleTimeoutAsync(e => e.Mode = mode,
            opts => opts.SendingFailure.OnException<DrainException>().ScheduleRetry(3.Seconds()));
        await sendToIdleEndpointAsync(1);
        await waitUntilAsync(() => theProtocol.Attempts == 1, "the first attempt failed");

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        idleAgentIsActive().ShouldBeTrue();

        await waitUntilAsync(() => theProtocol.Numbers.Length == 1, "the message is sent");
        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
    }

    [Fact]
    public async Task an_idle_agent_with_a_batch_that_the_broker_does_not_answer_is_kept()
    {
        theProtocol.Hold();
        await startWithAShortIdleTimeoutAsync();
        await sendToIdleEndpointAsync(5);

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        idleAgentIsActive().ShouldBeTrue();

        theProtocol.Release();
        await waitUntilAsync(() => theProtocol.Numbers.Length == 5, "the messages are sent");
        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
    }

    [Fact]
    public async Task messages_that_expired_do_not_keep_an_idle_agent()
    {
        await startWithAShortIdleTimeoutAsync();
        await agentFor("drain://idle").PauseAsync(1.Hours());
        await sendToIdleEndpointAsync(5, new DeliveryOptions { DeliverWithin = 1.Seconds() });

        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
    }

    [Fact]
    public async Task a_command_for_a_node_that_has_gone_does_not_keep_an_idle_agent()
    {
        // GH-1908. Nobody will ever answer at the control endpoint of such a node
        theProtocol.FailuresToGo = int.MaxValue;
        await startWithAShortIdleTimeoutAsync(e => e.PingIntervalForCircuitResume = 1.Hours());
        var agent = agentFor("drain://idle");
        await _host.MessageBus().EndpointFor(theIdleUri).SendAsync(new NodeIsLeaving());
        await waitUntilAsync(() => agent.Latched, "the circuit is open");

        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
        lossWarnings().ShouldBeEmpty();
    }

    // As a handler's context sends one
    private ValueTask replyAsync() => _host.MessageBus().EndpointFor(theIdleUri)
        .SendAsync(new DrainMessage(99), new DeliveryOptions { IsResponse = true });

    [Fact]
    public async Task a_reply_to_a_node_that_has_gone_does_not_keep_an_idle_agent()
    {
        theProtocol.FailuresToGo = int.MaxValue;
        await startWithAShortIdleTimeoutAsync(e => e.PingIntervalForCircuitResume = 1.Hours());
        var agent = agentFor("drain://idle");
        await replyAsync();
        await waitUntilAsync(() => agent.Latched, "the circuit is open");

        await waitUntilAsync(() => !idleAgentIsActive(), "the agent is removed");
        lossWarnings().ShouldHaveSingleItem().ShouldStartWith("1 message(s) to drain://idle");
    }

    [Fact]
    public void a_reply_keeps_an_idle_agent_until_it_has_waited_for_the_idle_timeout()
    {
        var settings = new DurabilitySettings { SendingAgentIdleTimeout = 1.Minutes() };
        var reply = new Envelope { IsResponse = true, SentAt = DateTimeOffset.UtcNow.AddSeconds(-50) };
        ShutdownDrain.IsWorthKeeping(reply, settings).ShouldBeTrue();

        reply.SentAt = DateTimeOffset.UtcNow.AddSeconds(-70);
        ShutdownDrain.IsWorthKeeping(reply, settings).ShouldBeFalse();
    }

    [Fact]
    public async Task an_ordinary_message_beside_an_old_reply_keeps_an_idle_agent()
    {
        theProtocol.FailuresToGo = int.MaxValue;
        await startWithAShortIdleTimeoutAsync(e => e.PingIntervalForCircuitResume = 1.Hours());
        var agent = agentFor("drain://idle");
        await replyAsync();
        await sendToIdleEndpointAsync(1);
        await waitUntilAsync(() => agent.Latched, "the circuit is open");

        await Task.Delay(2.Seconds(), TestContext.Current.CancellationToken);
        idleAgentIsActive().ShouldBeTrue();
    }
}

public record DrainMessage(int Number);

public record DrainTrigger(int Count);

public class DrainException() : Exception("The broker is not there");

public class DrainGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class DrainHandler
{
    public static async Task<OutgoingMessages> Handle(DrainTrigger trigger, DrainGate gate)
    {
        gate.Entered.TrySetResult();
        await gate.Release.Task;

        var messages = new OutgoingMessages();
        for (var i = 0; i < trigger.Count; i++) messages.Add(new DrainMessage(i));
        return messages;
    }
}

internal class DrainTransport : TransportBase<DrainEndpoint>
{
    private readonly LightweightCache<Uri, DrainEndpoint> _endpoints;

    public DrainTransport(DrainProtocol protocol, Action<DrainEndpoint> configure) : base("drain", "Drain", ["drain"])
    {
        _endpoints = new LightweightCache<Uri, DrainEndpoint>(uri =>
        {
            var endpoint = new DrainEndpoint(uri, protocol);
            configure(endpoint);
            return endpoint;
        });
    }

    protected override IEnumerable<DrainEndpoint> endpoints() => _endpoints;
    protected override DrainEndpoint findEndpointByUri(Uri uri) => _endpoints[uri];
    public override ValueTask InitializeAsync(IWolverineRuntime runtime) => ValueTask.CompletedTask;
}

internal class DrainEndpoint(Uri uri, DrainProtocol protocol) : Endpoint(uri, EndpointRole.Application)
{
    public bool IsTenanted { get; set; }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        if (SendsInline) return new DrainInlineSender(Uri, protocol);
        if (!IsTenanted) return batched(runtime);

        var tenanted = new CallbackAwareTenantedSender(Uri, TenantedIdBehavior.FallbackToDefault, batched(runtime));
        tenanted.RegisterSender("red", batched(runtime));
        tenanted.RegisterSender("blue", batched(runtime));
        return tenanted;
    }

    private BatchedSender batched(IWolverineRuntime runtime) => new(this, protocol,
        runtime.Cancellation, runtime.LoggerFactory.CreateLogger<BatchedSender>());

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver) =>
        throw new NotSupportedException();
}

internal class DrainInlineSender(Uri destination, DrainProtocol protocol) : ISender
{
    public bool SupportsNativeScheduledSend => false;
    public Uri Destination => destination;
    public Task<bool> PingAsync() => Task.FromResult(true);

    public async ValueTask SendAsync(Envelope envelope) =>
        await protocol.SendAsync(new OutgoingMessageBatch(destination, [envelope]));
}

internal class DrainProtocol : ISenderProtocol
{
    private readonly List<int> _numbers = [];
    private readonly List<DateTimeOffset> _attemptTimes = [];
    private TaskCompletionSource? _held;
    private int _attempts;
    private int _inside;

    public TimeSpan Delay { get; set; }
    public int FailuresToGo { get; set; }
    public int Attempts => Volatile.Read(ref _attempts);
    public int Inside => Volatile.Read(ref _inside);

    public DateTimeOffset[] AttemptTimes
    {
        get
        {
            lock (_numbers) return _attemptTimes.ToArray();
        }
    }

    public int[] Numbers
    {
        get
        {
            lock (_numbers) return _numbers.ToArray();
        }
    }

    public void Hold() => _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Release() => _held?.TrySetResult();

    public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
    {
        await SendAsync(batch);
        await callback.MarkSuccessfulAsync(batch);
    }

    public async Task SendAsync(OutgoingMessageBatch batch)
    {
        Interlocked.Increment(ref _attempts);
        lock (_numbers) _attemptTimes.Add(DateTimeOffset.UtcNow);
        Interlocked.Increment(ref _inside);
        try
        {
            if (_held != null) await _held.Task;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
        }
        finally
        {
            Interlocked.Decrement(ref _inside);
        }

        if (FailuresToGo > 0)
        {
            FailuresToGo--;
            throw new DrainException();
        }

        lock (_numbers) _numbers.AddRange(batch.Messages.Select(x => x.Message).OfType<DrainMessage>().Select(x => x.Number));
    }
}

internal class DrainLoggerProvider : ILoggerProvider, ILogger
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public (LogLevel Level, string Message)[] Entries
    {
        get
        {
            lock (_entries) return _entries.ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
    }

    public void Dispose()
    {
    }
}
