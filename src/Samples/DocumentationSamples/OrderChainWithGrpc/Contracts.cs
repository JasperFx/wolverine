using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.ServiceModel;
using ProtoBuf;
using ProtoBuf.Grpc;

namespace OrderChainWithGrpc.Contracts;

/// <summary>
///     The upstream contract, called by any external client (here, OrderClient). The OrderServer's handler
///     for it calls <see cref="IInventoryService" /> on the InventoryServer through the typed client
///     registered with <c>AddWolverineGrpcClient&lt;IInventoryService&gt;()</c>.
/// </summary>
[ServiceContract]
public interface IOrderService
{
    Task<OrderAccepted> PlaceOrder(PlaceOrder cmd, CallContext context = default);
}

/// <summary>
///     The downstream contract, called from inside the OrderServer's handler. The InventoryServer's handler
///     sees the upstream's envelope identifiers without any code passing them along.
/// </summary>
[ServiceContract]
public interface IInventoryService
{
    Task<ReservationConfirmed> Reserve(ReserveStock cmd, CallContext context = default);
}

[ProtoContract]
public class PlaceOrder
{
    [ProtoMember(1)] public string Sku { get; set; } = string.Empty;
    [ProtoMember(2)] public int Quantity { get; set; }
}

[ProtoContract]
public class ReserveStock
{
    [ProtoMember(1)] public string Sku { get; set; } = string.Empty;
    [ProtoMember(2)] public int Quantity { get; set; }
}

/// <summary>
///     The upstream reply. It carries what each hop saw, so a caller can check for itself that the
///     correlation id and tenant id made it across.
/// </summary>
[ProtoContract]
public class OrderAccepted
{
    [ProtoMember(1)] public string ReservationId { get; set; } = string.Empty;

    /// <summary>The correlation id in the OrderServer's message context</summary>
    [ProtoMember(2)] public string CorrelationIdAtOrderServer { get; set; } = string.Empty;

    /// <summary>The correlation id in the InventoryServer's message context, one hop later</summary>
    [ProtoMember(3)] public string CorrelationIdAtInventoryServer { get; set; } = string.Empty;

    /// <summary>The tenant id in the InventoryServer's message context</summary>
    [ProtoMember(4)] public string TenantIdAtInventoryServer { get; set; } = string.Empty;
}

/// <summary>
///     The downstream reply. It echoes the envelope identifiers the InventoryServer's handler read from its own
///     message context, which Wolverine's server-side propagation interceptor filled in from the call's
///     metadata.
/// </summary>
[ProtoContract]
public class ReservationConfirmed
{
    [ProtoMember(1)] public string ReservationId { get; set; } = string.Empty;
    [ProtoMember(2)] public string CorrelationIdFromUpstream { get; set; } = string.Empty;
    [ProtoMember(3)] public string TenantIdFromUpstream { get; set; } = string.Empty;
    [ProtoMember(4)] public string ParentIdFromUpstream { get; set; } = string.Empty;
}
