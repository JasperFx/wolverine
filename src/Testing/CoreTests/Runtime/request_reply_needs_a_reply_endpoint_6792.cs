using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime.Routing;
using Wolverine.Transports.Tcp;
using Xunit;
using Wolverine.Util;

namespace CoreTests.Runtime;

public record NoReplyEndpointRequest(Guid Id);

public record NoReplyEndpointResponse(Guid Id);

/// <summary>
/// GH-6792. A sender with no reply endpoint stamps no reply-uri, and the receiver only answers an envelope that carries
/// one. InvokeAsync&lt;T&gt;() used to send the request anyway, set off the remote handler, and wait out the whole
/// timeout
/// </summary>
public class request_reply_needs_a_reply_endpoint_6792
{
    [Fact]
    public async Task request_reply_over_a_transport_with_no_reply_endpoint_is_refused_up_front()
    {
        // The TCP transport has no listener here, so it has no reply endpoint either. A free port, so nothing another
        // CoreTests worker process listens on answers
        var port = PortFinder.GetAvailablePort();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<NoReplyEndpointRequest>().ToPort(port);
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.MessageBus().InvokeAsync<NoReplyEndpointResponse>(new NoReplyEndpointRequest(Guid.NewGuid()),
                TestContext.Current.CancellationToken, 30.Seconds()).WaitAsync(10.Seconds()));

        ex.Message.ShouldContain("needs a reply endpoint");
        ex.Message.ShouldContain($"tcp://localhost:{port}");
        ex.Message.ShouldContain("UseForReplies()");
    }

    [Fact]
    public async Task an_acknowledgement_request_is_refused_up_front_too()
    {
        var port = PortFinder.GetAvailablePort();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<NoReplyEndpointRequest>().ToPort(port);
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.MessageBus().InvokeAsync(new NoReplyEndpointRequest(Guid.NewGuid()),
                TestContext.Current.CancellationToken, 30.Seconds()).WaitAsync(10.Seconds()));

        ex.Message.ShouldContain("needs a reply endpoint");
    }
}

/// <summary>
/// GH-6799. Without a reply endpoint of its own, a transport answers through one of the application's listeners, which
/// every node of a Balanced application consumes
/// </summary>
public class shared_reply_endpoint_warning_6799
{
    private static readonly Uri theReplyUri = new("tcp://localhost:2397");

    private static Endpoint listener(Action<Endpoint>? configure = null)
    {
        var endpoint = new TcpEndpoint(2397) { IsListener = true };
        configure?.Invoke(endpoint);
        return endpoint;
    }

    [Fact]
    public void an_application_listener_is_shared_in_balanced_mode()
    {
        MessageRoute.IsSharedReplyEndpoint(DurabilityMode.Balanced, listener(), theReplyUri).ShouldBeTrue();
    }

    [Theory]
    [InlineData(DurabilityMode.Solo)]
    [InlineData(DurabilityMode.MediatorOnly)]
    public void only_balanced_mode_has_other_nodes_to_share_it_with(DurabilityMode mode)
    {
        MessageRoute.IsSharedReplyEndpoint(mode, listener(), theReplyUri).ShouldBeFalse();
    }

    [Fact]
    public void a_listener_marked_for_replies_is_not_shared()
    {
        MessageRoute.IsSharedReplyEndpoint(DurabilityMode.Balanced, listener(x => x.IsUsedForReplies = true),
            theReplyUri).ShouldBeFalse();
    }

    [Fact]
    public void a_system_reply_endpoint_is_not_shared()
    {
        MessageRoute.IsSharedReplyEndpoint(DurabilityMode.Balanced, listener(x => x.Role = EndpointRole.System),
            theReplyUri).ShouldBeFalse();
    }

    [Fact]
    public void no_reply_endpoint_is_not_shared()
    {
        MessageRoute.IsSharedReplyEndpoint(DurabilityMode.Balanced, null, null).ShouldBeFalse();
    }
}
