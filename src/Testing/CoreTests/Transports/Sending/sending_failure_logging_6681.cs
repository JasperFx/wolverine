using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
/// GH-6681. A failed send attempt used to log twice at Error with the same exception ("Failure trying to send a
/// message batch" and "Failed to send outgoing envelopes batch"), and a sending failure rule's continuation ran
/// without logging anything. Now each failed attempt logs one line, and each time a rule takes a failure it logs
/// what the rule does, in the rule's own words
/// </summary>
public class sending_failure_logging_6681
{
    private const int Port = 2681;
    private static readonly Uri Destination = TcpEndpoint.ToUri(Port);

    [Fact]
    public async Task a_failed_send_attempt_is_logged_once()
    {
        var logs = new CapturingLoggerProvider();
        var endpoint = new LocalQueue("sending-failure-logging") { FailuresBeforeCircuitBreaks = 10 };
        var sender = Substitute.For<ISender>();
        sender.Destination.Returns(endpoint.Uri);

        await using var agent = new DurableSendingAgent(sender, new DurabilitySettings(),
            logs.CreateLogger("DurableSendingAgent"), Substitute.For<IMessageTracker>(),
            Substitute.For<IMessageOutbox>(), endpoint);

        var envelope = ObjectMother.Envelope();
        envelope.Destination = endpoint.Uri;
        var failure = new InvalidOperationException("Broker unreachable");

        await agent.MarkProcessingFailureAsync(new OutgoingMessageBatch(endpoint.Uri, [envelope]), failure);

        var error = logs.Records.Where(x => x.Level >= LogLevel.Error).ShouldHaveSingleItem();
        error.EventId.ShouldBe(TransportLoggerExtensions.OutgoingBatchFailedEventId);
        error.Message.ShouldStartWith("Failed to send outgoing envelopes batch");
        error.Exception.ShouldBeSameAs(failure);

        logs.Records.ShouldNotContain(x => x.Message.StartsWith("Failure trying to send a message batch"));
    }

    [Fact]
    public async Task a_sending_failure_rule_logs_its_description_when_its_continuation_runs()
    {
        var logs = new CapturingLoggerProvider();
        var recorded = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x =>
            {
                x.SetMinimumLevel(LogLevel.Debug);
                x.AddProvider(logs);
            })
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.StubAllExternalTransports(x => x.FailSendsTo(Destination));

                opts.PublishMessage<SendingFailureLoggingMessage>().ToPort(Port)
                    .ConfigureSending(sending => sending.OnException<SimulatedSendFailureException>()
                        .RetryOnce()
                        .Then.CustomAction((_, lifecycle, _) =>
                        {
                            recorded.TrySetResult(lifecycle.Envelope!);
                            return ValueTask.CompletedTask;
                        }, "Record the failed publication"));
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.MessageBus().PublishAsync(new SendingFailureLoggingMessage());

        var envelope = await recorded.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var applied = logs.Records
            .Where(x => x.EventId == TransportLoggerExtensions.SendingFailureRuleAppliedEventId)
            .ToArray();

        // One per failed attempt: the retry, then the custom action
        applied.Length.ShouldBe(2);
        applied.ShouldAllBe(x => x.Level == LogLevel.Information);

        applied[0].Message.ShouldContain("Send attempt 1");
        applied[0].Message.ShouldContain("Retry");
        applied[0].Message.ShouldContain(Destination.ToString());

        applied[1].Message.ShouldContain("Send attempt 2");
        applied[1].Message.ShouldContain(envelope.Id.ToString());
        applied[1].Message.ShouldContain(typeof(SimulatedSendFailureException).FullName!);
        applied[1].Message.ShouldContain("Record the failed publication");

        // And one Error line for each failed attempt, never two
        var errors = logs.Records.Where(x => x.Level >= LogLevel.Error && x.Message.Contains(Destination.ToString()))
            .ToArray();
        errors.Length.ShouldBe(2);
        errors.ShouldAllBe(x => x.EventId == TransportLoggerExtensions.OutgoingBatchFailedEventId);
    }

    [Fact]
    public async Task an_inline_sending_agent_logs_the_rule_too()
    {
        var logs = new CapturingLoggerProvider();
        var runtime = new CoreTests.Runtime.MockWolverineRuntime();
        var sender = Substitute.For<ISender>();
        sender.Destination.Returns(Destination);
        sender.SendAsync(Arg.Any<Envelope>()).Returns(_ => throw new TimeoutException("the broker is gone"));

        var policies = new SendingFailurePolicies();
        policies.OnException<TimeoutException>().Discard();

        await using var agent = new InlineSendingAgent(logs.CreateLogger("InlineSendingAgent"), sender,
            new TcpEndpoint(Port), Substitute.For<IMessageTracker>(), new DurabilitySettings(), runtime, policies);

        var envelope = ObjectMother.Envelope();
        envelope.Destination = Destination;

        await agent.SendOrThrowAsync(envelope);

        var applied = logs.Records
            .Where(x => x.EventId == TransportLoggerExtensions.SendingFailureRuleAppliedEventId)
            .ShouldHaveSingleItem();

        applied.Message.ShouldContain("Send attempt 1");
        applied.Message.ShouldContain("Discard");
        applied.Message.ShouldContain(typeof(TimeoutException).FullName!);
    }

    [Fact]
    public void the_policies_say_what_the_matching_rule_does_on_each_attempt()
    {
        var policies = new SendingFailurePolicies();
        policies.OnException<TimeoutException>()
            .RetryOnce()
            .Then.CustomAction((_, _, _) => ValueTask.CompletedTask, "Record the failed publication");

        var envelope = ObjectMother.Envelope();

        envelope.SendAttempts = 1;
        policies.DetermineAction(new TimeoutException(), envelope, out var first).ShouldNotBeNull();
        first.ShouldNotBeNull().Action.ShouldContain("Retry");
        first.Exceptions.ShouldContain(typeof(TimeoutException).FullName!);

        envelope.SendAttempts = 2;
        policies.DetermineAction(new TimeoutException(), envelope, out var second).ShouldNotBeNull();
        second.ShouldNotBeNull().Action.ShouldBe("Record the failed publication");

        // Out of attempts: the rule's own fallback
        envelope.SendAttempts = 3;
        policies.DetermineAction(new TimeoutException(), envelope, out var third).ShouldBeOfType<MoveToErrorQueue>();
        third.ShouldNotBeNull().Action.ShouldBe("Move to error queue");

        policies.DetermineAction(new DivideByZeroException(), envelope, out var none).ShouldBeNull();
        none.ShouldBeNull();
    }
}

public record SendingFailureLoggingMessage;

internal class CapturingLoggerProvider : ILoggerProvider
{
    private readonly List<Record> _records = new();

    public IReadOnlyList<Record> Records
    {
        get
        {
            lock (_records) return _records.ToArray();
        }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    public record Record(LogLevel Level, int EventId, string Message, Exception? Exception);

    private class CapturingLogger(CapturingLoggerProvider parent) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (parent._records) parent._records.Add(new Record(logLevel, eventId.Id, formatter(state, exception), exception));
        }
    }
}
