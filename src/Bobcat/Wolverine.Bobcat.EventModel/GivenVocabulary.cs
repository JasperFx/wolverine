using System.Text;
using Bobcat.EventModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Wolverine.Bobcat.EventModel;

/// <summary>
/// GH-6685. The spec project's shared Given vocabulary: one static class per aggregate, <c>Givens/{Aggregate}Events.cs</c>,
/// with one factory per event its stream holds, keyed by the stream's id and returning a partial event --
/// <c>public static Specified&lt;BoxOpened&gt; Opened(Guid box)</c>. The specifications bring each class in with
/// <c>global using static</c> and arrange with <c>GivenEvents&lt;Box&gt;(theBox, Opened(theBox))</c> instead of repeating
/// <c>Specify&lt;BoxOpened&gt;().With(...)</c> in every class. The <c>GivenEvents</c> call itself stays in the
/// specification, so the Event Model still sees what it arranges.
/// </summary>
/// <remarks>
/// <para>
/// <b>Written once, extended on re-runs.</b> The classes already in the spec project's <c>Givens</c> folder are read
/// first (<see cref="Read"/>): an event with a factory there is arranged through it, under the name the developer gave
/// it, and only the events that have none get a new factory, appended to the class.
/// </para>
/// <para>
/// <b>A factory's name never clashes</b>, because <c>using static</c> makes it a simple name beside the application's
/// types and the specification base class's members: the aggregate's name comes off the front of the event's
/// (<c>BoxOpened</c> -&gt; <c>Opened</c>); an event that does not start with it puts its participle first
/// (<c>MealPacked</c> -&gt; <c>PackedMeal</c>, <c>ItemPutInBasket</c> -&gt; <c>PutItemInBasket</c>), as the event's own name is
/// the type's, and one with no participle gets <c>Event</c> after it. A name still taken -- by a type, a
/// member of the base class, or another aggregate's factory, which would make the call ambiguous -- gets the aggregate's
/// name after it, else before it, then a number.
/// </para>
/// </remarks>
internal sealed class GivenVocabulary
{
    /// <summary>The spec project folder, and the namespace segment, the classes are written in.</summary>
    public const string Folder = "Givens";

    private static readonly CSharpParseOptions parse = new(LanguageVersion.Preview);

    // What the specification base classes (WolverineSpec, WolverineHttpSpec, CritterStackSpec) declare: a simple name in a
    // specification binds to one of them before any using static, so no factory may have it. Every name that starts
    // with Given, When or Then is reserved too
    private static readonly HashSet<string> BaseMembers = new(StringComparer.Ordinal)
    {
        "Specify", "Expect", "Host", "Services", "Scenario", "Store", "In", "WhileActing", "ResetAsync", "ForTenant", "Tenant",
        "InitializeAsync", "DisposeAsync", "Dispose", "Equals", "GetHashCode", "GetType", "ToString", "MemberwiseClone",
        "Finalize", "ReferenceEquals", "Response", "Alba", "Activity", "Report", "Clock", "Time", "Now", "AlsoTrack", "Tagged", "Verify",
        "HttpScenario", "AlbaHost", "LastResponse", "Timeout", "EventuallyTimeout", "IncludeExternalTransports", "LastAct",
        "ActCorrelationId", "DeadLettersFailTheAct", "EventStore", "UnspecifiedValues", "ProjectionTimeout"
    };

    // The words a step of the specification vocabulary, or a member reading what an act did, starts with
    private static readonly string[] ReservedPrefixes = ["Given", "When", "Then", "The", "While", "After"];

    // Past participles that do not end in -ed, which an event's name is usually built around (ItemPutInBasket)
    private static readonly HashSet<string> IrregularParticiples = new(StringComparer.Ordinal)
    {
        "Put", "Sent", "Paid", "Sold", "Made", "Built", "Held", "Lost", "Won", "Shown", "Done", "Taken", "Written", "Read", "Set", "Cut",
        "Begun", "Chosen", "Frozen", "Hidden", "Drawn", "Withdrawn", "Thrown", "Bought", "Brought", "Caught", "Taught", "Kept", "Left",
        "Met", "Spent", "Split", "Shut", "Run", "Given", "Forgotten", "Broken", "Spoken", "Stolen", "Woken", "Undone", "Rebuilt", "Resent",
        "Reset", "Resold", "Rewritten", "Overpaid", "Underpaid", "Prepaid", "Upheld", "Mislaid", "Laid", "Found", "Bound", "Wound", "Struck"
    };

