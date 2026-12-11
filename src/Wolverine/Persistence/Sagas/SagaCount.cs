namespace Wolverine.Persistence.Sagas;

/// <summary>
/// GH-6426. The number of open instances of one saga type for one tenant, as Wolverine's durability metrics sweep
/// counted them with <see cref="ISagaStoreDiagnostics.CountSagasAsync(string, string?, CancellationToken)" />. Handed to
/// <see cref="Wolverine.Runtime.Agents.IWolverineObserver.SagaCounts" /> and summed per saga type into the
/// <see cref="MetricsConstants.SagasOpen" /> gauge.
/// </summary>
/// <param name="SagaType">
/// The saga state type's full name in code, the same name <see cref="ISagaStoreDiagnostics" /> routes on
/// (<c>SagaDescriptor.StateType.FullName</c>).
/// </param>
/// <param name="TenantId">The tenant whose sagas were counted, or null for the default tenant.</param>
/// <param name="Count">Open instances: stored and not completed.</param>
public sealed record SagaCount(string SagaType, string? TenantId, long Count);
