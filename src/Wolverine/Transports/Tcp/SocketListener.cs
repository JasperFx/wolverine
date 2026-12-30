using System.Net;
using System.Net.Sockets;
using JasperFx.Blocks;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;

namespace Wolverine.Transports.Tcp;

public class SocketListener : IListener, IDisposable
{
    private readonly IPAddress _ipaddr;
    private readonly ILogger _logger;
    private readonly CancellationToken _parentToken;
    private readonly int _port;
    private readonly IReceiver _receiver;
    private readonly bool _durable;
    private readonly LostMessageLog _lost;
    private CancellationToken _cancellationToken;
    private TcpListener? _listener;
    private CancellationTokenSource? _listenerCancellation;
    private Task? _receivingLoop;
    private Block<Socket>? _socketHandling;
    private bool _disposed;

    public SocketListener(TcpEndpoint endpoint, IReceiver receiver, ILogger logger, IPAddress ipaddr, int port,
        CancellationToken cancellationToken)
    {
        _logger = logger;
        _port = port;
        _ipaddr = ipaddr;
        _parentToken = cancellationToken;

        Address = endpoint.Uri;
        _durable = endpoint.Mode == EndpointMode.Durable;
        _lost = new LostMessageLog(logger, endpoint.Uri);

        _receiver = receiver;

        startListening(receiver);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _socketHandling?.Complete();
        _listener?.Stop();
        _listener?.Server.Dispose();
        _receivingLoop?.Dispose();
        _listenerCancellation?.Cancel();
        _listenerCancellation?.Dispose();
        _receiver.Dispose();
    }

    public Task<bool> TryRequeueAsync(Envelope envelope)
    {
        return Task.FromResult(false);
    }

    public Uri Address { get; }

    public async ValueTask DisposeAsync()
    {
        // Ahead of the check, because stopping this listener disposes it before the messages in memory come back
        _lost.Flush();

        if (_disposed)
            return;
        _disposed = true;

        if (_listenerCancellation is not null)
        {
            await _listenerCancellation.CancelAsync();
            _listenerCancellation.Dispose();
            _listenerCancellation = null;
        }

        _listener?.Stop();
        _listener = null;

        if (_receivingLoop != null)
        {
            try
            {
                await _receivingLoop;
            }
            catch (OperationCanceledException)
            {
                // Expected during disposal - the receiving loop was cancelled
            }

            _receivingLoop.Dispose();
            _receivingLoop = null;
        }

        if (_socketHandling != null)
        {
            _socketHandling.Complete();
            _socketHandling = null;
        }
    }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask DeferAsync(Envelope envelope)
    {
        // The sender has had its answer, and a socket has nothing to put the message back into. A durable listener has
        // it in the inbox
        if (!_durable) _lost.Add(envelope);
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync()
    {
        return DisposeAsync();
    }

    private void startListening(IReceiver callback)
    {
        _listenerCancellation = new CancellationTokenSource();
        _cancellationToken = CancellationTokenSource.CreateLinkedTokenSource(_parentToken, _listenerCancellation.Token)
            .Token;

        _listener = new TcpListener(new IPEndPoint(_ipaddr, _port));
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

        _socketHandling = new Block<Socket>(async (s, _) =>
        {
            await using var stream = new NetworkStream(s, true);
            await HandleStreamAsync(callback, stream);
        });

        _receivingLoop = Task.Run(async () =>
        {
            _listener.Start();

            while (!_cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var socket = await _listener.AcceptSocketAsync(_cancellationToken);
                    await _socketHandling.PostAsync(socket);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, _cancellationToken);
    }

    // How long a durable listener waits for the inbox to store a batch before asking the sender to retry it. A batch
    // stored after the answer is retried anyway, and the inbox deduplicates it by id
    internal static TimeSpan InboxReceiptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public Task HandleStreamAsync(IReceiver receiver, Stream stream)
    {
        // GH-5278. Only a durable receiver defers what it could not store; the others never settle on receipt
        return _durable
            ? WireProtocol.ReceiveAsync(this, _logger, stream, receiver, InboxReceiptTimeout, _cancellationToken)
            : WireProtocol.ReceiveAsync(this, _logger, stream, receiver);
    }
}