    private readonly Dictionary<string, Existing> _existing;
    private readonly Dictionary<string, Aggregate> _aggregates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _taken;
    private readonly List<Existing> _usedExisting = [];

    // GH-6685: the classes already in the Givens folder, by name, with their namespace and the file each is in (relative to
    // the spec project), so a new factory goes into the class where the developer keeps it
    private readonly Dictionary<string, (string Namespace, string File)> _classes;

    private GivenVocabulary(Dictionary<string, Existing> existing, HashSet<string> taken, Dictionary<string, (string Namespace, string File)>? classes = null)
    {
        _existing = existing;
        _taken = taken;
        _classes = classes ?? new Dictionary<string, (string Namespace, string File)>(StringComparer.Ordinal);
    }

    /// <summary>A factory a specification calls: its name, and whether it takes the stream's id.</summary>
    public sealed record Factory(string Name, bool TakesKey);

    /// <summary>A factory the spec project already has, by the event it returns.</summary>
    private sealed record Existing(string Namespace, string Class, string Method, bool TakesKey);

    private sealed record Planned(string Event, string Method, string? Member, string? MemberType);

    private sealed class Aggregate(string name)
    {
        public string Name { get; } = name;
        public string ClassName => Name + "Events";
        public bool Used { get; set; }
        public List<Planned> Factories { get; } = [];
    }

    /// <summary>No vocabulary on disk: every factory is new.</summary>
    public static GivenVocabulary Empty(IEnumerable<string> typeNames) => new([], typeNames.ToHashSet(StringComparer.Ordinal));

