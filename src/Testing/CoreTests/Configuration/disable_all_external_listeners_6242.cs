using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
/// GH-6242. <see cref="WolverineOptions.DisableAllExternalListeners" /> was only read when the host started its
/// listeners. Every listener started later, as an agent of the cluster (exclusive, leader-pinned, dynamic, sticky
/// database queue), went through <c>IEndpointCollection.StartListenerAsync</c>, which started it anyway.
/// </summary>
public class disable_all_external_listeners_6242
{
    [Fact]
    public async Task starting_an_external_listener_later_is_refused()
    {
        var port = PortFinder.GetAvailablePort();

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.DisableAllExternalListeners = true;
            opts.ListenAtPort(port).ListenWithStrictOrdering();
        });

        var runtime = host.GetRuntime();
        var endpoint = runtime.Options.Transports.AllEndpoints().OfType<TcpEndpoint>().Single(x => x.Port == port);

        var e = await Should.ThrowAsync<InvalidOperationException>(() =>
            runtime.Endpoints.StartListenerAsync(endpoint, TestContext.Current.CancellationToken));
        e.Message.ShouldContain(nameof(WolverineOptions.DisableAllExternalListeners));

        runtime.Endpoints.ActiveListeners().ShouldNotContain(x => x.Uri == endpoint.Uri);
    }

    [Fact]
    public async Task an_exclusive_listener_agent_does_not_start_its_listener()
    {
        var port = PortFinder.GetAvailablePort();

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.DisableAllExternalListeners = true;
            opts.ListenAtPort(port).ListenWithStrictOrdering();
        });

        var runtime = host.GetRuntime();
        var family = new ExclusiveListenerFamily(runtime);
        var uri = (await family.AllKnownAgentsAsync()).Single();
        var agent = await family.BuildAgentAsync(uri, runtime);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            agent.StartAsync(TestContext.Current.CancellationToken));

        runtime.Endpoints.ActiveListeners().ShouldNotContain(x => x.Endpoint.Uri.Port == port);
    }
}
