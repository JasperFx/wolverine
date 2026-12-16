using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Acceptance.Scaffold6685;

/// <summary>
/// GH-6685. What <c>scaffold --pending-specs</c> reads off the host, built and never started, for the delivery failure
/// specifications and the raw-JSON contract tests: the endpoints a published message goes to that have sending failure
/// rules, and the listeners that read raw JSON as one type
/// </summary>
public class scaffold_sending_failure_routes_6685
{
    private const int CourierPort = 2685;
    private const int KitchenPort = 2686;
    private const int LedgerPort = 2687;

    private static IHost unstarted(Action<WolverineOptions> configure)
        => Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            configure(opts);
        }).Build();

    [Fact]
    public void an_endpoints_own_configure_sending_rules_are_read_without_starting_the_host()
    {
        using var host = unstarted(opts =>
        {
            opts.PublishMessage<ParcelShipped6685>().ToPort(CourierPort).Named("courier")
                .ConfigureSending(sending => sending.OnException<TimeoutException>()
                    .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds()));
        });

        var routes = ScaffoldCommand.SendingFailureRoutesOf(host.GetRuntime(), [typeof(ParcelShipped6685)]);

        var route = routes.ShouldHaveSingleItem();
        route.MessageType.ShouldBe(typeof(ParcelShipped6685).FullName);
        route.Destination.ShouldBe(TcpEndpoint.ToUri(CourierPort));
        route.EndpointName.ShouldBe("courier");
        route.OwnRules.ShouldBeTrue();

        var rule = route.Rules.ShouldHaveSingleItem();
        rule.ShouldStartWith("Exception is System.TimeoutException: send attempt 1: ");
        rule.ShouldContain("send attempt 2: ");
        rule.ShouldEndWith("after that: move to error queue");

        // A SimulatedSendFailureException is no TimeoutException, so no rule takes it: the circuit breaker decides
        route.SendAttempts.ShouldBeNull();
    }

    [Fact]
    public void the_send_attempts_are_the_one_on_which_the_rules_stop_retrying()
    {
        using var host = unstarted(opts =>
        {
            opts.PublishMessage<ParcelShipped6685>().ToPort(CourierPort)
                .ConfigureSending(sending => sending.OnException<Exception>()
                    .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds())
                    .Then.CustomAction((_, _, _) => ValueTask.CompletedTask, "Record the failed delivery"));
        });

        // Three retries, then the custom action on the fourth failed send
        ScaffoldCommand.SendingFailureRoutesOf(host.GetRuntime(), [typeof(ParcelShipped6685)]).ShouldHaveSingleItem()
            .SendAttempts.ShouldBe(4);
    }

    [Fact]
    public void the_global_sending_failure_rules_apply_to_every_external_endpoint_a_message_goes_to()
    {
        using var host = unstarted(opts =>
        {
            opts.SendingFailure.OnException<TimeoutException>().Discard();
            opts.PublishMessage<ParcelShipped6685>().ToPort(LedgerPort);
        });

        var route = ScaffoldCommand.SendingFailureRoutesOf(host.GetRuntime(), [typeof(ParcelShipped6685)]).ShouldHaveSingleItem();

        route.OwnRules.ShouldBeFalse();
        route.Rules.ShouldHaveSingleItem().ShouldBe("Globally, Exception is System.TimeoutException: send attempt 1: Discard the message; after that: move to error queue");
        route.SendAttempts.ShouldBeNull();
    }

    [Fact]
    public void an_endpoint_with_no_sending_failure_rules_is_not_a_route()
    {
        using var host = unstarted(opts => opts.PublishMessage<ParcelShipped6685>().ToPort(LedgerPort));

        ScaffoldCommand.SendingFailureRoutesOf(host.GetRuntime(), [typeof(ParcelShipped6685)]).ShouldBeEmpty();
    }

    [Fact]
    public void a_message_the_model_does_not_publish_there_is_not_a_route()
    {
        using var host = unstarted(opts =>
        {
            opts.PublishMessage<ParcelShipped6685>().ToPort(CourierPort)
                .ConfigureSending(sending => sending.OnException<TimeoutException>().Discard());
        });

        ScaffoldCommand.SendingFailureRoutesOf(host.GetRuntime(), [typeof(StockReported6685)]).ShouldBeEmpty();
    }

    [Fact]
    public void a_listener_that_reads_every_message_as_one_type_is_a_raw_json_listener()
    {
        using var host = unstarted(opts =>
        {
            ((ListenerConfiguration)opts.ListenAtPort(KitchenPort))
                .DefaultIncomingMessage<StockReported6685>()
                .ExternalSystem("Kitchen");

            // an ordinary listener reads Wolverine envelopes, so it is none
            opts.ListenAtPort(LedgerPort);
        });

        var listener = ScaffoldCommand.RawJsonListenersOf(host.GetRuntime().Options).ShouldHaveSingleItem();
        listener.MessageType.ShouldBe(typeof(StockReported6685).FullName);
        listener.Uri.ShouldBe(TcpEndpoint.ToUri(KitchenPort));
        listener.ExternalSystem.ShouldBe("Kitchen");

        // The TCP transport cannot read a raw payload as its listener would (GH-6688)
        listener.SupportsRawMessageReading.ShouldBeFalse();
    }
}

public record ParcelShipped6685(Guid ParcelId);

public record StockReported6685(Guid RecipeId, int Portions);
