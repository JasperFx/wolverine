namespace Wolverine.Transports.Sending;

internal class NullSender : ISender
{
    private readonly StubbedSends? _stubbedSends;

    public NullSender(Uri destination)
    {
        Destination = destination;
    }

    // GH-6564. A stubbed external endpoint's sender, whose sends a test can make fail or hang
    internal NullSender(Uri destination, StubbedSends stubbedSends) : this(destination)
    {
        _stubbedSends = stubbedSends;
    }

    public bool SupportsNativeScheduledSend => false;
    public Uri Destination { get; }

    public ValueTask SendAsync(Envelope envelope)
    {
        return _stubbedSends == null ? ValueTask.CompletedTask : _stubbedSends.SendAsync(Destination);
    }

    public Task<bool> PingAsync()
    {
        return Task.FromResult(true);
    }
}