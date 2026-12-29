using Bobcat;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
/// GH-6564. A stubbed external endpoint accepts every send by default, so no in-process test could show what happens
/// when the broker is down. A test can now make the sends to a stubbed endpoint fail or hang, from the configuration or
/// at runtime, and restore them again
/// </summary>
public class stubbed_send_failures_6564
{
    private static readonly Uri Destination = TcpEndpoint.ToUri(2604);
    private static readonly Uri Other = TcpEndpoint.ToUri(2605);

    private static Task<IHost> hostAsync(Action<WolverineOptions> configure)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishAllMessages().ToPort(2604);
                configure(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static ISender senderTo(IHost host, Uri destination)
    {
        var agent = host.GetRuntime().Endpoints.GetOrBuildSendingAgent(destination);
        return agent switch
        {
            SendingAgent a => a.Sender,
            InlineSendingAgent a => a.Sender,
            _ => throw new InvalidOperationException($"Unexpected sending agent {agent}")
        };
    }

    private static async Task<bool> acceptedAsync(IHost host, Uri destination)
    {
        var envelope = new Envelope(new StubbedSendMessage()) { Destination = destination };
        var result = await senderTo(host, destination).SendToBrokerAsync([envelope]);
        return result.WasAccepted(envelope);
    }

    [Fact]
    public async Task a_stubbed_send_is_accepted_by_default()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports());

        (await acceptedAsync(host, Destination)).ShouldBeTrue();
    }

    [Fact]
    public async Task configured_to_fail_from_the_start()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports(x => x.FailSendsTo(Destination)));

        (await acceptedAsync(host, Destination)).ShouldBeFalse();

        // Only that destination
        (await acceptedAsync(host, Other)).ShouldBeTrue();
    }

    [Fact]
    public async Task fails_with_the_simulated_exception_by_default()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports());
        host.SimulateSendFailures(Destination);

        var ex = await Should.ThrowAsync<SimulatedSendFailureException>(async () =>
            await senderTo(host, Destination).SendAsync(new Envelope(new StubbedSendMessage())));

        ex.Destination.ShouldBe(Destination);
    }

    [Fact]
    public async Task fails_with_the_exception_given()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports());
        host.SimulateSendFailures(Destination, new TimeoutException("the broker is gone"));

        await Should.ThrowAsync<TimeoutException>(async () =>
            await senderTo(host, Destination).SendAsync(new Envelope(new StubbedSendMessage())));
    }

    [Fact]
    public async Task switched_on_and_off_at_runtime()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports());

        (await acceptedAsync(host, Destination)).ShouldBeTrue();

        host.SimulateSendFailures(Destination);
        (await acceptedAsync(host, Destination)).ShouldBeFalse();

        host.RestoreSends(Destination);
        (await acceptedAsync(host, Destination)).ShouldBeTrue();

        host.SimulateSendFailures(Destination);
        host.SimulateSendFailures(Other);
        host.RestoreAllSends();
        (await acceptedAsync(host, Destination)).ShouldBeTrue();
        (await acceptedAsync(host, Other)).ShouldBeTrue();
    }

    [Fact]
    public async Task works_with_disable_all_external_transports_too()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishAllMessages().ToPort(2604);
                opts.Services.DisableAllExternalWolverineTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        host.SimulateSendFailures(Destination);
        (await acceptedAsync(host, Destination)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_hung_send_waits_until_the_sends_are_restored_and_is_then_accepted()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports(x => x.HangSendsTo(Destination)));

        var envelope = new Envelope(new StubbedSendMessage()) { Destination = Destination };
        var send = senderTo(host, Destination).SendToBrokerAsync([envelope]);

        (await SpecAssert.ContinuallyAsync(() => !send.IsCompleted, 100.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("send.IsCompleted stays false for 100.Milliseconds()");

        host.RestoreSends(Destination);

        var result = await send.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        result.WasAccepted(envelope).ShouldBeTrue();
    }

    [Fact]
    public async Task refuses_a_host_whose_transports_are_not_stubbed()
    {
        using var host = await hostAsync(_ => { });

        Should.Throw<InvalidOperationException>(() => host.SimulateSendFailures(Destination))
            .Message.ShouldContain("StubAllExternalTransports()");
    }

    // GH-6562. The bounded grouped send gives up on a send that hangs, and counts none of its envelopes as accepted
    [Fact]
    public async Task a_bounded_send_gives_up_on_a_hung_send()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports(x => x.HangSendsTo(Destination)));

        var envelope = new Envelope(new StubbedSendMessage()) { Destination = Destination };

        var watch = Stopwatch.StartNew();
        var result = await senderTo(host, Destination)
            .SendToBrokerAsync([envelope], 200.Milliseconds(), TimeProvider.System);
        watch.Stop();

        result.WasAccepted(envelope).ShouldBeFalse();
        result.Exception.ShouldBeOfType<TimeoutException>().Message.ShouldContain("InlineSendTimeout");
        watch.Elapsed.ShouldBeLessThan(5.Seconds());

        host.RestoreAllSends();
    }

    [Fact]
    public async Task a_bounded_send_that_answers_in_time_is_accepted()
    {
        using var host = await hostAsync(opts => opts.StubAllExternalTransports());

        var envelope = new Envelope(new StubbedSendMessage()) { Destination = Destination };
        var result = await senderTo(host, Destination)
            .SendToBrokerAsync([envelope], 5.Seconds(), TimeProvider.System);

        result.WasAccepted(envelope).ShouldBeTrue();
    }
}

public record StubbedSendMessage;
