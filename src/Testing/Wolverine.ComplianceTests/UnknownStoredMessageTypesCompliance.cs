using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Spectre.Console;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
///     GH-5671. Every message store counts its stored messages by type name, and Wolverine reports the ones no handler or
///     message type alias recognises: in <c>describe</c>, through <c>FindUnknownStoredMessageTypesAsync()</c>, and at
///     startup when <see cref="DurabilitySettings.WarnAboutUnknownStoredMessageTypes" /> is on
/// </summary>
public abstract class UnknownStoredMessageTypesCompliance : IAsyncLifetime
{
    // What renamed message types leave behind: their old names, which nothing in this application claims any more
    public const string RenamedCommand = "Orders.Messages.ShipOrder";
    public const string RenamedTimeout = "Orders.Messages.OrderTimeout";
    public const string RenamedAndFinished = "Orders.Messages.OrderShipped";

    private readonly RecordingLoggerProvider _logs = new();
    private IHost _host = null!;

    /// <summary>
    ///     Configure the message store under test. Called for every host a specification builds, all of which must
    ///     share one database
    /// </summary>
    protected abstract void configureStorage(WolverineOptions opts);

    /// <summary>
    ///     Runs once before the first host is built, to provision or clear a database
    /// </summary>
    protected virtual Task beforeEachAsync() => Task.CompletedTask;

    protected IMessageStore theStore => _host.Services.GetRequiredService<IWolverineRuntime>().Storage;

    public async ValueTask InitializeAsync()
    {
        await beforeEachAsync();

        _host = await buildHostAsync(warnAtStartup: false);
        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<IHost> buildHostAsync(bool warnAtStartup)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(_logs))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing recovers or runs the seeded messages, so they stay where the specification put them
                opts.Durability.DurabilityAgentEnabled = false;

                opts.Durability.WarnAboutUnknownStoredMessageTypes = warnAtStartup;

                opts.Discovery.DisableConventionalDiscovery().IncludeType<KnownStoredMessageHandler>();

                configureStorage(opts);

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    private static string knownType => typeof(KnownStoredMessage).ToMessageTypeName();

    private static Envelope incoming(string messageType)
    {
        var envelope = ObjectMother.Envelope();
        envelope.MessageType = messageType;
        envelope.Status = EnvelopeStatus.Incoming;
        return envelope;
    }

    private static Envelope scheduled(string messageType)
    {
        var envelope = incoming(messageType);
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddDays(1);
        envelope.OwnerId = TransportConstants.AnyNode;
        return envelope;
    }

    private async Task seedKnownMessagesAsync()
    {
        await theStore.Inbox.StoreIncomingAsync([incoming(knownType), incoming(knownType), scheduled(knownType)]);

        var deadLetter = incoming(knownType);
        await theStore.Inbox.StoreIncomingAsync(deadLetter);
        await theStore.Inbox.MoveToDeadLetterStorageAsync(deadLetter, new InvalidOperationException("Boom"));
    }

    private async Task seedRenamedMessagesAsync()
    {
        await theStore.Inbox.StoreIncomingAsync([
            incoming(RenamedCommand), incoming(RenamedCommand),
            scheduled(RenamedTimeout), scheduled(RenamedTimeout), scheduled(RenamedTimeout)
        ]);

        var deadLetter = incoming(RenamedTimeout);
        await theStore.Inbox.StoreIncomingAsync(deadLetter);
        await theStore.Inbox.MoveToDeadLetterStorageAsync(deadLetter, new InvalidOperationException("Boom"));

        // Handled messages are finished with, so their type no longer matters
        var handled = incoming(RenamedAndFinished);
        await theStore.Inbox.StoreIncomingAsync(handled);
        await theStore.Inbox.MarkIncomingEnvelopeAsHandledAsync(handled);
    }

