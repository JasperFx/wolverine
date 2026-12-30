using Wolverine.Transports;

namespace Wolverine.Runtime.WorkerQueues;

/// <summary>
/// GH-7102. What a global partition's companion queue knows about one slot listener whose deliveries it could not write to
/// the inbox: that listener is being paused, and what becomes of its deliveries depends on whether the pause succeeds.
/// Every member is used under <see cref="DurableReceiver" />'s outage lock, except the volatile flag.
/// </summary>
/// <remarks>
/// <para>
/// On a transport that supports it, the deliveries are left unsettled until the pause is over. Closing the listener makes the
/// broker put them back where they were in the queue, ahead of everything it had not delivered yet, so each group is still in
/// order when the listener comes back. Deferring them one by one, which is what an ordinary listener does, puts a copy of
/// each at the END of the queue, behind messages of the same group the broker had not delivered yet. They are never left like
/// that on a live listener (GH-3767): if the pause does not happen, they are deferred after all.
/// </para>
/// <para>
/// A broker counts such a return as a redelivery, and a RabbitMQ quorum queue drops or dead letters a message after 20 of
/// them by default. One outage costs one, however long it lasts, because the listener only starts again once the inbox
/// answers a probe. But a store that answers the probe and still refuses every write would use them up two seconds apart, so
/// after <see cref="MaximumInARow" /> pauses without one stored message the deliveries are deferred as copies, which start
/// from zero. The order is then best effort; losing the message would be worse.
/// </para>
/// </remarks>
internal class SlotListenerOutage
{
    internal const int MaximumInARow = 3;

    private readonly bool _leavesDeliveriesUnsettled;
    private readonly List<Envelope> _unsettled = [];
    private bool _stopped;
    private volatile bool _inboxAnsweredSince;

    public SlotListenerOutage(IListener listener, SlotListenerOutage? previous)
    {
        Listener = listener;
        Address = listener.Address;
        InARow = previous is { InboxAnsweredSince: false } ? previous.InARow + 1 : 1;

        _leavesDeliveriesUnsettled = listener is ISupportDelayedRequeue && InARow <= MaximumInARow;
    }

    public IListener Listener { get; }
    public Uri Address { get; }

    /// <summary>How many pauses there have been at this address without one delivery stored in between, this one included</summary>
    public int InARow { get; }

    /// <summary>Is the pause still under way?</summary>
    public bool IsPausing { get; private set; } = true;

    /// <summary>Has a later listener at the same address had a delivery stored?</summary>
    public bool InboxAnsweredSince
    {
        get => _inboxAnsweredSince;
        set => _inboxAnsweredSince = value;
    }

    /// <summary>True if the broker gets the delivery back from the pause itself, false if it has to be deferred</summary>
    public bool TryLeaveUnsettled(Envelope envelope)
    {
        if (!_leavesDeliveriesUnsettled) return false;

        // The listener is gone and the broker already has back whatever it had not settled
        if (!IsPausing) return _stopped;

        _unsettled.Add(envelope);
        return true;
    }

    /// <summary>The pause is over. Answers the deliveries that now have to be deferred: none if the listener stopped</summary>
    public Envelope[] Finish(bool stopped)
    {
        IsPausing = false;
        _stopped = stopped;

        var unsettled = stopped ? [] : _unsettled.ToArray();
        _unsettled.Clear();

        return unsettled;
    }
}
