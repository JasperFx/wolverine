using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;

namespace SagaFaults.Inventory;

// What the inventory service is asked to do, what it answers, and how it fails. It knows nothing about orders or sagas.

// No saga id member: a ReserveInventory the Order saga sends is tied to the saga by the saga-id header alone
public record ReserveInventory(string Sku, int Quantity);

public record InventoryReserved(string Sku, int Quantity);

public record CheckStock(string Sku);

public record StockChecked(string Sku, int Available);

public class OutOfStockException(string sku) : Exception($"{sku} is out of stock")
{
    public string Sku { get; } = sku;
}

// A subclass of OutOfStockException: a saga compensating OutOfStockException compensates this too, across the wire
public class BackorderedException(string sku) : OutOfStockException(sku);

// Retrying cannot bring a discontinued item back: a terminal failure skips the retries
public class DiscontinuedException(string sku) : Exception($"{sku} is discontinued"), ITerminalFailure;

public class WarehouseOfflineException() : Exception("The warehouse is offline");
