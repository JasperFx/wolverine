using Wolverine.Transports;

namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6779. Whether a listener has room for another page of recovered inbox envelopes, with the same hysteresis
///     the listener's own back pressure uses: once it has had no room, it has room again only when its queue is down to
///     <see cref="BufferingLimits.Restart" />. So a drain waiting on a slow listener hands it a run of pages each time it
///     catches up, instead of one page every time a single message finishes.
/// </summary>
internal sealed class ListenerRecoveryRoom
{
    private readonly IListenerCircuit _circuit;
    private readonly Func<bool> _hasRoomForAPage;
    private readonly Func<bool> _isClosed;
    private bool _full;

    /// <param name="circuit">The listener recovered envelopes go to</param>
    /// <param name="hasRoomForAPage">Whether the listener has room for the next page right now</param>
    /// <param name="isClosed">Anything else that means the listener takes nothing from this drain</param>
    public ListenerRecoveryRoom(IListenerCircuit circuit, Func<bool> hasRoomForAPage, Func<bool>? isClosed = null)
    {
        _circuit = circuit;
        _hasRoomForAPage = hasRoomForAPage;
        _isClosed = isClosed ?? (() => false);
    }

    public RecoveryRoom Check()
    {
        switch (_circuit.Status)
        {
            case ListeningStatus.Accepting:
                break;

            // Latched by its own back pressure, and restarts once the queue is down to Restart
            case ListeningStatus.TooBusy:
                _full = true;
                return RecoveryRoom.Full;

            default:
                return RecoveryRoom.Closed;
        }

        if (_isClosed()) return RecoveryRoom.Closed;

        if (_full)
        {
            if (_circuit.QueueCount > _circuit.Endpoint.BufferingLimits.Restart) return RecoveryRoom.Full;
            _full = false;
        }

        if (!_hasRoomForAPage())
        {
            _full = true;
            return RecoveryRoom.Full;
        }

        return RecoveryRoom.Available;
    }
}
