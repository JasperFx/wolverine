using System.Text;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-5671. Where a stored message sits in a message store
/// </summary>
public enum StoredMessageLocation
{
    /// <summary>An incoming envelope waiting to be handled</summary>
    Incoming,

    /// <summary>A scheduled envelope, such as a saga timeout or a delayed local message</summary>
    Scheduled,

    /// <summary>A dead letter that has not been archived</summary>
    DeadLetter,

    /// <summary>A durable actor reminder</summary>
    ActorReminder
}

/// <summary>
///     GH-5671. How many stored messages with one message type name a message store holds in one place
/// </summary>
public sealed record StoredMessageTypeCount(string MessageType, StoredMessageLocation Location, long Count);

/// <summary>
///     GH-5671. Stored messages whose message type name no handler or message type alias recognises, in one place of
///     one message store
/// </summary>
/// <param name="MessageType">The message type name as it is stored</param>
/// <param name="Location">Where the messages sit</param>
/// <param name="Count">How many messages have this type name there</param>
/// <param name="StoreUri">The message store's identity</param>
/// <param name="StoreName">The message store's name</param>
/// <param name="TenantIds">The tenants the message store serves, if any</param>
public sealed record UnknownStoredMessageType(
    string MessageType,
    StoredMessageLocation Location,
    long Count,
    Uri StoreUri,
    string StoreName,
    IReadOnlyList<string> TenantIds);

/// <summary>
///     GH-5671. A message store that could not be checked, and why
/// </summary>
public sealed record StoredMessageTypeCheckFailure(Uri StoreUri, string StoreName, string Reason);

/// <summary>
///     GH-5671. The stored messages, across every message store, whose message type name no handler or message type
///     alias recognises. The usual cause is a renamed message type: until a handler or an alias claims the old name
///     again, those messages cannot be handled
/// </summary>
public sealed class UnknownStoredMessageTypeReport
{
    public const string AliasDocumentationUrl = "https://wolverinefx.net/guide/messages.html#message-type-name-or-alias";

    public UnknownStoredMessageTypeReport(IReadOnlyList<UnknownStoredMessageType> unknownTypes,
        IReadOnlyList<Uri> uncheckedStores, IReadOnlyList<StoredMessageTypeCheckFailure> failures)
    {
        UnknownTypes = unknownTypes;
        UncheckedStores = uncheckedStores;
        Failures = failures;
    }

    /// <summary>
    ///     Every unknown type name, per store and location, ordered by store, type name and location
    /// </summary>
    public IReadOnlyList<UnknownStoredMessageType> UnknownTypes { get; }

    /// <summary>
    ///     Message stores that cannot count their stored messages by type name, so were not checked
    /// </summary>
    public IReadOnlyList<Uri> UncheckedStores { get; }

    /// <summary>
    ///     Message stores whose check failed or timed out
    /// </summary>
    public IReadOnlyList<StoredMessageTypeCheckFailure> Failures { get; }

    public bool HasUnknownTypes => UnknownTypes.Count > 0;

    /// <summary>
    ///     One line per unknown type name and store, such as
    ///     <c>'Orders.OrderTimeout': 3 scheduled, 1 dead letter in store 'main' (postgresql://localhost/orders)</c>
    /// </summary>
    public IReadOnlyList<string> DescribeUnknownTypes()
    {
        return UnknownTypes
            .GroupBy(x => (x.StoreUri, x.StoreName, x.MessageType))
            .Select(group =>
            {
                var tenants = group.First().TenantIds;
                var counts = group.OrderBy(x => x.Location).Select(x => $"{x.Count} {describe(x.Location, x.Count)}")
                    .Join(", ");
                var line = $"'{group.Key.MessageType}': {counts} in store '{group.Key.StoreName}' ({group.Key.StoreUri})";
                return tenants.Count == 0 ? line : $"{line}, tenants {tenants.Join(", ")}";
            })
            .ToArray();
    }

    /// <summary>
    ///     The text of the startup warning
    /// </summary>
    public string ToWarningMessage()
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "Wolverine found stored messages whose message type name no handler or message type alias recognises. " +
            "These messages cannot be handled until a handler or a message type alias claims the name again. " +
            "A renamed message type is the usual cause. See " + AliasDocumentationUrl);

        foreach (var line in DescribeUnknownTypes())
        {
            builder.Append("  ").AppendLine(line);
        }

        return builder.ToString().TrimEnd();
    }

    private static string describe(StoredMessageLocation location, long count)
    {
        return location switch
        {
            StoredMessageLocation.Incoming => "incoming",
            StoredMessageLocation.Scheduled => "scheduled",
            StoredMessageLocation.DeadLetter => count == 1 ? "dead letter" : "dead letters",
            StoredMessageLocation.ActorReminder => count == 1 ? "actor reminder" : "actor reminders",
            _ => location.ToString()
        };
    }
}

