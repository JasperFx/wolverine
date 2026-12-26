using JasperFx.Core;
using Wolverine.ComplianceTests;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Xunit;
using Wolverine.Util;

namespace CoreTests.Transports;

public class envelope_username_tracking
{
    [Fact]
    public async Task username_is_propagated_through_tcp_transport()
    {
        // A free port, not a fixed one: CoreTests runs on several worker processes at once
        var port = PortFinder.GetAvailablePort();

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.DisableConventionalDiscovery();
            opts.IncludeType(typeof(UserNameTrackingHandler));
            // EnableRelayOfUserName is on by default from 7.0 (GH-5520), so this proves the default end to end

            opts.Publish(x =>
            {
                x.Message<UserNameTrackingMessage>();
                x.ToPort(port);
            });

            opts.ListenAtPort(port);
        });

        UserNameTrackingHandler.ReceivedUserName = null;

        var session = await host
            .TrackActivity()
            .IncludeExternalTransports()
            .ExecuteAndWaitAsync(c =>
            {
                // Set UserName on the message context — this gets relayed to outgoing envelopes
                c.UserName = "testuser@example.com";

                return c.EndpointFor($"tcp://localhost:{port}".ToUri())
                    .SendAsync(new UserNameTrackingMessage("hello"));
            });

        session.FindSingleTrackedMessageOfType<UserNameTrackingMessage>(MessageEventType.MessageSucceeded)
            .ShouldNotBeNull();

        UserNameTrackingHandler.ReceivedUserName.ShouldBe("testuser@example.com");
    }

    [Fact]
    public async Task username_is_not_propagated_when_relay_disabled()
    {
        var port = PortFinder.GetAvailablePort();

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.DisableConventionalDiscovery();
            opts.IncludeType(typeof(UserNameTrackingHandler));
            // EnableRelayOfUserName defaults to true from 7.0 (GH-5520)
            opts.EnableRelayOfUserName = false;

            opts.Publish(x =>
            {
                x.Message<UserNameTrackingMessage>();
                x.ToPort(port);
            });

            opts.ListenAtPort(port);
        });

        UserNameTrackingHandler.ReceivedUserName = null;

        var session = await host
            .TrackActivity()
            .IncludeExternalTransports()
            .ExecuteAndWaitAsync(c =>
            {
                c.UserName = "should-not-arrive@example.com";

                return c.EndpointFor($"tcp://localhost:{port}".ToUri())
                    .SendAsync(new UserNameTrackingMessage("hello"));
            });

        session.FindSingleTrackedMessageOfType<UserNameTrackingMessage>(MessageEventType.MessageSucceeded)
            .ShouldNotBeNull();

        UserNameTrackingHandler.ReceivedUserName.ShouldBeNull();
    }
}

public record UserNameTrackingMessage(string Value);

public class UserNameTrackingHandler
{
    public static string? ReceivedUserName;

    public void Handle(UserNameTrackingMessage message, Envelope envelope)
    {
        ReceivedUserName = envelope.UserName;
    }
}
