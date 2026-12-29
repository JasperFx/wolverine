using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Nats.Internal;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.Nats.Tests;

/// <summary>
/// GH-6890, the NATS part of #5202 / GH-6884. ConnectAsync runs again on every retry of a failed start and at the
/// start of every broker resource operation (GH-4860), and it built the reply subject from the node identity on every
/// run. When AssignedNodeNumber changed between runs, as it can between resource setup and start up, the second run
/// built a second reply endpoint on a new subject, and the first one was still marked as a reply listener. The host
/// is built but never started, and the reply step is the broker-free part of ConnectAsync, so nothing connects to NATS
/// </summary>
public class reply_subject_survives_a_second_connect_6890
{
    private static IHost buildHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Identity6890";
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.UseNats(NatsTestHelpers.ResolveUrl());
        });

        return builder.Build();
    }

    // The setter is internal to Wolverine. A Balanced node gets its number by election against its own message store;
    // this pins that outcome without a database
    private static void setAssignedNodeNumber(IWolverineRuntime runtime, int number)
    {
        typeof(DurabilitySettings).GetProperty(nameof(DurabilitySettings.AssignedNodeNumber))!
            .GetSetMethod(true)!.Invoke(runtime.Options.Durability, [number]);
    }

    [Fact]
    public void the_reply_subject_from_the_first_run_is_kept_when_the_node_number_changes()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<NatsTransport>();

        setAssignedNodeNumber(runtime, 101);
        transport.BuildSystemReplyEndpoint(runtime);
        transport.ResponseSubject.ShouldBe("wolverine.response.Identity6890.101");
        var replies = transport.ReplyEndpoint().ShouldBeOfType<NatsEndpoint>();

        // The node number changes before the second run, as it can between resource setup and start up
        setAssignedNodeNumber(runtime, 202);
        transport.BuildSystemReplyEndpoint(runtime);

        transport.ResponseSubject.ShouldBe("wolverine.response.Identity6890.101");
        transport.ReplyEndpoint().ShouldBeSameAs(replies);
        transport.Endpoints().OfType<NatsEndpoint>().Single(x => x.IsUsedForReplies).ShouldBeSameAs(replies);
        transport.Endpoints().OfType<NatsEndpoint>().ShouldNotContain(x => x.Subject.EndsWith(".202"));
        replies.IsListener.ShouldBeTrue();
    }

    [Fact]
    public void the_first_run_uses_the_node_number_assigned_by_then()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<NatsTransport>();

        setAssignedNodeNumber(runtime, 320);
        transport.BuildSystemReplyEndpoint(runtime);

        transport.ResponseSubject.ShouldBe("wolverine.response.Identity6890.320");
        transport.ReplyEndpoint().ShouldBeOfType<NatsEndpoint>().Subject.ShouldBe(transport.ResponseSubject);
    }
}
