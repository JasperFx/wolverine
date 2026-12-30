using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Bobcat;
using IntegrationTests;
using Npgsql;

namespace Wolverine.Bobcat.Tests.SoakCaptureSpecs;

// GH-7084: a capture runs when something is already wrong, and that may be the database. Whatever the database does, the
// attempt's own failure stands, the soak goes on, and the files say why they are thin

/// <summary>Stands between an application and PostgreSQL, and can refuse connections or accept them and never answer.</summary>
public sealed class DatabaseProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpClient> _open = [];
    private readonly string _host;
    private readonly int _port;
    private volatile Mode _mode = Mode.Forward;

    public enum Mode
    {
        Forward,
        NeverAnswer,
        HangUp
    }

    public DatabaseProxy(string host, int port)
    {
        (_host, _port) = (host, port);
        _listener.Start();
        _ = Task.Run(acceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Become(Mode mode)
    {
        _mode = mode;

        // The connections already pooled are cut, so the next read has to open one
        lock (_open)
        {
            foreach (var client in _open) client.Dispose();
            _open.Clear();
        }
    }

    private async Task acceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }

            if (_mode == Mode.HangUp)
            {
                client.Dispose();
                continue;
            }

            lock (_open) _open.Add(client);
            if (_mode == Mode.Forward) _ = Task.Run(() => forwardAsync(client));
        }
    }

    private async Task forwardAsync(TcpClient client)
    {
        try
        {
            using var database = new TcpClient();
            await database.ConnectAsync(_host, _port, _stop.Token);
            lock (_open) _open.Add(database);
            await Task.WhenAny(
                client.GetStream().CopyToAsync(database.GetStream(), _stop.Token),
                database.GetStream().CopyToAsync(client.GetStream(), _stop.Token));
        }
        catch (Exception)
        {
            // Cut by Become or by the end of the test
        }
        finally
        {
            client.Dispose();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        Become(_mode);
    }
}

public sealed class ParcelsBehindAProxy : MartenParcels
{
    private readonly NpgsqlConnectionStringBuilder _database = new(Servers.PostgresConnectionString);

    public ParcelsBehindAProxy() => Proxy = new DatabaseProxy(_database.Host!, _database.Port);

    public DatabaseProxy Proxy { get; }

    protected override string Schema => "bobcat_soak_proxied";

    protected override string ConnectionString
        => new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Host = "127.0.0.1", Port = Proxy.Port }.ConnectionString;

    /// <summary>Drop every table the application has, while it runs.</summary>
    public async Task DropTablesAsync()
    {
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS {Schema} CASCADE";
        await command.ExecuteNonQueryAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        Proxy.Become(DatabaseProxy.Mode.Forward);
        await base.DisposeAsync();
        Proxy.Dispose();
    }
}

[Collection(nameof(SoakCaptureCollection))]
public sealed class soak_captures_of_a_broken_database(SoakDirectory soak) : IAsyncLifetime
{
    // Its own host for each test: each one leaves it broken
    private readonly ParcelsBehindAProxy _app = new();
    private string _password = null!;

    public ValueTask InitializeAsync()
    {
        _password = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString).Password!;
        return _app.InitializeAsync();
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    // Without another query, since there is no database to ask
    private Task<CapturedAttempt> aFailureOnceTheDatabase(Func<Task> isGone, Guid theParcel) => soak.FailAsync(async () =>
    {
        var scenario = new WolverineScenario(_app.Host);
        await scenario.GivenEvents<Parcel>(theParcel, new ParcelBooked(theParcel, ParcelHandlers.Recipient, "Leeds"));
        await scenario.ThenReadModel<Parcel>(theParcel);
        await isGone();
        ScenarioRecorder.Current!.FailureDescription = "the database went away";
    });

    [Fact]
    public async Task a_database_that_never_answers_does_not_hang_the_soak()
    {
        // A second for each read
        await SoakDirectory.WithAsync(null, TimeSpan.FromSeconds(6), async () =>
        {
            var watch = new Stopwatch();
            var capture = await aFailureOnceTheDatabase(() =>
            {
                _app.Proxy.Become(DatabaseProxy.Mode.NeverAnswer);
                watch.Start();
                return Task.CompletedTask;
            }, Guid.NewGuid());
            watch.Stop();

            // Finished by itself, not abandoned by Bobcat
            capture.Record.Error.ShouldBeNull();
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(6));

            capture.Read("event-stores.json").Rows("stores")[0].Lines("problems").ShouldContain(x => x.Contains("no answer in 1s"));
            capture.Read("messages.json").Rows("stores")[0].Lines("problems").ShouldContain(x => x.Contains("no answer in 1s"));

            // The same store: not waited for again
            capture.Read("nodes.json").Lines("leftOut").ShouldBe(["the nodes and their agents: the message store did not answer"]);
            capture.Read("event-stores.json").Lines("leftOut").ShouldContain("1 documents the attempt touched: an event store did not answer");
        });
    }

    [Fact]
    public async Task a_database_that_refuses_is_said_in_the_files_without_its_connection_string()
    {
        var capture = await aFailureOnceTheDatabase(() =>
        {
            _app.Proxy.Become(DatabaseProxy.Mode.HangUp);
            return Task.CompletedTask;
        }, Guid.NewGuid());

        capture.Record.Error.ShouldBeNull();
        capture.Read("event-stores.json").Rows("stores")[0].Lines("problems").ShouldContain(x => x.Contains(nameof(NpgsqlException)));
        capture.Read("messages.json").Rows("stores")[0].Lines("problems").ShouldContain(x => x.Contains(nameof(NpgsqlException)));

        var text = capture.AllText();
        text.ShouldNotContain("password", Case.Insensitive);
        text.ShouldNotContain($"={_password}", Case.Insensitive);
    }

    [Fact]
    public async Task a_missing_table_costs_only_what_was_in_it()
    {
        var capture = await aFailureOnceTheDatabase(_app.DropTablesAsync, Guid.NewGuid());

        capture.Record.Error.ShouldBeNull();
        capture.Files.ShouldBe(["parcels.event-stores.json", "parcels.messages.json", "parcels.nodes.json"]);
        capture.Read("messages.json").Rows("stores")[0].Lines("problems").ShouldContain(x => x.Contains("does not exist"));
    }
}
