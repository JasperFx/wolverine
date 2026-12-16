using Bobcat;
using Wolverine.Tracking;

namespace Wolverine.Bobcat;

// GH-6688: the vocabulary of WolverineScenario.Delivery.cs -- send attempts, the durable outbox and raw messages -- as
// members of the spec base class.
public abstract partial class WolverineSpec
{
    // GH-6720: an awaitable step with no Event Model role of its own carries [EventModelRole(SliceRole.Document, ...)].
    // A Document role reaches only the specification's resolved types (no slot on a slice, nothing on its body), and
    // it is what makes BOBCAT043 report a forgotten await on Bobcat 1.5.0, which does not read [StepText] as a step
    // yet (bobcat#973). The run-time rendering is [StepText]'s and is unchanged; a [Then] would record every call twice.

    // ---- send attempts and the durable outbox ---------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.ThenSendAttempts(System.Uri, int)" />
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("sending to {destination} is attempted {count} times")]
    public Task ThenSendAttempts(Uri destination, int count) => Scenario.ThenSendAttempts(destination, count);

    /// <inheritdoc cref="WolverineScenario.ThenSendAttempts(string, int)" />
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("sending to {destination} is attempted {count} times")]
    public Task ThenSendAttempts(string destination, int count) => Scenario.ThenSendAttempts(destination, count);

    /// <inheritdoc cref="WolverineScenario.ThenOutboxIsEmpty" />
    [EventModelRole(SliceRole.Document, nameof(by))]
    [StepText("the outbox is empty")]
    public Task ThenOutboxIsEmpty(string? by = null) => Scenario.ThenOutboxIsEmpty(by);

    /// <inheritdoc cref="WolverineScenario.ThenNoOutgoingEnvelopesFor(System.Uri, string?)" />
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("nothing waits in the outbox for {destination}")]
    public Task ThenNoOutgoingEnvelopesFor(Uri destination, string? by = null)
        => Scenario.ThenNoOutgoingEnvelopesFor(destination, by);

    /// <inheritdoc cref="WolverineScenario.ThenNoOutgoingEnvelopesFor(string, string?)" />
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("nothing waits in the outbox for {destination}")]
    public Task ThenNoOutgoingEnvelopesFor(string destination, string? by = null)
        => Scenario.ThenNoOutgoingEnvelopesFor(destination, by);

    // ---- raw messages ---------------------------------------------------------------------------------------------

    /// <inheritdoc cref="WolverineScenario.WhenReceivedRaw(System.Uri, string, IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [EventModelRole(SliceRole.Document, nameof(listener))]
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(Uri listener, string payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => Scenario.WhenReceivedRaw(listener, payload, headers, configureTracking);

    /// <inheritdoc cref="WolverineScenario.WhenReceivedRaw(string, string, IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [EventModelRole(SliceRole.Document, nameof(listener))]
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(string listener, string payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => Scenario.WhenReceivedRaw(listener, payload, headers, configureTracking);

    /// <inheritdoc cref="WolverineScenario.WhenReceivedRaw(System.Uri, byte[], IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [EventModelRole(SliceRole.Document, nameof(listener))]
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(Uri listener, byte[] payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => Scenario.WhenReceivedRaw(listener, payload, headers, configureTracking);
}