/// <summary>
///     GH-5671. Finds stored messages whose message type name no handler or message type alias recognises
/// </summary>
public static class UnknownStoredMessageTypes
{
    /// <summary>
    ///     Check every message store, tenant databases included, for stored messages whose message type name no handler
    ///     or message type alias recognises. Each store answers with one query that counts its stored messages by type
    ///     name. A store that fails or does not answer before <paramref name="timeout" /> is reported in
    ///     <see cref="UnknownStoredMessageTypeReport.Failures" />
    /// </summary>
    /// <param name="timeout">Defaults to <see cref="DurabilitySettings.UnknownStoredMessageTypesTimeout" /></param>
    public static async Task<UnknownStoredMessageTypeReport> FindAsync(IWolverineRuntime runtime,
        TimeSpan? timeout = null, CancellationToken token = default)
    {
        var unknowns = new List<UnknownStoredMessageType>();
        var uncheckedStores = new List<Uri>();
        var failures = new List<StoredMessageTypeCheckFailure>();
        var gate = new object();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutSource.CancelAfter(timeout ?? runtime.Options.Durability.UnknownStoredMessageTypesTimeout);

        // Finding the tenant databases can be a query of its own, so it is under the same timeout
        IReadOnlyList<IMessageStore> stores;
        try
        {
            stores = await findStoresAsync(runtime).WaitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            var main = runtime.Stores.Main;
            var reason = e is OperationCanceledException
                ? "The message stores could not be listed in time"
                : $"The message stores could not be listed: {e.Message}";

            return new UnknownStoredMessageTypeReport([], [], [new StoredMessageTypeCheckFailure(main.Uri, main.Name, reason)]);
        }

        await Parallel.ForEachAsync(stores, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (store, _) =>
            {
                try
                {
                    var counts = await store.Admin.FetchStoredMessageTypesAsync(timeoutSource.Token)
                        .WaitAsync(timeoutSource.Token).ConfigureAwait(false);

                    lock (gate)
                    {
                        if (counts == null)
                        {
                            uncheckedStores.Add(store.Uri);
                            return;
                        }

                        unknowns.AddRange(counts
                            .Where(x => x.Count > 0 && !IsKnown(runtime, x.MessageType))
                            .Select(x => new UnknownStoredMessageType(x.MessageType, x.Location, x.Count, store.Uri,
                                store.Name, store.TenantIds.ToArray())));
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    lock (gate)
                    {
                        failures.Add(new StoredMessageTypeCheckFailure(store.Uri, store.Name,
                            "The message store did not answer in time"));
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    lock (gate)
                    {
                        failures.Add(new StoredMessageTypeCheckFailure(store.Uri, store.Name, e.Message));
                    }
                }
            }).ConfigureAwait(false);

        return new UnknownStoredMessageTypeReport(
            unknowns
                .OrderBy(x => x.StoreUri.ToString(), StringComparer.Ordinal)
                .ThenBy(x => x.MessageType, StringComparer.Ordinal)
                .ThenBy(x => x.Location)
                .ToArray(),
            uncheckedStores.OrderBy(x => x.ToString(), StringComparer.Ordinal).ToArray(),
            failures.OrderBy(x => x.StoreUri.ToString(), StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    ///     Is this stored message type name one the application can still handle? The same lookup the receiving side
    ///     makes: a handled message type's name, a message type alias, or one of Wolverine's own envelope types
    /// </summary>
    public static bool IsKnown(IWolverineRuntime runtime, string messageTypeName)
    {
        if (messageTypeName.IsEmpty()) return true;

        return runtime.Options.HandlerGraph.TryFindMessageType(messageTypeName, out _);
    }

    private static async Task<IReadOnlyList<IMessageStore>> findStoresAsync(IWolverineRuntime runtime)
    {
        if (runtime.Stores.Cardinality() == JasperFx.Descriptors.DatabaseCardinality.None) return [];

        var stores = await runtime.Stores.FindAllAsync().ConfigureAwait(false);
        return stores.Where(x => x is not NullMessageStore).DistinctBy(x => x.Uri).ToArray();
    }
}

public static class UnknownStoredMessageTypesHostExtensions
{
    /// <summary>
    ///     GH-5671. Check every message store, tenant databases included, for stored messages whose message type name no
    ///     handler or message type alias recognises
    /// </summary>
    /// <param name="timeout">Defaults to <see cref="DurabilitySettings.UnknownStoredMessageTypesTimeout" /></param>
    public static Task<UnknownStoredMessageTypeReport> FindUnknownStoredMessageTypesAsync(this IHost host,
        TimeSpan? timeout = null, CancellationToken token = default)
    {
        return UnknownStoredMessageTypes.FindAsync(host.Services.GetRequiredService<IWolverineRuntime>(), timeout,
            token);
    }
}
