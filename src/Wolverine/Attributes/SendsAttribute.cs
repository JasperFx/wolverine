namespace Wolverine.Attributes;

/// <summary>
///     GH-6409. <b>Purely diagnostic: this attribute changes no behavior.</b> Declares the messages a handler, saga or
///     actor method sends when its signature can't say so, because it sends them through <c>IMessageBus</c> or
///     <c>IMessageContext</c> instead of returning them. Nothing about dispatch, code generation or persistence reads
///     it. <c>saga-flow</c> draws each one as a message the method sends, the derived Event Model (<c>describe-event-model</c>)
///     adds it to the slice's published messages, and the saga's <c>SagaMethodDescriptor.Messages</c> carries it, so
///     CritterWatch draws it too.
/// </summary>
/// <remarks>
///     <para>
///         Usually unnecessary. A method that returns its message, a tuple of messages or a
///         <c>DeliveryMessage&lt;T&gt;</c> needs none: the signature already says it. Wolverine never reads a method
///         body, so a message sent through the bus is only in the picture when it's declared here.
///     </para>
///     <para>
///         <b>Additive</b>, like <see cref="Wolverine.Persistence.EventSourcing.EmitsAttribute" />: the types named
///         here are added to whatever the signature already says. A wrong or stale declaration only makes a diagram
///         disagree with the code. Put it on the method, or on the handler type when every method of it sends the same
///         messages. Repeat it freely; the declarations accumulate. A message scheduled for later belongs in
///         <see cref="SchedulesAttribute" /> instead.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     [Sends(typeof(ShipmentRequested))]
///     public async Task Handle(OrderPaid paid, IMessageBus bus)
///     {
///         await bus.PublishAsync(new ShipmentRequested(paid.OrderId));
///     }
///     </code>
/// </example>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class SendsAttribute : Attribute
{
    public SendsAttribute(params Type[] messageTypes)
    {
        MessageTypes = messageTypes ?? Array.Empty<Type>();
    }

    /// <summary>The message types this method sends, in declaration order.</summary>
    public IReadOnlyList<Type> MessageTypes { get; }
}
