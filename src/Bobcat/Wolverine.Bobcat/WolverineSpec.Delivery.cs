using Bobcat;
using Wolverine.Tracking;

namespace Wolverine.Bobcat;

// GH-6688: the vocabulary of WolverineScenario.Delivery.cs -- send attempts, the durable outbox and raw messages -- as
// members of the spec base class.
public abstract partial class WolverineSpec
{
    // ---- send attempts and the durable outbox ---------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenSendAttempts(System.Uri, int)" />
    [StepText("sending to {destination} is attempted {count} times")]
    public Task ThenSendAttempts(Uri destination, int count) => Scenario.ThenSendAttempts(destination, count);

    /// <inheritdoc cref="WolverineScenario.ThenSendAttempts(string, int)" />
    [StepText("sending to {destination} is attempted {count} times")]
    public Task ThenSendAttempts(string destination, int count) => Scenario.ThenSendAttempts(destination, count);

    /// <inheritdoc cref="WolverineScenario.ThenOutboxIsEmpty" />
    [StepText("the outbox is empty")]
    public Task ThenOutboxIsEmpty(string? by = null) => Scenario.ThenOutboxIsEmpty(by);

    /// <inheritdoc cref="WolverineScenario.ThenNoOutgoingEnvelopesFor(System.Uri, string?)" />
    [StepText("nothing waits in the outbox for {destination}")]
    public Task ThenNoOutgoingEnvelopesFor(Uri destination, string? by = null)
        => Scenario.ThenNoOutgoingEnvelopesFor(destination, by);

    /// <inheritdoc cref="WolverineScenario.ThenNoOutgoingEnvelopesFor(string, string?)" />
    [StepText("nothing waits in the outbox for {destination}")]
    public Task ThenNoOutgoingEnvelopesFor(string destination, string? by = null)
        => Scenario.ThenNoOutgoingEnvelopesFor(destination, by);

    // ---- raw messages ---------------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.WhenReceivedRaw(System.Uri, string, IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(Uri listener, string payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => Scenario.WhenReceivedRaw(listener, payload, headers, configureTracking);

    /// <inheritdoc cref="WolverineScenario.WhenReceivedRaw(string, string, IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(string listener, string payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => Scenario.WhenReceivedRaw(listener, payload, headers, configureTracking);

    /// <inheritdoc cref="WolverineScenario.WhenReceivedRaw(System.Uri, byte[], IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(Uri listener, byte[] payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => Scenario.WhenReceivedRaw(listener, payload, headers, configureTracking);
}
