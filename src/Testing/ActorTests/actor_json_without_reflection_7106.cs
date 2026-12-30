using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Serialization;
using Wolverine.Tracking;
using Wolverine.Util;

namespace ActorTests;

/// <summary>
///     GH-7106. Reminders in an application with reflection-based System.Text.Json off, as every Native AOT publish has it,
///     and the JSON metadata of Wolverine.Actors' own messages. The switch is for a whole process, so these tests use the
///     testing hook; Wolverine.AotSmoke.Saga does the same with the real switch, in a native binary
/// </summary>
public class actor_json_without_reflection_7106 : IAsyncLifetime
{
    private const string Schema = "actors_7106";

    // Exactly what Wolverine 7.4 stores for the message below: C# property names, an enum as its number, and
    // System.Text.Json's default escaping. KettleJsonContext and the application's serializer say otherwise on every count
    private const string StoredBefore =
        """{"KettleId":"5b0f0a4e-0c5e-4f0e-9c42-6d1c3f1d2a11","Degrees":94.5,"Mood":1,"Note":"d\u00E9j\u00E0 \u003Cchaud\u003E \u0026 \u0022pr\u00EAt\u0022","Steps":[{"Name":"boil","Took":"00:01:30"}],"Next":null}""";

    private static readonly Guid theKettle = Guid.Parse("5b0f0a4e-0c5e-4f0e-9c42-6d1c3f1d2a11");

    private static KettleIsWarm warm(Guid id) => new(id, 94.5, KettleMood.Whistling, "déjà <chaud> & \"prêt\"",
        [new KettleStep("boil", 90.Seconds())], null);

    private static readonly PostgresqlActors Backend = new();
    private readonly List<IHost> _hosts = [];