    /// <summary>
    /// The factories the spec project's <c>Givens</c> folder already has, each by the event type it returns, and the
    /// names a new factory may not take: <paramref name="typeNames"/>, every type the specifications may name, and every
    /// factory already written.
    /// </summary>
    public static GivenVocabulary Read(string? specsDirectory, IEnumerable<string> typeNames)
    {
        var taken = typeNames.ToHashSet(StringComparer.Ordinal);
        var existing = new Dictionary<string, Existing>(StringComparer.Ordinal);
        var classes = new Dictionary<string, (string Namespace, string File)>(StringComparer.Ordinal);

        var folder = specsDirectory is { Length: > 0 } ? Path.Combine(specsDirectory, Folder) : null;
        if (folder is null || !Directory.Exists(folder)) return new GivenVocabulary(existing, taken, classes);

        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file), parse).GetCompilationUnitRoot();
            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var ns = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(x => x.Name.ToString()));
                classes.TryAdd(type.Identifier.ValueText, (ns, Path.GetRelativePath(specsDirectory!, file).Replace('\\', '/')));
                foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
                {
                    var name = method.Identifier.ValueText;
                    taken.Add(name);

                    if (!method.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                    if (method.ReturnType is not GenericNameSyntax { Identifier.ValueText: "Specified", TypeArgumentList.Arguments.Count: 1 } returned) continue;

                    var @event = returned.TypeArgumentList.Arguments[0].ToString().Split('.').Last();
                    existing.TryAdd(@event, new Existing(ns, type.Identifier.ValueText, name, method.ParameterList.Parameters.Count > 0));
                }
            }
        }

        return new GivenVocabulary(existing, taken, classes);
    }

    /// <summary>
    /// The factory a specification arranges <paramref name="event"/> on <paramref name="aggregate"/>'s stream with: the
    /// one the spec project has, else a new one, keyed by <paramref name="identity"/> -- the member that holds the stream's
    /// id, and its type -- when the event has one.
    /// </summary>
    public Factory For(string aggregate, string @event, (string Member, string Type)? identity)
    {
        var holder = aggregateOf(aggregate);
        holder.Used = true;

        if (_existing.TryGetValue(@event, out var existing))
        {
            if (!_usedExisting.Contains(existing)) _usedExisting.Add(existing);
            return new Factory(existing.Method, existing.TakesKey);
        }

        var planned = declare(holder, @event, identity);
        return new Factory(planned.Method, planned.Member is not null);
    }

    /// <summary>Names no new factory may take: the types a specification may name.</summary>
    public void Reserve(IEnumerable<string> names)
    {
        foreach (var name in names) _taken.Add(name);
    }

    /// <summary>
    /// GH-6714. One more event of a DCB model, on no aggregate's stream, carrying <paramref name="tag"/>: its factory goes in
    /// the class of that tag type (<c>RoomEvents</c> for <c>RoomNumber</c>), keyed by nothing, since a boundary arranges events
    /// by their tags rather than on one stream. The developer gives it the tag and defaults the specifications share.
    /// </summary>
    public void DeclareTag(string vocabulary, string tag, string @event)
    {
        _tags.TryAdd(vocabulary, tag);
        Declare(vocabulary, @event, null);
    }

    // GH-6714: the classes that are a tag type's vocabulary rather than an aggregate's, with the tag type each is for
    private readonly Dictionary<string, string> _tags = new(StringComparer.Ordinal);

    /// <summary>GH-6714. The tag type each class written for a tag is the vocabulary of, by class name.</summary>
    public IReadOnlyDictionary<string, string> TagClasses
        => _tags.ToDictionary(x => x.Key + "Events", x => x.Value, StringComparer.Ordinal);

    /// <summary>One more event the aggregate's stream holds, so the class has its factory whether or not a specification uses it yet.</summary>
    public void Declare(string aggregate, string @event, (string Member, string Type)? identity)
    {
        if (_existing.ContainsKey(@event)) return;
        declare(aggregateOf(aggregate), @event, identity);
    }

    private Aggregate aggregateOf(string name)
    {
        if (!_aggregates.TryGetValue(name, out var aggregate)) _aggregates[name] = aggregate = new Aggregate(name);
        return aggregate;
    }

    private Planned declare(Aggregate aggregate, string @event, (string Member, string Type)? identity)
    {
        if (aggregate.Factories.FirstOrDefault(x => x.Event == @event) is { } planned) return planned;

        planned = new Planned(@event, nameFor(aggregate.Name, @event), identity?.Member, identity?.Type);
        _taken.Add(planned.Method);
        aggregate.Factories.Add(planned);
        return planned;
    }

    private string nameFor(string aggregate, string @event)
    {
        var candidate = Name(aggregate, @event);
        if (free(candidate)) return candidate;

        var qualified = candidate + aggregate;
        if (free(qualified)) return qualified;

        // A step's name (ThenSealed) stays one with the aggregate's after it, so the aggregate's goes first instead
        var prefixed = aggregate + candidate;
        if (free(prefixed)) return prefixed;

        // An aggregate whose own name reads as a step (WhenSlot) never frees one: "Event" starts no step
        var root = ReservedPrefix(prefixed) ? "Event" + candidate : prefixed;
        for (var i = 2;; i++)
        {
            if (free(root + i)) return root + i;
        }
    }

    private bool free(string name)
        => name.Length > 0 && !_taken.Contains(name) && !IsReserved(name);

    /// <summary>Whether a name is a member of the specification base classes or reads as a step of their vocabulary.</summary>
    internal static bool IsReserved(string name) => BaseMembers.Contains(name) || ReservedPrefix(name);

    /// <summary>Whether a name reads as a step of the specification vocabulary, which every Given, When and Then is.</summary>
    internal static bool ReservedPrefix(string name)
        => ReservedPrefixes.Any(x => name.StartsWith(x, StringComparison.Ordinal) && (name.Length == x.Length || char.IsUpper(name[x.Length])));

    /// <summary>
    /// The factory name an event gets before any clash: the aggregate's name off its front (<c>BoxOpened</c> -&gt;
    /// <c>Opened</c>), else its participle first (<c>MealPacked</c> -&gt; <c>PackedMeal</c>), else <c>Event</c> after it; a
    /// one-word event keeps its name, which then clashes with its type and takes the aggregate's after it.
    /// </summary>
    internal static string Name(string aggregate, string @event)
    {
        if (@event.Length > aggregate.Length && @event.StartsWith(aggregate, StringComparison.Ordinal) && char.IsUpper(@event[aggregate.Length]))
        {
            return @event[aggregate.Length..];
        }

        // The participle first, the rest in order: MealPacked -> PackedMeal, ItemPutInBasket -> PutItemInBasket
        var words = splitWords(@event);
        if (words.Count < 2) return @event;

        var participle = words.FindLastIndex(x => x.Length > 2 && x.EndsWith("ed", StringComparison.Ordinal) || IrregularParticiples.Contains(x));
        if (participle < 0) return @event + "Event";

        return words[participle] + string.Concat(words.Where((_, i) => i != participle));
    }

    private static List<string> splitWords(string name)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var boundary = i > 0 && char.IsUpper(c) && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                                                        || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1])));
            if (boundary && current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }

            current.Append(c);
        }

        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    /// <summary>Every class a specification uses a factory of, fully qualified, for <c>global using static</c>.</summary>
    public IReadOnlyList<string> StaticUsings(string specsNamespace)
    {
        var usings = new List<string>();
        foreach (var aggregate in _aggregates.Values.Where(x => x.Used))
        {
            var ns = _classes.TryGetValue(aggregate.ClassName, out var kept) ? kept.Namespace : $"{specsNamespace}.{Folder}";
            var fresh = aggregate.Factories.Count > 0 ? (ns.Length == 0 ? aggregate.ClassName : $"{ns}.{aggregate.ClassName}") : null;
            if (fresh is not null && !usings.Contains(fresh)) usings.Add(fresh);
        }

        // An existing factory's class, wherever the developer keeps it
        foreach (var existing in _usedExisting)
        {
            var name = existing.Namespace.Length == 0 ? existing.Class : $"{existing.Namespace}.{existing.Class}";
            if (!usings.Contains(name)) usings.Add(name);
        }

        return usings;
    }

    /// <summary>
    /// One file per aggregate a specification arranges and that has a new factory: <c>Givens/{Aggregate}Events.cs</c>,
    /// whole. When the file exists, the writer appends the methods its class lacks (<see cref="SpecMerge.MergeMembers"/>).
    /// </summary>
    public IReadOnlyList<GeneratedFile> Files(string specsNamespace)
    {
        var files = new List<GeneratedFile>();
        foreach (var aggregate in _aggregates.Values.Where(x => x.Used && x.Factories.Count > 0))
        {
            var builder = new StringBuilder();
            builder.Append($"namespace {specsNamespace}.{Folder};\n\n");
            builder.Append("/// <summary>\n");
            if (_tags.TryGetValue(aggregate.Name, out var tag))
            {
                // GH-6714: a DCB model's events are arranged by their tags, on no one stream
                builder.Append($"/// The shared Given vocabulary of the events tagged by {tag}: one partial event per event, which a specification\n");
                builder.Append($"/// extends with .With(...). Give each the {tag} and the defaults the specifications share. The GivenEvents call\n");
                builder.Append("/// stays in the specification, so the Event Model sees it there\n");
            }
            else
            {
                builder.Append($"/// The shared Given vocabulary of the {aggregate.Name} stream: one partial event per event it holds, which a\n");
                builder.Append("/// specification extends with .With(...). The GivenEvents call stays in the specification, so the Event Model sees it there\n");
            }

            builder.Append("/// </summary>\n");
            builder.Append($"public static class {aggregate.ClassName}\n{{\n");

            var parameter = ParameterName(aggregate.Name);
            for (var i = 0; i < aggregate.Factories.Count; i++)
            {
                if (i > 0) builder.Append('\n');
                builder.Append("    ").Append(Method(aggregate.Factories[i], parameter)).Append('\n');
            }

            builder.Append("}\n");
            // Merged into the class where the developer keeps it, whatever its file is called
            var path = _classes.TryGetValue(aggregate.ClassName, out var kept) ? kept.File : $"{Folder}/{aggregate.ClassName}.cs";
            files.Add(new GeneratedFile(path, builder.ToString()));
        }

        return files;
    }

    private static string Method(Planned factory, string parameter)
    {
        var head = $"public static Specified<{factory.Event}> {factory.Method}";
        var body = $"Specifications.Specify<{factory.Event}>()";
        var (signature, expression) = factory.Member is null || factory.MemberType is null
            ? ($"{head}()", body)
            : ($"{head}({factory.MemberType} {parameter})", $"{body}.With(x => x.{factory.Member}, {parameter})");

        var oneLine = $"{signature} => {expression};";
        return oneLine.Length + 4 <= EmlangSpecWriter.MaxLineLength ? oneLine : $"{signature}\n        => {expression};";
    }

    /// <summary>The factory's parameter: the aggregate in camel case, escaped where it is a keyword (<c>@event</c>).</summary>
    internal static string ParameterName(string aggregate)
    {
        var name = aggregate.Length == 0 ? "id" : char.ToLowerInvariant(aggregate[0]) + aggregate[1..];
        if (name is "x") return "id";
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) is SyntaxKind.VarKeyword
            ? "@" + name
            : name;
    }
}
