namespace Wolverine.Persistence.Sagas;

/// <summary>
///     GH-6534 / GH-6535. A saga storage that keeps some tenants' sagas apart from the default tenant's in a way
///     Wolverine's message store tenancy does not show: conjoined tenancy, where every tenant's sagas share the main
///     database and are told apart by a tenant column, or a store with a database per tenant next to a single message
///     store (Fisher's tenant files). GH-6579: an ancillary store with a database per tenant lists those tenants too,
///     because the main message database's sweep is the one that counts an ancillary store's sagas. The saga count sweep
///     and the retention sweep ask it which tenants to visit besides the ones <c>SagaCountSweep.TenantsCountedWith</c>
///     gives.
/// </summary>
internal interface ISagaKnownTenants
{
    /// <summary>
    ///     The tenants, never the default one, whose <paramref name="sagaTypeName" /> sagas are kept apart in a way the
    ///     message store tenancy does not already cover. Empty when there are none, or the storage does not own the type.
    /// </summary>
    Task<IReadOnlyList<string>> KnownTenantsAsync(string sagaTypeName, CancellationToken ct);
}