    public ValueTask InitializeAsync() => new(Backend.DropSchemasAsync(Schema, $"{Schema}_queues"));

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) await stopAsync(host);
    }

    private async Task stopAsync(IHost host)
    {
        await host.StopAsync();
        host.Dispose();
    }

    private async Task<IHost> startAsync(Action<ActorOptions>? configureActors = null,
        Action<WolverineOptions>? before = null, Action<WolverineOptions>? after = null)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Kettle>();
                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<Kettle>();

                before?.Invoke(opts);
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "kettles", 2));
                    configureActors?.Invoke(actors);
                });
                after?.Invoke(opts);
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static void useTheKettleContext(WolverineOptions opts) => opts.UseSystemTextJsonForSerialization(
        KettleJsonContext.Default, json => json.Converters.Add(new JsonStringEnumConverter()));

    private static ActorReminderBodies bodiesWithoutReflection()
    {
        var options = new WolverineOptions();
        useTheKettleContext(options);
        return ActorReminderBodies.For(new ActorOptions(options) { ReflectionBasedJsonIsOffForTesting = true });
    }

    [Fact]
    public void a_reminder_is_stored_as_it_always_was()
    {
        // What an earlier version runs, for the row this version writes and for the row it wrote itself
        JsonSerializer.Serialize<object>(warm(theKettle)).ShouldBe(StoredBefore);

        ActorReminderBodies.Default.Write(warm(theKettle)).ShouldBe(StoredBefore);
        bodiesWithoutReflection().Write(warm(theKettle)).ShouldBe(StoredBefore);
    }

    [Fact]
    public void a_reminder_stored_by_an_earlier_version_is_read()
    {
        ActorReminderBodies.Default.Read(StoredBefore, typeof(KettleIsWarm)).ShouldBeEquivalentTo(warm(theKettle));
        bodiesWithoutReflection().Read(StoredBefore, typeof(KettleIsWarm)).ShouldBeEquivalentTo(warm(theKettle));
    }

    // UseStringEnumConverter puts the names of enums in the metadata of the context itself, where its other settings are not
    [Fact]
    public void enums_are_stored_as_they_always_were_wherever_they_are()
    {
        var message = new KettleMoods(theKettle, KettleMood.Whistling, null, [KettleMood.Quiet, KettleMood.Whistling],
            new() { [KettleFuel.Gas] = 3 }, (KettleMood)7, KettleParts.Lid | KettleParts.Whistle, KettleColour.Red,
            KettleMood.Whistling);

        var before = JsonSerializer.Serialize<object>(message);
        before.ShouldBe(
            """{"KettleId":"5b0f0a4e-0c5e-4f0e-9c42-6d1c3f1d2a11","Now":1,"Then":null,"Each":[0,1],"Counts":{"Gas":3},"Unnamed":7,"Parts":9223372036854775809,"Colour":"Red","Named":"Whistling"}""");

        var bodies = bodiesWithoutReflection();
        bodies.Write(message).ShouldBe(before);
        bodies.Read(before, typeof(KettleMoods)).ShouldBeEquivalentTo(message);

        var then = message with { Then = KettleMood.Quiet };
        bodies.Write(then).ShouldBe(before.Replace("\"Then\":null", "\"Then\":0"));
        bodies.Read(bodies.Write(then), typeof(KettleMoods)).ShouldBeEquivalentTo(then);
    }

    [Fact]
    public void an_enum_that_is_a_value_and_a_key_of_one_message_is_written_and_read()
    {
        var message = new KettleHistory(KettleMood.Whistling, new() { [KettleMood.Quiet] = 2 });
        var bodies = bodiesWithoutReflection();

        bodies.Read(bodies.Write(message), typeof(KettleHistory)).ShouldBeEquivalentTo(message);
        bodies.Read(JsonSerializer.Serialize(message), typeof(KettleHistory)).ShouldBeEquivalentTo(message);
    }

    // Guards the ones above: with reflection off, nothing but the application's own metadata is used
    [Fact]
    public void a_message_the_application_has_no_metadata_for_is_refused_by_name()
    {
        var bodies = bodiesWithoutReflection();

        Should.Throw<NotSupportedException>(() => bodies.Write(new KettleNobodyListed("x")))
            .Message.ShouldContain(nameof(KettleNobodyListed));
        Should.Throw<NotSupportedException>(() => bodies.Read("{}", typeof(KettleNobodyListed)))
            .Message.ShouldContain(nameof(KettleNobodyListed));
    }

    // A rolling upgrade, or a native node next to one that is not: the node that delivers a reminder is not the one that
    // stored it. A node with reflection is what every node was before
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task a_reminder_stored_by_one_node_is_delivered_by_another(bool writerHasReflectionOff,
        bool readerHasReflectionOff)
    {
        var id = Guid.NewGuid();
        var writer = await startAsync(actors =>
        {
            actors.ReflectionBasedJsonIsOffForTesting = writerHasReflectionOff;
            actors.ReminderPollingTime = 1.Hours();
        }, useTheKettleContext);

        await writer.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new FillKettle(id));
        await writer.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new BoilKettle(id));

        var stored = (await writer.Services.GetRequiredService<IActorRegistry>()
            .RemindersAsync(ActorIdentity.UriFor("kettle", id), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        stored.Body.ShouldBe(StoredBefore.Replace(theKettle.ToString(), id.ToString()));

        _hosts.Remove(writer);
        await stopAsync(writer);
        Kettle.Heard.ContainsKey(id).ShouldBeFalse();

        await startAsync(actors =>
        {
            actors.ReflectionBasedJsonIsOffForTesting = readerHasReflectionOff;
            actors.ReminderPollingTime = 50.Milliseconds();
        }, useTheKettleContext);

        await Poll.UntilAsync(() => Kettle.Heard.ContainsKey(id), 15.Seconds());
        Kettle.Heard[id].ShouldBeEquivalentTo(warm(id));
    }

    // The startup check asks the application's context for every message a slot can receive
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_application_does_not_list_the_packages_own_messages(bool serializerIsSetFirst)
    {
        void configure(WolverineOptions opts)
        {
            opts.AssertJsonTypeInfoInAnyModeForTesting = true;
            useTheKettleContext(opts);
        }

        var host = await startAsync(before: serializerIsSetFirst ? configure : null,
            after: serializerIsSetFirst ? null : configure);

        var json = jsonOf(host.GetRuntime().Options);
        json.GetTypeInfo(typeof(StopActor)).OriginatingResolver.ShouldBe(ActorsJsonContext.Default);
        json.GetTypeInfo(typeof(FillKettle)).OriginatingResolver.ShouldBe(KettleJsonContext.Default);
    }

    [Fact]
    public async Task an_application_that_lists_them_itself_is_still_asked_first()
    {
        var host = await startAsync(before: opts =>
        {
            opts.AssertJsonTypeInfoInAnyModeForTesting = true;
            opts.UseSystemTextJsonForSerialization(KettleWithActorMessagesJsonContext.Default);
        });

        var json = jsonOf(host.GetRuntime().Options);
        foreach (var type in new[] { typeof(StopActor), typeof(PassivateActor), typeof(ControlActorReminder) })
        {
            json.GetTypeInfo(type).OriginatingResolver.ShouldBe(KettleWithActorMessagesJsonContext.Default);
        }
    }

    [Fact]
    public void options_that_can_no_longer_be_changed_are_left_alone()
    {
        var options = new WolverineOptions();
        useTheKettleContext(options);
        jsonOf(options).MakeReadOnly();

        ActorsJsonContext.AppendTo(options);

        jsonOf(options).TypeInfoResolver.ShouldBe(KettleJsonContext.Default);
    }

    // The default: a resolver that knows only the package's messages would take the place of reflection
    [Fact]
    public async Task an_application_with_no_resolver_keeps_using_reflection()
    {
        var id = Guid.NewGuid();
        var host = await startAsync();

        await host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new FillKettle(id));

        jsonOf(host.GetRuntime().Options).GetTypeInfo(typeof(StopActor)).OriginatingResolver
            .ShouldNotBe(ActorsJsonContext.Default);
    }

    // A message added to the package later has to be added to its context too
    [Fact]
    public void the_packages_context_knows_every_message_the_package_sends()
    {
        var controls = typeof(ActorControlHandler).GetMethods().Where(x => x.DeclaringType == typeof(ActorControlHandler) && !x.IsSpecialName)
            .Select(x => x.GetParameters().FirstOrDefault()?.ParameterType).OfType<Type>();
        var agentCommands = typeof(ActorControlHandler).Assembly.GetTypes()
            .Where(x => x is { IsAbstract: false, IsInterface: false } && x.CanBeCastTo<IAgentCommand>());

        var messages = controls.Concat(agentCommands).Distinct().ToArray();
        messages.ShouldContain(typeof(StopActor));
        messages.ShouldContain(typeof(QueryActorProgress));

        messages.Where(x => ActorsJsonContext.Default.GetTypeInfo(x) == null).Select(x => x.Name).ShouldBeEmpty();
    }

    private static JsonSerializerOptions jsonOf(WolverineOptions options) =>
        options.DefaultSerializer.ShouldBeOfType<SystemTextJsonSerializer>().Options;
}

