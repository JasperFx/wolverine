using FluentValidation;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace TutorialSamples.VerticalSlices.TransactionScripts
{
    #region sample_vsa_place_order_transaction_script
    public static class PlaceOrderHandler
    {
        // Transaction Script style
        // I'm assuming the usage of transactional middleware
        // to actually call IDocumentSession.SaveChangesAsync()
        public static void Handle(PlaceOrder command, IDocumentSession session)
        {
            var order = new Order
            {
                Id = command.OrderId,
                CustomerId = command.CustomerId,
                Amount = command.Amount
            };

            session.Store(order);
        }
    }
    #endregion

    #region sample_vsa_cancel_order_transaction_script
    public static class CancelOrderHandler
    {
        public static async Task Handle(
            CancelOrder command,
            IDocumentSession session,
            IMessageBus messageBus,
            CancellationToken token)
        {
            var order = await session.LoadAsync<Order>(command.OrderId, token);

            // You should probably log something at the least here
            if (order == null) return;

            if (order.HasShipped) return;

            // Maybe it's a soft delete here?
            session.Delete(order);

            // Publish a domain event to let other things in the system know to
            // take actions to stop shipping, inventory, who knows what
            await messageBus.PublishAsync(new OrderCancelled(command.OrderId));
        }
    }
    #endregion
}

namespace TutorialSamples.VerticalSlices
{
    #region sample_vsa_place_order_types
    public record PlaceOrder(string OrderId, string CustomerId, decimal Amount)
    {
        public class Validator : AbstractValidator<PlaceOrder>
        {
            public Validator()
            {
                RuleFor(x => x.OrderId).NotEmpty();
                RuleFor(x => x.CustomerId).NotEmpty();
                RuleFor(x => x.Amount).GreaterThan(0);
            }
        }
    }

    public class Order
    {
        public string Id { get; set; } = null!;
        public string CustomerId { get; set; } = null!;
        public decimal Amount { get; set; }
        public bool HasShipped { get; set; }
    }
    #endregion

    #region sample_vsa_place_order_pure_function
    public static class PlaceOrderHandler
    {
        public static Insert<Order> Handle(PlaceOrder command)
        {
            var order = new Order
            {
                Id = command.OrderId,
                CustomerId = command.CustomerId,
                Amount = command.Amount
            };

            return Storage.Insert(order);
        }
    }
    #endregion

    #region sample_vsa_place_order_endpoint
    public static class PlaceOrderEndpoint
    {
        [WolverinePost("/api/orders")]
        public static Insert<Order> Post(PlaceOrder command)
        {
            var order = new Order
            {
                Id = command.OrderId,
                CustomerId = command.CustomerId,
                Amount = command.Amount
            };

            return Storage.Insert(order);
        }
    }
    #endregion

    #region sample_vsa_cancel_order_messages
    public record CancelOrder(string OrderId);

    public record OrderCancelled(string OrderId);
    #endregion

    #region sample_vsa_cancel_order_endpoint
    public static class CancelOrderEndpoint
    {
        public static ProblemDetails Validate(Order order)
        {
            return order.HasShipped
                ? new ProblemDetails { Status = 400, Detail = "Order has already shipped" }

                // It's all good, just keep going!
                : WolverineContinue.NoProblems;
        }

        [WolverinePost("/api/orders/{id}/cancel"), EmptyResponse]
        public static (Delete<Order>, OrderCancelled) Post([Entity] Order order)
        {
            return (Storage.Delete(order), new OrderCancelled(order.Id));
        }
    }
    #endregion

    public static class OrderCancelledHandler
    {
        public static void Handle(OrderCancelled message) { }
    }

    public static class VerticalSlicesConfiguration
    {
        public static void Wolverine(WolverineOptions opts)
        {
            #region sample_vsa_wolverine_configuration
            // Inside of UseWolverine(opts => { ... })

            // Every handler or endpoint that touches the database runs in a
            // transaction with Wolverine's outbox, with no attributes needed
            opts.Policies.AutoApplyTransactions();

            // Messages in local queues are stored in the database until they're handled
            opts.Policies.UseDurableLocalQueues();
            #endregion
        }

        public static void Marten(IServiceCollection services, string connectionString)
        {
            #region sample_vsa_marten_configuration
            services.AddMarten(opts =>
                {
                    opts.Connection(connectionString);
                })
                // This adds Marten integration
                // and PostgreSQL backed message persistence
                // to Wolverine in this application
                .IntegrateWithWolverine();
            #endregion
        }
    }
}
