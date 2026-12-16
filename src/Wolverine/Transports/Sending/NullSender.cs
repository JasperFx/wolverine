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
        return _stubbedSends == null ? ValueTask.CompletedTask : _stubbedSends.SendAsync(Destination, envelope);
    }

    public Task<bool> PingAsync()
    {
        return Task.FromResult(true);
    }

    /// <summary>
    ///     GH-6543. Whether this sending agent sends through a <see cref="NullSender" />, as every agent to an external
    ///     transport does under <see cref="WolverineOptions.StubAllExternalTransports()" />, so nothing it sends is ever
    ///     delivered
    /// </summary>
    internal static bool SendsNowhere(ISendingAgent? agent) => agent switch
    {
        SendingAgent sending => sending.Sender is NullSender,
        InlineSendingAgent inline => inline.Sender is NullSender,
        _ => false
    };
}