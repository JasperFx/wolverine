#pragma warning disable IDE0058
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Protobuf.Tests.Messages;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace Wolverine.Protobuf.Tests;

public class end_to_end : IAsyncLifetime
{
    private IHost _publishingHost = null!;
    private IHost _receivingHost = null!;

    [Fact]
    public async Task end_to_end_message_send_using_protobuf()
    {
        // Arrange
        var messageNameContent = "Message test";

        // Act
        var actual = await _publishingHost
            .TrackActivity()
            .AlsoTrack(_receivingHost)
            .SendMessageAndWaitAsync(new TestProtobufMessage { Name = messageNameContent });

        // Assert
        actual.Received.SingleMessage<TestProtobufMessage>()
            .ShouldNotBeNull()
            .ShouldBeOfType<TestProtobufMessage>()
            .Name.ShouldBe(messageNameContent);
    }

    // GH-7031. Protobuf leaves out a field that has its default value, so this message is zero bytes long
    [Fact]
    public async Task a_message_with_only_default_values_is_received()
    {
        var tracked = await _publishingHost
            .TrackActivity()
            .AlsoTrack(_receivingHost)
            .SendMessageAndWaitAsync(new TestProtobufMessage());

        tracked.Executed.SingleMessage<TestProtobufMessage>().Name.ShouldBeEmpty();
    }

    #region Test setup

    public async ValueTask InitializeAsync()
    {
        var receivingTcpPort = PortFinder.GetAvailablePort();

        _publishingHost = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseProtobufSerialization();
            opts.PublishMessage<TestProtobufMessage>().ToPort(receivingTcpPort);
            opts.ApplicationAssembly = typeof(TestProtobufMessage).Assembly;

        }).StartAsync();

        _receivingHost = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseProtobufSerialization();
            opts.ListenAtPort(receivingTcpPort);
            opts.ApplicationAssembly = typeof(TestProtobufMessage).Assembly;
        }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _receivingHost.StopAsync();
        await _publishingHost.StopAsync();
        _receivingHost.Dispose();
        _publishingHost.Dispose();
    }

    #endregion
}
