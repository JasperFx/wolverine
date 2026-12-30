using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace ActorTests;

/// <summary>
///     GH-7092. A TCP proxy between an application and its database, so a test can take the database away from that
///     application alone: <see cref="Refuse" /> drops every connection and refuses new ones, as a server that is down
///     does, and <see cref="Stall" /> keeps the connections open and passes nothing on, as a network cut does
/// </summary>
internal sealed class DatabaseProxy : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Socket, byte> _sockets = new();
    private readonly object _locker = new();
    private Socket? _listener;
    private volatile bool _stalled;

    public DatabaseProxy(string host, int port)
    {
        _host = host;
        _port = port;
        listen(0);
        Port = ((IPEndPoint)_listener!.LocalEndPoint!).Port;
    }

    public int Port { get; }

    /// <summary>Drop every connection, and refuse new ones</summary>
    public void Refuse()
    {
        lock (_locker)
        {
            _listener?.Dispose();
            _listener = null;
            dropConnections();
        }
    }

    /// <summary>Pass nothing on in either direction. New connections are taken, and never answered</summary>
    public void Stall() => _stalled = true;

    /// <summary>The database can be reached again. Whatever a stall held back is thrown away with its connection</summary>
    public void Restore()
    {
        lock (_locker)
        {
            if (_stalled) dropConnections();
            _stalled = false;
            if (_listener == null) listen(Port);
        }
    }

    private void listen(int port)
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
        listener.Listen(512);
        _listener = listener;
        _ = Task.Run(() => acceptAsync(listener));
    }

    private async Task acceptAsync(Socket listener)
    {
        while (true)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(_stopping.Token);
            }
            catch (Exception)
            {
                // Refusing, or disposed
                return;
            }

            _ = Task.Run(() => relayAsync(client));
        }
    }

    private async Task relayAsync(Socket client)
    {
        var server = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        client.NoDelay = true;
        _sockets[client] = 0;
        _sockets[server] = 0;
        try
        {
            await server.ConnectAsync(_host, _port, _stopping.Token);
            await Task.WhenAny(pumpAsync(client, server), pumpAsync(server, client));
        }
        catch (Exception)
        {
            // The connection is over either way
        }
        finally
        {
            drop(client);
            drop(server);
        }
    }

    private async Task pumpAsync(Socket from, Socket to)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer, SocketFlags.None, _stopping.Token);
                if (read == 0) return;

                // Held until Restore() drops this connection
                if (_stalled) await Task.Delay(Timeout.Infinite, _stopping.Token);

                var sent = 0;
                while (sent < read) sent += await to.SendAsync(buffer.AsMemory(sent, read - sent), SocketFlags.None, _stopping.Token);
            }
        }
        catch (Exception)
        {
            // The connection is over either way
        }
    }

    private void dropConnections()
    {
        foreach (var socket in _sockets.Keys) drop(socket);
    }

    private void drop(Socket socket)
    {
        if (!_sockets.TryRemove(socket, out _)) return;

        // A reset, not an orderly close: the way a connection ends when the other side is gone
        try
        {
            socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception)
        {
            // Closed already
        }

        socket.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        lock (_locker)
        {
            _listener?.Dispose();
            dropConnections();
        }
    }
}
