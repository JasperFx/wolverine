using System.Diagnostics;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
/// GH-6708. A PauseSending sending failure rule paused the agent to a stubbed endpoint for its whole pause, and nothing
/// a test could call resumed it: RestoreSends only made the stub accept again. RestoreSends now resumes the agent too,
/// and ResumeSendingAsync resumes a paused agent and waits for it
/// </summary>
public class restoring_paused_sends_6708
{
    private static readonly Uri Destination = TcpEndpoint.ToUri(2614);

    private static Task<IHost> hostAsync(bool stubbed = true)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishAllMessages().ToPort(2614);

                opts.SendingFailure.OnException<SimulatedSendFailureException>().PauseSending(30.Seconds());

                if (stubbed) opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static ISendingAgent agentOf(IHost host) => host.GetRuntime().Endpoints.GetOrBuildSendingAgent(Destination);

    private static async Task pausedBySimulatedFailuresAsync(IHost host)
    {
        host.SimulateSendFailures(Destination);
        await host.MessageBus().PublishAsync(new PausedSendMessage());

        var stopwatch = Stopwatch.StartNew();
        while (!agentOf(host).Latched && stopwatch.Elapsed < 10.Seconds())
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        agentOf(host).Latched.ShouldBeTrue();
    }

    [Fact]
    public async Task restore_sends_resumes_the_agent_a_PauseSending_rule_paused()
    {
        using var host = await hostAsync();
        await pausedBySimulatedFailuresAsync(host);

        host.RestoreSends(Destination);

        // At once, not after the rule's 30 seconds
        agentOf(host).Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task restore_all_sends_resumes_it_too()
    {
        using var host = await hostAsync();
        await pausedBySimulatedFailuresAsync(host);

        host.RestoreAllSends();

        agentOf(host).Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task resume_sending_resumes_the_agent_and_leaves_the_failures_simulated()
    {
        using var host = await hostAsync();
        await pausedBySimulatedFailuresAsync(host);

        await host.ResumeSendingAsync(Destination);
        agentOf(host).Latched.ShouldBeFalse();

        // Still failing, so the next send pauses it again
        await pausedBySimulatedFailuresAsync(host);

        host.RestoreSends(Destination);
        agentOf(host).Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task resume_sending_only_resumes_the_destination_named()
    {
        using var host = await hostAsync();
        await pausedBySimulatedFailuresAsync(host);

        await host.ResumeSendingAsync(TcpEndpoint.ToUri(2615));
        agentOf(host).Latched.ShouldBeTrue();

        await host.ResumeSendingAsync();
        agentOf(host).Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task resume_sending_does_nothing_on_a_host_that_is_not_stubbed()
    {
        using var host = await hostAsync(stubbed: false);

        await host.ResumeSendingAsync();
    }

    [Fact]
    public async Task a_new_pause_calls_off_the_one_before_it()
    {
        using var host = await hostAsync();
        var agent = (SendingAgent)agentOf(host);

        await agent.PauseAsync(300.Milliseconds());
        await agent.PauseAsync(30.Seconds());

        // The first pause's timer would have resumed the agent by now
        (await SpecAssert.ContinuallyAsync(() => agent.Latched, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("agent.Latched stays true for 1.Seconds()");

        await agent.ResumeSendingAsync();
        agent.Latched.ShouldBeFalse();
    }
}

public record PausedSendMessage;
