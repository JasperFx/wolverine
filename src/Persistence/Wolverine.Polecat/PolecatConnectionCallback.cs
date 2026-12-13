using System.Data.Common;
using Microsoft.Data.SqlClient;
using Polecat;

namespace Wolverine.Polecat;

/// <summary>
///     GH-6474. Wolverine's message stores on Polecat open their own connections from Polecat's connection strings, so
///     the callback a Polecat store was given with <c>StoreOptions.ConfigureConnections()</c> (polecat#1206) has to be
///     handed on to them. Otherwise credentials that live on the connection rather than in the string, such as an Entra
///     ID <c>AccessTokenCallback</c>, reach Polecat's connections and not Wolverine's.
/// </summary>
internal static class PolecatConnectionCallback
{
    /// <summary>
    ///     The store's connection callback in the shape <c>DatabaseSettings.ConfigureConnection</c> takes (GH-6397), or
    ///     null when the store has none
    /// </summary>
    internal static Action<DbConnection>? For(IDocumentStore store)
    {
        var configure = store.Options.ConnectionConfiguration;
        return configure == null ? null : connection => configure((SqlConnection)connection);
    }
}
