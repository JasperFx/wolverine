using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
///     GH-6620. <c>[Entity]</c> infers <c>Required</c> from the parameter's nullability, as <c>[WriteModel]</c> does:
///     <c>Widget6620? widget</c> is not required, so the handler runs with a null, and <c>Widget6620 widget</c> is. An
///     explicit <c>Required</c> always wins, and an attribute that says what a miss should do reads as required. No
///     store is registered, so the entities load from the in-memory provider.
/// </summary>
public class entity_required_from_nullability_6620 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(EntityNullability6620Handlers));
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<string?> invoke(object message, Guid id)
    {
        await _host.InvokeAsync(message);
        return EntityNullability6620Handlers.Handled.TryGetValue(id, out var outcome) ? outcome : null;
    }

    [Fact]
    public async Task a_nullable_entity_that_is_missing_reaches_the_handler_as_null()
    {
        var id = Guid.NewGuid();
        (await invoke(new TouchNullableWidget6620(id), id)).ShouldBe("null");
    }

    [Fact]
    public async Task a_nullable_entity_that_exists_reaches_the_handler()
    {
        var id = Guid.NewGuid();
        _host.Services.GetRequiredService<InMemorySagaPersistor>().Store(new Widget6620 { Id = id, Name = "Gear" });

        (await invoke(new TouchNullableWidget6620(id), id)).ShouldBe("Gear");
    }

    [Fact]
    public async Task a_non_nullable_entity_that_is_missing_stops_the_handler()
    {
        var id = Guid.NewGuid();
        (await invoke(new TouchRequiredWidget6620(id), id)).ShouldBeNull();
    }

    [Fact]
    public async Task an_explicit_required_true_on_a_nullable_entity_wins()
    {
        var id = Guid.NewGuid();
        (await invoke(new TouchExplicitlyRequiredWidget6620(id), id)).ShouldBeNull();
    }

    [Fact]
    public async Task an_explicit_required_false_on_a_non_nullable_entity_wins()
    {
        var id = Guid.NewGuid();
        (await invoke(new TouchExplicitlyOptionalWidget6620(id), id)).ShouldBe("null");
    }

    [Fact]
    public async Task saying_what_a_miss_does_on_a_nullable_entity_reads_as_required()
    {
        var id = Guid.NewGuid();
        (await invoke(new TouchWidgetWithMissingMessage6620(id), id)).ShouldBeNull();
    }

    private static ParameterInfo widgetParameter(string method)
        => typeof(EntityNullability6620Handlers).GetMethods().Single(x => x.Name == method).GetParameters()[1];

    [Fact]
    public void required_reads_true_until_the_attribute_is_applied_to_a_parameter()
    {
        // The default of the property itself is unchanged, so nothing reading it before code generation sees a flip
        new EntityAttribute().Required.ShouldBeTrue();
        widgetParameter(nameof(EntityNullability6620Handlers.HandleNullable))
            .GetCustomAttribute<EntityAttribute>()!.Required.ShouldBeTrue();
    }
}

public class Widget6620
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public record TouchNullableWidget6620(Guid Id);

public record TouchRequiredWidget6620(Guid Id);

public record TouchExplicitlyRequiredWidget6620(Guid Id);

public record TouchExplicitlyOptionalWidget6620(Guid Id);

public record TouchWidgetWithMissingMessage6620(Guid Id);

[WolverineIgnore]
public static class EntityNullability6620Handlers
{
    public static readonly ConcurrentDictionary<Guid, string> Handled = new();

    [WolverineHandler]
    public static void HandleNullable(TouchNullableWidget6620 command, [Entity] Widget6620? widget)
        => Handled[command.Id] = widget?.Name ?? "null";

    [WolverineHandler]
    public static void HandleRequired(TouchRequiredWidget6620 command, [Entity] Widget6620 widget)
        => Handled[command.Id] = widget.Name;

    [WolverineHandler]
    public static void HandleExplicitlyRequired(TouchExplicitlyRequiredWidget6620 command,
        [Entity(Required = true)] Widget6620? widget)
        => Handled[command.Id] = widget?.Name ?? "null";

    [WolverineHandler]
    public static void HandleExplicitlyOptional(TouchExplicitlyOptionalWidget6620 command,
        [Entity(Required = false)] Widget6620 widget)
        => Handled[command.Id] = widget?.Name ?? "null";

    [WolverineHandler]
    public static void HandleWithMissingMessage(TouchWidgetWithMissingMessage6620 command,
        [Entity(MissingMessage = "No such widget")] Widget6620? widget)
        => Handled[command.Id] = widget?.Name ?? "null";
}