    [Fact]
    public async Task reports_each_unknown_type_with_its_count_and_location()
    {
        await seedKnownMessagesAsync();
        await seedRenamedMessagesAsync();

        var report = await _host.FindUnknownStoredMessageTypesAsync(token: TestContext.Current.CancellationToken);

        report.Failures.ShouldBeEmpty();
        report.UncheckedStores.ShouldBeEmpty();
        report.HasUnknownTypes.ShouldBeTrue();

        // Ordered by store, type name and location
        report.UnknownTypes.Select(x => (x.MessageType, x.Location, x.Count)).ShouldBe([
            (RenamedTimeout, StoredMessageLocation.Scheduled, 3L),
            (RenamedTimeout, StoredMessageLocation.DeadLetter, 1L),
            (RenamedCommand, StoredMessageLocation.Incoming, 2L)
        ]);

        report.UnknownTypes.ShouldAllBe(x => x.StoreUri == theStore.Uri);
    }

    [Fact]
    public async Task reports_nothing_when_every_stored_type_is_known()
    {
        await seedKnownMessagesAsync();

        var report = await _host.FindUnknownStoredMessageTypesAsync(token: TestContext.Current.CancellationToken);

        report.Failures.ShouldBeEmpty();
        report.UncheckedStores.ShouldBeEmpty();
        report.HasUnknownTypes.ShouldBeFalse();
    }

    [Fact]
    public async Task describe_shows_the_unknown_types()
    {
        await seedKnownMessagesAsync();
        await seedRenamedMessagesAsync();

        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer), Interactive = InteractionSupport.No, Ansi = AnsiSupport.No
        });
        console.Profile.Width = 300;

        (await new WolverineSystemPart(_host.GetRuntime()).WriteUnknownStoredMessageTypesAsync(console)).ShouldBeTrue();

        var text = writer.ToString();
        text.ShouldContain("Stored Messages With Unknown Message Types");
        text.ShouldContain(RenamedCommand);
        text.ShouldContain(RenamedTimeout);
        text.ShouldNotContain(RenamedAndFinished);
        text.ShouldNotContain(knownType);
    }

    [Fact]
    public void does_not_check_at_startup_by_default()
    {
        _host.GetRuntime().UnknownStoredMessageTypeCheck.ShouldBeNull();
    }

    [Fact]
    public async Task warns_at_startup_when_turned_on()
    {
        await seedKnownMessagesAsync();
        await seedRenamedMessagesAsync();

        await _host.StopAsync();
        _host.Dispose();

        _host = await buildHostAsync(warnAtStartup: true);

        var check = _host.GetRuntime().UnknownStoredMessageTypeCheck;
        (check != null).ShouldBeTrue();
        await check!.WaitAsync(60.Seconds());

        var warning = _logs.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain($"'{RenamedCommand}': 2 incoming in store");
        warning.ShouldContain($"'{RenamedTimeout}': 3 scheduled, 1 dead letter in store");
        warning.ShouldContain(UnknownStoredMessageTypeReport.AliasDocumentationUrl);
        warning.ShouldNotContain(RenamedAndFinished);
        warning.ShouldNotContain(knownType);
    }

    [Fact]
    public async Task does_not_warn_at_startup_when_every_stored_type_is_known()
    {
        await seedKnownMessagesAsync();

        await _host.StopAsync();
        _host.Dispose();

        _host = await buildHostAsync(warnAtStartup: true);
        await _host.GetRuntime().UnknownStoredMessageTypeCheck!.WaitAsync(60.Seconds());

        _logs.Warnings.ShouldBeEmpty();
    }

    private class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyList<string> Warnings => _warnings
            .Where(x => x.Contains("no handler or message type alias recognises") ||
                        x.Contains("for stored messages whose message type name"))
            .ToArray();

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) _warnings.Enqueue(formatter(state, exception));
        }
    }
}

public record KnownStoredMessage;

public class KnownStoredMessageHandler
{
    public static void Handle(KnownStoredMessage message)
    {
    }
}
