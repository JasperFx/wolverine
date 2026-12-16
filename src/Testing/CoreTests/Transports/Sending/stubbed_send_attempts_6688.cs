using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
/// GH-6688. Every attempt to send to a stubbed external endpoint is recorded, so a test can count the retries a sending
/// failure rule made instead of inferring them from the time that passed
/// </summary>
public class stubbed_send_attempts_6688
{
    private static readonly Uri Destination = TcpEndpoint.ToUri(2604);
    private static readonly Uri Other = TcpEndpoint.ToUri(2605);

    private static Task<IHost> hostAsync(Action<WolverineOptions> configure)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                configure(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<IReadOnlyList<StubbedSendAttempt>> attemptsAsync(IHost host, Uri destination, int atLeast)
    {
        var stopwatch = Stopwatch.StartNew();
        var attempts = host.SendAttempts(destination);
        while (attempts.Count < atLeast && stopwatch.Elapsed < 10.Seconds())
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
            attempts = host.SendAttempts(destination);
        }

        return attempts;
    }

    [Fact]
    public async Task an_accepted_send_is_recorded()
    {
        using var host = await hostAsync(opts =>
        {
            opts.PublishAllMessages().ToPort(2604);
            opts.StubAllExternalTransports();
        });

        var message = new StubbedAttemptMessage(Guid.NewGuid());
        await host.MessageBus().PublishAsync(message);

        var attempt = (await attemptsAsync(host, Destination, 1)).ShouldHaveSingleItem();
        attempt.Destination.ShouldBe(Destination);
        attempt.Outcome.ShouldBe(StubbedSendOutcome.Accepted);
        attempt.Exception.ShouldBeNull();
        attempt.MessageTypeName.ShouldBe(typeof(StubbedAttemptMessage).ToMessageTypeName());
        attempt.EnvelopeId.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task every_retry_of_a_sending_failure_rule_is_an_attempt()
    {
        var gaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var host = await hostAsync(opts =>
        {
            opts.PublishAllMessages().ToPort(2604)
                .ConfigureSending(sending => sending.OnException<SimulatedSendFailureException>()
                    .RetryWithCooldown(20.Milliseconds(), 20.Milliseconds(), 20.Milliseconds())
                    .Then.CustomAction(async (_, lifecycle, _) =>
                    {
                        await lifecycle.CompleteAsync();
                        gaveUp.TrySetResult();
                    }, "Give up"));

            opts.StubAllExternalTransports(x => x.FailSendsTo(Destination));
        });

        await host.MessageBus().PublishAsync(new StubbedAttemptMessage(Guid.NewGuid()));
        await gaveUp.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var attempts = host.SendAttempts(Destination);
        attempts.Count.ShouldBe(4);
        attempts.ShouldAllBe(x => x.Outcome == StubbedSendOutcome.Failed && x.Exception is SimulatedSendFailureException);

        // One envelope, tried four times, in order
        attempts.Select(x => x.EnvelopeId).Distinct().ShouldHaveSingleItem();
        attempts.Select(x => x.Sequence).ShouldBeInOrder();
    }

    [Fact]
    public async Task filtered_by_destination_with_or_without_a_trailing_slash()
    {
        using var host = await hostAsync(opts =>
        {
            opts.PublishMessage<StubbedAttemptMessage>().ToPort(2604);
            opts.PublishMessage<OtherStubbedAttemptMessage>().ToPort(2605);
            opts.StubAllExternalTransports();
        });

        await host.MessageBus().PublishAsync(new StubbedAttemptMessage(Guid.NewGuid()));
        await host.MessageBus().PublishAsync(new OtherStubbedAttemptMessage());

        (await attemptsAsync(host, Destination, 1)).ShouldHaveSingleItem();
        (await attemptsAsync(host, Other, 1)).ShouldHaveSingleItem();
        host.SendAttempts(new Uri(Destination.ToString().TrimEnd('/') + "/")).ShouldHaveSingleItem();
        host.SendAttempts().Count.ShouldBe(2);

        host.ClearSendAttempts();
        host.SendAttempts().ShouldBeEmpty();
    }

    [Fact]
    public void failed_and_hung_sends_are_recorded_too()
    {
        var sends = new StubbedSends();
        var failure = new TimeoutException("the broker is gone");
        sends.Fail(Destination, failure);
        sends.Hang(Other);

        _ = sends.SendAsync(Destination, new Envelope(new StubbedAttemptMessage(Guid.NewGuid())));
        _ = sends.SendAsync(Other, new Envelope(new StubbedAttemptMessage(Guid.NewGuid())));
        sends.RestoreAll();

        var attempts = sends.Attempts();
        attempts[0].Outcome.ShouldBe(StubbedSendOutcome.Failed);
        attempts[0].Exception.ShouldBeSameAs(failure);
        attempts[1].Outcome.ShouldBe(StubbedSendOutcome.Hung);
        sends.LastSequence.ShouldBe(2);
    }

    [Fact]
    public void only_the_most_recent_attempts_are_kept()
    {
        var sends = new StubbedSends();
        for (var i = 0; i < StubbedSends.MaximumRecordedAttempts + 5; i++)
        {
            _ = sends.SendAsync(Destination);
        }

        var attempts = sends.Attempts();
        attempts.Count.ShouldBe(StubbedSends.MaximumRecordedAttempts);
        attempts[0].Sequence.ShouldBe(6);
    }

    [Fact]
    public async Task send_attempts_need_stubbed_transports()
    {
        using var host = await hostAsync(opts => opts.PublishAllMessages().ToPort(2604));

        Should.Throw<InvalidOperationException>(() => host.SendAttempts())
            .Message.ShouldContain("StubAllExternalTransports()");
    }

    // GH-6688. Raw message reading is a transport's to support; the TCP transport speaks only Wolverine's own envelopes
    [Fact]
    public async Task an_endpoint_whose_transport_cannot_read_raw_messages_says_so()
    {
        using var host = await hostAsync(opts =>
        {
            opts.ListenAtPort(2606);
            opts.StubAllExternalTransports();
        });

        var endpoint = host.GetRuntime().Endpoints.EndpointFor(TcpEndpoint.ToUri(2606))!;
        endpoint.SupportsRawMessageReading.ShouldBeFalse();

        var ex = await Should.ThrowAsync<NotSupportedException>(() => endpoint.ReadRawMessageAsync("{}"));
        ex.Message.ShouldContain("cannot read a raw payload as its listener would");
        ex.Message.ShouldContain("Kafka");
    }

    [Fact]
    public async Task an_endpoint_that_is_not_compiled_cannot_read_raw_messages()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => new TcpEndpoint(2607).ReadRawMessageAsync("{}"));
        ex.Message.ShouldContain("is not compiled yet");
    }
}

public record StubbedAttemptMessage(Guid Id);

public record OtherStubbedAttemptMessage;
