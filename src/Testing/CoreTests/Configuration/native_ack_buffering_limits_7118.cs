using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
/// GH-7118. ProcessInParallelWithNativeAcks(BufferingLimits), and the warning where the broker's own limit makes the
/// numbers useless
/// </summary>
public class native_ack_buffering_limits_7118
{
    private static readonly BufferingLimits theLimits = new(5000, 2500);

    private static Endpoint compiled(bool brokerHasLimit, Action<ListenerConfiguration> configure)
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery()).Build();

        var endpoint = new LimitedStubEndpoint("limits-7118", brokerHasLimit) { IsListener = true };
        configure(new ListenerConfiguration(endpoint));
        endpoint.Compile(host.Services.GetRequiredService<IWolverineRuntime>());
        return endpoint;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void sets_the_mode_and_the_limits(bool brokerHasLimit)
    {
        var endpoint = compiled(brokerHasLimit, x => x.ProcessInParallelWithNativeAcks(theLimits));

        endpoint.Mode.ShouldBe(EndpointMode.NativeAck);
        endpoint.BufferingLimits.ShouldBe(theLimits);
        endpoint.BufferingLimitsAreExplicit.ShouldBeTrue();
        endpoint.ShouldEnforceBackPressure().ShouldBe(!brokerHasLimit);
    }

    [Fact]
    public void warns_where_the_broker_has_its_own_limit()
    {
        var endpoint = compiled(true, x => x.ProcessInParallelWithNativeAcks(theLimits));

        var problem = ListenerConfigurationValidator.Validate(endpoint).ShouldHaveSingleItem();
        problem.Severity.ShouldBe(ListenerConfigurationSeverity.Warning);
        problem.Message.ShouldContain("limits-7118");
        problem.Message.ShouldContain("PreFetchCount");
    }

    [Fact]
    public void warns_about_limits_that_came_from_another_call()
    {
        var endpoint = compiled(true, x => x.BufferedInMemory(theLimits).ProcessInParallelWithNativeAcks());

        endpoint.Mode.ShouldBe(EndpointMode.NativeAck);
        ListenerConfigurationValidator.Validate(endpoint).ShouldHaveSingleItem()
            .Severity.ShouldBe(ListenerConfigurationSeverity.Warning);
    }

    [Fact]
    public void does_not_warn_where_the_limits_apply()
    {
        var endpoint = compiled(false, x => x.ProcessInParallelWithNativeAcks(theLimits));
        ListenerConfigurationValidator.Validate(endpoint).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void does_not_warn_about_the_default_limits(bool brokerHasLimit)
    {
        var endpoint = compiled(brokerHasLimit, x => x.ProcessInParallelWithNativeAcks());
        ListenerConfigurationValidator.Validate(endpoint).ShouldBeEmpty();
    }

    [Fact]
    public void does_not_warn_when_the_application_batches_messages()
    {
        // The limits then apply to the messages that wait in batches, on every broker
        var endpoint = compiled(true, x => x.ProcessInParallelWithNativeAcks(theLimits));
        ListenerConfigurationValidator.Validate(endpoint, batchesMessages: true).ShouldBeEmpty();
    }

    [Fact]
    public void a_local_queue_refuses_it()
    {
        var queue = new ListenerConfiguration(new LocalQueue("limits-7118"));
        Should.Throw<NotSupportedException>(() => queue.ProcessInParallelWithNativeAcks(theLimits));
    }

    private class LimitedStubEndpoint(string name, bool brokerHasLimit) : StubEndpoint(name, new StubTransport())
    {
        protected override bool supportsNativeAck => true;
        internal override bool BrokerLimitsUnsettledDeliveries => brokerHasLimit;
    }
}
