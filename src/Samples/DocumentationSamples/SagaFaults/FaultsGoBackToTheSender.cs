using SagaFaults.Inventory;
using Wolverine;

namespace SagaFaults.Specs;

// The two acts of the "A sender asks for the fault of a message it sends" specifications in the SagaFaults.Specs project
// of https://github.com/JasperFx/CritterStackSamples/tree/main/SagaFaults, where `bus` is the orders service's message bus
public class FaultsGoBackToTheSender
{
    private static readonly (Uri OrdersUri, string Unused) TheServices = (new Uri("tcp://localhost:5701"), "");

    public async Task fault_to_an_address(IMessageBus bus)
    {
        #region sample_fault_to_an_address
        // If CheckStock fails for good in inventory, send its Fault<CheckStock> to this address
        await bus.SendAsync(new CheckStock("widget"), new DeliveryOptions().FaultTo(TheServices.OrdersUri));
        #endregion
    }

    public async Task return_fault_to_sender(IMessageBus bus)
    {
        #region sample_return_fault_to_sender
        // If CheckStock fails for good in inventory, send its Fault<CheckStock> back to this service
        await bus.SendAsync(new CheckStock("widget"), new DeliveryOptions().ReturnFaultToSender());
        #endregion
    }
}
