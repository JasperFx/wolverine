using JasperFx.Events.EventModeling;
using Bobcat.EventModel;

namespace Wolverine.Bobcat.EventModel;

/// <summary>
/// What the application's own compiled <c>EventModelDefinition</c>s declare that the board import may not: the
/// members a shape marks <c>.Identity()</c>, and the aggregates a slice decides against without starting
/// (<c>.Against&lt;T&gt;()</c>), and the kind each slice is triggered by. <c>write-specs</c> reads the board, so these
/// are how a reviewed definition reaches the specifications it writes (GH-6075, GH-6077, GH-6085).
/// </summary>
internal sealed class CodeDeclarations
{
    public static readonly CodeDeclarations None = new([]);

    private readonly Dictionary<string, List<string>> _identities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Starts, List<string> Against)> _slices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TriggerKind> _triggers = new(StringComparer.Ordinal);

    public CodeDeclarations(IEnumerable<EventModelDescriptor> models)
    {
        foreach (var model in models)
        {
            foreach (var shape in model.Shapes)
            {
                var typeName = CSharpModelWriter.Identifiers.Sanitize(shape.Type.Name);
                foreach (var field in shape.Fields.Where(x => x.Identity))
                {
                    if (!_identities.TryGetValue(typeName, out var members)) _identities[typeName] = members = [];
                    var member = CSharpModelWriter.Identifiers.Sanitize(field.Name);
                    if (!members.Contains(member)) members.Add(member);
                }
            }

            foreach (var slice in model.Slices)
            {
                if (slice.TriggerKind is { } trigger)
                {
                    _triggers.TryAdd(slice.Name, trigger);
                    if (slice.CommandType is { } triggered) _triggers.TryAdd(CSharpModelWriter.Identifiers.Sanitize(triggered.Name), trigger);
                }

                var against = slice.AggregateTypes.Select(x => CSharpModelWriter.Identifiers.Sanitize(x.Name)).Where(x => x.Length > 0).ToList();
                if (slice.StartsStream is null && against.Count == 0) continue;

                var declared = (Starts: slice.StartsStream is not null, Against: against);
                _slices.TryAdd(slice.Name, declared);
                if (slice.CommandType is { } command) _slices.TryAdd(CSharpModelWriter.Identifiers.Sanitize(command.Name), declared);
            }
        }
    }

    /// <summary>The members the definition marks <c>.Identity()</c> on a type, in declaration order; empty when none.</summary>
    public IReadOnlyList<string> IdentitiesOf(string typeName) => _identities.GetValueOrDefault(typeName) ?? [];

    /// <summary>
    /// How the definition places a slice, by its name or its command's: whether it starts a stream, and the
    /// aggregates it decides against. Null when no definition says.
    /// </summary>
    public (bool Starts, IReadOnlyList<string> Against)? SliceStreams(string slice, string? command)
        => _slices.TryGetValue(slice, out var byName) ? (byName.Starts, byName.Against)
            : command is not null && _slices.TryGetValue(command, out var byCommand) ? (byCommand.Starts, byCommand.Against)
            : null;

    /// <summary>
    /// GH-6085: the kind the definition says triggers a slice, by its name or its command's: what <c>scaffold</c> writes
    /// the slice as, so the act agrees with it after the trigger is reviewed (<c>Human</c> to <c>Http</c>). Null when no
    /// definition says.
    /// </summary>
    public TriggerKind? TriggerOf(string slice, string? command)
        => _triggers.TryGetValue(slice, out var byName) ? byName
            : command is not null && _triggers.TryGetValue(command, out var byCommand) ? byCommand
            : null;
}
