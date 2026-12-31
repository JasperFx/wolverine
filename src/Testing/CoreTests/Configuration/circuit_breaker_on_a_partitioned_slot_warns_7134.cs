using Shouldly;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
/// GH-7134. The messages of a global partition slot run in the pipeline of its companion local queue, so a circuit breaker
/// configured on the slot never counts a failure. Nothing said so; now a startup warning names the queue where it works.
/// </summary>
public class circuit_breaker_on_a_partitioned_slot_warns_7134
{
    private static StubEndpoint slot(bool circuitBreaker, Uri? companion)
    {
        return new StubEndpoint("orders-slot-1", new StubTransport())
        {
            IsListener = true,
            GlobalPartitionLocalQueueUri = companion,
            CircuitBreakerOptions = circuitBreaker ? new CircuitBreakerOptions() : null
        };
    }

    [Fact]
    public void warns_and_names_the_companion_queue()
    {
        var problem = ListenerConfigurationValidator
            .Validate(slot(true, new Uri("local://global-orders1")))
            .ShouldHaveSingleItem();

        problem.Severity.ShouldBe(ListenerConfigurationSeverity.Warning);
        problem.Message.ShouldContain("orders-slot-1");
        problem.Message.ShouldContain("CircuitBreaker()");
        problem.Message.ShouldContain("opts.LocalQueue(\"global-orders1\").CircuitBreaker(...)");
    }

    [Fact]
    public void no_warning_without_a_circuit_breaker()
    {
        ListenerConfigurationValidator.Validate(slot(false, new Uri("local://global-orders1"))).ShouldBeEmpty();
    }

    [Fact]
    public void no_warning_on_a_native_ack_slot_which_handles_its_own_messages()
    {
        // A native-ack topology has no companion queue, and the slot's own pipeline counts the failures
        ListenerConfigurationValidator.Validate(slot(true, null)).ShouldBeEmpty();
    }
}
