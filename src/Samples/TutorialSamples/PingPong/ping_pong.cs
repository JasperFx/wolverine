using JasperFx.Core;
using Messages;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TutorialSamples;
using Wolverine;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;

namespace PingPong.Tests;

public class ping_pong
{
    [Fact]
    public async Task a_ping_comes_back_as_a_pong()
    {
        // The same Wolverine configuration as PongerProgram and PingerProgram, in one process
        var pongerBuilder = Host.CreateApplicationBuilder(["--environment=Development"]);
        pongerBuilder.UseWolverine(opts =>
        {
            opts.OnlyDiscover("Ponger");
            opts.ListenAtPort(5581);
        });

        var pingerBuilder = Host.CreateApplicationBuilder(["--environment=Development"]);
        pingerBuilder.UseWolverine(opts =>
        {
            opts.OnlyDiscover("Pinger");
            opts.ListenAtPort(5580);
            opts.PublishMessage<Ping>().ToPort(5581);
        });

        using var ponger = pongerBuilder.Build();
        await ponger.StartAsync(TestContext.Current.CancellationToken);

        using var pinger = pingerBuilder.Build();
        await pinger.StartAsync(TestContext.Current.CancellationToken);

        var session = await pinger.TrackActivity()
            .AlsoTrack(ponger)
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .PublishMessageAndWaitAsync(new Ping(3));

        // The Ponger got the Ping...
        session.Received.SingleEnvelope<Ping>().Destination!.Port.ShouldBe(5581);

        // ...and Respond.ToSender() got the Pong back to the Pinger, which has no route for it
        var pong = session.Received.SingleEnvelope<Pong>();
        pong.Destination!.Port.ShouldBe(5580);
        ((Pong)pong.Message!).Number.ShouldBe(3);

        await pinger.StopAsync(TestContext.Current.CancellationToken);
        await ponger.StopAsync(TestContext.Current.CancellationToken);
    }
}
