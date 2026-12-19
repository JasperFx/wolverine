using SagaWorkflows.OrderApproval;
using Shouldly;
using Xunit;

namespace TutorialSamples.Sagas;

public class order_saga_without_a_host
{
    #region sample_testing_a_saga_without_a_host

    [Fact]
    public void an_approved_order_goes_on_to_payment()
    {
        // No host, no database: a saga is an object, and its methods return the messages to send
        var order = new Order
        {
            Id = Guid.NewGuid(), Item = "Cars", Quantity = 10, TotalCost = 150_000m,
            Stage = "Waiting for approval"
        };

        var messages = order.Handle(new ManagerDecision(order.Id, true, "Marge"));

        order.Stage.ShouldBe("Processing payment");
        messages.ShouldHaveSingleItem()
            .ShouldBe(new ProcessPayment(order.Id, "Cars", 10, 150_000m));
    }

    [Fact]
    public void a_rejected_order_is_closed_and_the_customer_is_told()
    {
        var order = new Order { Id = Guid.NewGuid(), Stage = "Waiting for approval" };

        var messages = order.Handle(new ManagerDecision(order.Id, false, "Marge"));

        order.IsCompleted().ShouldBeTrue();
        order.Processed.ShouldBe(false);
        messages.ShouldHaveSingleItem()
            .ShouldBe(new NotifyCustomer(order.Id, "Order was rejected by approver"));
    }

    #endregion
}
