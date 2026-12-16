using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Spectre.Console;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Transports;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
/// GH-6680. describe listed the handler failure rules, global and per message type, but nothing about the sending
/// failure rules an endpoint gets from ConfigureSending(...), so the delivery policy could only be checked by running it
/// </summary>
public class describe_sending_failure_rules_6680
{
    private const int Port = 2680;

    private static (IAnsiConsole console, StringWriter writer) recordingConsole()
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 250;

        return (console, writer);
    }

    [Fact]
    public async Task shows_each_endpoints_own_rules_and_the_global_rules()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.StubAllExternalTransports();

                opts.SendingFailure.OnException<MessageTooLargeException>().Discard();

                opts.PublishMessage<DescribedSendingFailureMessage>().ToPort(Port)
                    .Named("published-carts")
                    .ConfigureSending(sending => sending.OnException<Exception>()
                        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds())
                        .Then.CustomAction((_, _, _) => ValueTask.CompletedTask, "Record the cart's failed publication"));
            }).StartAsync(TestContext.Current.CancellationToken);

        var (console, writer) = recordingConsole();

        new WolverineSystemPart(host.GetRuntime()).WriteSendingFailureRules(console).ShouldBeTrue();

        var rendered = writer.ToString();
        rendered.ShouldContain("Sending Failure Rules");

        rendered.ShouldContain("Global Sending Failure Rules");
        rendered.ShouldContain("Exception is Wolverine.Transports.MessageTooLargeException");
        rendered.ShouldContain("Send attempt 1: Discard");

        rendered.ShouldContain($"Sending to {TcpEndpoint.ToUri(Port)} (published-carts), then the global sending failure rules");
        rendered.ShouldContain("Exception is System.Exception");
        rendered.ShouldContain("Send attempt 3: Record the cart's failed publication");
        rendered.ShouldContain("After that: Move to error queue");

        rendered.ShouldContain("An endpoint's own rules (ConfigureSending()) are tried before the global sending failure rules");
    }

    [Fact]
    public async Task shows_an_endpoints_rules_without_any_global_rules()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.StubAllExternalTransports();

                opts.PublishMessage<DescribedSendingFailureMessage>().ToPort(Port)
                    .ConfigureSending(sending => sending.OnException<TimeoutException>().Discard());
            }).StartAsync(TestContext.Current.CancellationToken);

        var (console, writer) = recordingConsole();

        new WolverineSystemPart(host.GetRuntime()).WriteSendingFailureRules(console).ShouldBeTrue();

        var rendered = writer.ToString();
        rendered.ShouldNotContain("Global Sending Failure Rules", Case.Sensitive);
        rendered.ShouldContain($"Sending to {TcpEndpoint.ToUri(Port)}");
        rendered.ShouldNotContain("then the global sending failure rules");
        rendered.ShouldContain("Exception is System.TimeoutException");
        rendered.ShouldContain("Send attempt 1: Discard");
    }

    [Fact]
    public async Task says_so_when_there_are_no_sending_failure_rules()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.StubAllExternalTransports();
                opts.PublishMessage<DescribedSendingFailureMessage>().ToPort(Port);
            }).StartAsync(TestContext.Current.CancellationToken);

        var (console, writer) = recordingConsole();

        new WolverineSystemPart(host.GetRuntime()).WriteSendingFailureRules(console).ShouldBeFalse();

        writer.ToString().ShouldContain("No sending failure rules");
    }
}

public record DescribedSendingFailureMessage;