public enum KettleMood
{
    Quiet,
    Whistling
}

[Flags]
public enum KettleParts : ulong
{
    Lid = 1,
    Whistle = 1UL << 63
}

public enum KettleFuel
{
    Wood,
    Gas
}

public record KettleHistory(KettleMood Now, Dictionary<KettleMood, int> Times);

// Its own type says it is stored by name, and that is kept
[JsonConverter(typeof(JsonStringEnumConverter<KettleColour>))]
public enum KettleColour
{
    Black,
    Red
}

public record KettleMoods(Guid KettleId, KettleMood Now, KettleMood? Then, List<KettleMood> Each,
    Dictionary<KettleFuel, int> Counts, KettleMood Unnamed, KettleParts Parts, KettleColour Colour,
    [property: JsonConverter(typeof(JsonStringEnumConverter<KettleMood>))] KettleMood Named);

public record KettleStep(string Name, TimeSpan Took);

public record FillKettle([property: SagaIdentity] Guid KettleId);

public record BoilKettle([property: SagaIdentity] Guid KettleId);

public record KettleIsWarm([property: SagaIdentity] Guid KettleId, double Degrees, KettleMood Mood, string Note,
    List<KettleStep> Steps, string? Next);

public record KettleNobodyListed(string Name);

[WolverineIgnore]
[Actor("kettle")]
public class Kettle : Actor
{
    public static readonly ConcurrentDictionary<Guid, KettleIsWarm> Heard = new();

    public Guid Id { get; set; }

    public static Kettle Start(FillKettle command) => new() { Id = command.KettleId };

    public void Handle(BoilKettle command, TimeProvider time) => ScheduleReminder("warm",
        new KettleIsWarm(command.KettleId, 94.5, KettleMood.Whistling, "déjà <chaud> & \"prêt\"",
            [new KettleStep("boil", 90.Seconds())], null), time.GetUtcNow());

    public void Handle(KettleIsWarm message) => Heard[message.KettleId] = message;
}

// Its own naming policy and enum converter are for the application's messages, not for a stored reminder
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(FillKettle))]
[JsonSerializable(typeof(BoilKettle))]
[JsonSerializable(typeof(KettleIsWarm))]
[JsonSerializable(typeof(KettleMoods))]
[JsonSerializable(typeof(KettleHistory))]
internal partial class KettleJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(FillKettle))]
[JsonSerializable(typeof(BoilKettle))]
[JsonSerializable(typeof(KettleIsWarm))]
[JsonSerializable(typeof(StopActor))]
[JsonSerializable(typeof(PassivateActor))]
[JsonSerializable(typeof(PauseActor))]
[JsonSerializable(typeof(ResumeActor))]
[JsonSerializable(typeof(CancelActorStep))]
[JsonSerializable(typeof(ControlActorReminder))]
[JsonSerializable(typeof(PurgeActorTenant))]
internal partial class KettleWithActorMessagesJsonContext : JsonSerializerContext;
