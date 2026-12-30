using Bobcat.Supervisor;
using Shouldly;
using Xunit;

namespace BuildTests;

// GH-6938. ActorTransportTests' Azure Service Bus slot classes are opt-in in LocalGate and ActorGate, like the Azure Service Bus
// suite: left out unless --gate-with (or --gate-only) names AzureServiceBus, and bringing the emulator when named
// (build/GateOptIn.cs)
public class gate_opt_in_tests
{
    private static readonly OptInTestGroup AzureServiceBus =
        new("ActorBackend", "AzureServiceBus", "AzureServiceBus", ["asb-emulator"]);

    private static WorkerTest test(string backend) => new("uid", "name")
    {
        Traits = backend == null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["ActorBackend"] = backend }
    };

    [Fact]
    public void without_being_asked_for_the_azure_service_bus_classes_are_left_out_and_nothing_else_is()
    {
        var filter = GateOptIn.FilterFor([AzureServiceBus], null, null);

        filter(test("AzureServiceBus")).ShouldBeFalse();
        filter(test("Kafka")).ShouldBeTrue();
        filter(test(null)).ShouldBeTrue();

        GateOptIn.ServicesOf([AzureServiceBus], null, null).ShouldBeEmpty();
    }

    [Fact]
    public void gate_with_azure_service_bus_runs_them_and_brings_the_emulator()
    {
        GateOptIn.FilterFor([AzureServiceBus], ["AzureServiceBus"], null).ShouldBeNull();
        GateOptIn.ServicesOf([AzureServiceBus], ["azureservicebus"], null).ShouldBe(["asb-emulator"]);
    }

    [Fact]
    public void naming_another_suite_does_not_opt_them_in()
    {
        GateOptIn.FilterFor([AzureServiceBus], ["Kafka"], ["ActorTests"]).ShouldNotBeNull();
        GateOptIn.ServicesOf([AzureServiceBus], ["Kafka"], ["ActorTests"]).ShouldBeEmpty();
    }
}
