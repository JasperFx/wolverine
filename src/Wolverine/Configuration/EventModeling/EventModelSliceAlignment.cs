using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Descriptors;
using Wolverine.Persistence.EventSourcing;
using JasperFx.Events.EventModeling;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     Reconcile the slice <em>names</em> of several sources before they are merged, so a declared Event
///     Model and the code that implements it fold into one model instead of two disconnected halves
///     (GH-4385).
/// </summary>
/// <remarks>
///     <para>
///         <b>The problem.</b> <see cref="EventModelSliceDescriptor.Name" /> is the merge key, and the two
///         kinds of source compute it from different things. A declaration carries the board's slice name —
///         <c>ConfirmAppointment</c>, <c>AppointmentsQueue</c> — which is a name for the <em>behaviour</em>.
///         Wolverine's derived sources name a slice for what they can see: the message type
///         (<c>ConfirmAppointmentRequest</c>), the triggering event (<c>HomeCheckAssignmentAccepted</c>), or
///         the route (<c>GET /api/appointmentsqueue/{id}</c>). Both are reasonable; neither is the other. On
///         an eleven-slice sample the result was twenty-two slices and zero hotspots — not because the
///         sources agreed, but because they never met, and the provenance ladder (Declared &lt; Derived
///         &lt; Observed, with a <c>SourceDisagreement</c> where they conflict) never engaged at all.
///     </para>
///     <para>
///         <b>The join.</b> <see cref="EventModelSliceDescriptor.HandlerType" /> is the one role both kinds
///         of source can fill for the same slice and mean the same thing by: the curated format has a
///         <c>handler:</c> role for exactly this, and every Wolverine chain knows its handler or endpoint
///         type. Where two rungs describe the same handler type under different names, this renames the
///         higher rung's slice to the lower rung's name — which is not a new rule so much as the existing
///         one applied at the join: naming is a declaration concern (jasperfx#703's "slice names keep
///         coming from declarations: nothing else claims them", and the GH-4181 reasoning that left
///         <c>TriggerLabel</c> unclaimed). Neither side renames anything in its own file; the merge that
///         follows then does what it was built to do, raising the real disagreements as hotspots instead of
///         silently duplicating every slice.
///     </para>
///     <para>
///         <b>What it deliberately will not do.</b> Only rungs that <em>differ</em> align — two Derived
///         sources (Wolverine core and Wolverine.HTTP) already agree on how they name things, and a handler
///         type they happen to share is not evidence that they describe one slice. A handler type carrying
///         more than one slice inside a single descriptor is ambiguous and is skipped rather than guessed
///         at, which is the ordinary shape of a handler class that handles several messages. And a rename
///         that would collide with a slice already in the descriptor is dropped, because collapsing two
///         distinct slices into one is worse than leaving them unjoined.
///     </para>
///     <para>
///         <b>Stub-first joins</b> (GH-4831). A model declared before the code exists has no handler type to
///         join on, so the declared and derived halves slid past each other again. The other roles a stub
///         pins down are joins too, tried in this order once the handler type has had its turn, and each
///         with the same ambiguity and collision guards: the <b>triggering message and its domain</b> (one
///         module's handler of a message several modules handle, GH-4829); the <b>triggering message</b> —
///         the event an Automation reacts to (<c>On&lt;T&gt;()</c>), else the command (<c>Command&lt;T&gt;()</c>,
///         <c>Automation&lt;TCommand&gt;()</c>), which is also the request type Wolverine.HTTP names its slice
///         for; the <b>read model</b> of a View; and what a Query reads (GH-4975). A stub <em>is</em> the real type, so these joins are
///         exact, and a declaration by name (no assembly) matches the type of that name. A slice joined on
///         an earlier key is never joined again on a later one.
///     </para>
///     <para>
///         <b>A Query joins the GET at its route</b> (GH-6670). A declared <c>Query&lt;CartItems&gt;()</c> is named
///         <c>GetCartItems</c>; the endpoint <c>wolverine scaffold</c> writes for it is a GET at
///         <c>/api/cart-items/{id}</c>, which Wolverine.HTTP derives as the slice <c>GET /api/cart-items/{id}</c>, and
///         what that GET reads may be wrapped (<c>StreamAggregate&lt;CartItems&gt;</c>) so the read-model join misses
///         it. So a Query over HTTP also joins on its GET route: the one it declares, on its trigger or as its name,
///         else the one the scaffold gives it (<see cref="Scaffolding.SliceScaffolder.QueryRouteFor" />), against the
///         route of a derived GET. Route parameters are compared by position, not by name. Tried before the join on
///         what the Query reads, since a route is the more specific of the two.
///     </para>
///     <para>
///         <b>An automation claims its trigger handler</b> (GH-6608). An automation that hears its event through
///         a handler of its own (<c>PriceChangedHandler</c> issuing <c>ArchiveItem</c>) has two handlers, and the
///         trigger join above cannot rename the first once the second has made a slice of the automation's name.
///         A declared <c>Automation(...).On&lt;T&gt;().Command&lt;C&gt;()</c> then claims the derived slice whose
///         handler takes <c>T</c> and publishes <c>C</c> (or publishes nothing the code can read): that slice is
///         dropped and its handler recorded on <see cref="EventModelSliceDescriptor.AdditionalEntryPoints" /> of the
///         slice named for the automation. Nothing is claimed when two automations hear <c>T</c>, or when
///         <c>T</c>'s handler publishes the commands of several automations.
///     </para>
///     <para>
///         <b>An automation joins the handler of its command first</b> (GH-6711). The trigger join keys a declared
///         <c>Automation(...).On&lt;T&gt;().Command&lt;C&gt;()</c> on <c>T</c>, so when the automation is not named for its
///         command (<c>FolioSettler</c> issuing <c>SettleFolio</c>) the trigger handler took the automation's name, the
///         handler of <c>C</c> was left as a stray slice, and the merge compared <c>T</c> with <c>C</c> as the slice's
///         command. So the command an automation issues is a join of its own, tried straight after the handler type: the
///         slice that handles <c>C</c> takes the automation's name, and the claim above then folds in the handler of each
///         event the automation hears -- <c>On&lt;A&gt;().On&lt;B&gt;()</c> claims a handler of each -- however the command
///         decides (<c>Against&lt;T&gt;()</c>, <c>Decides&lt;T&gt;().ByTag&lt;TTag&gt;()</c>, or appending what it emits). A
///         command two automations issue, or one a <c>Command&lt;C&gt;()</c> slice beside the automation handles, is left to
///         the other joins.
///     </para>
///     <para>
///         <b>An automation claims the handlers of its own messages</b> (GH-6742). An automation may pass a message it
///         declares with <c>Publishes&lt;M&gt;()</c> between its handlers on the way to its command (<c>FolioMailer</c>:
///         <c>FolioSettled</c> to <c>MailFolio</c> to <c>RecordFolioSent</c>). The trigger claim then also takes a handler
///         of <c>T</c> that publishes only the automation's own messages, and the handler of each <c>M</c> is claimed as
///         well when it issues <c>C</c> (passing on nothing but the automation's messages) or publishes nothing the code
///         can read, and appends no events.
///     </para>
/// </remarks>
public static class EventModelSliceAlignment
{
    /// <summary>
    ///     Rename slices across <paramref name="descriptors" /> so sources on different provenance rungs
    ///     that describe the same slice — the same handler type, or (GH-4831) the same triggering message,
    ///     domain or read model — agree on the slice name. Returns the descriptors unchanged when there is
    ///     nothing to join.
    /// </summary>
    /// <param name="descriptors">The discovered descriptors, in registration order. Order breaks ties within a rung.</param>
    public static IReadOnlyList<EventModelDescriptor> AlignSliceNames(IReadOnlyList<EventModelDescriptor> descriptors)
    {
        if (descriptors.Count < 2) return descriptors;

        var current = descriptors.ToArray();
        var joined = new HashSet<(int Descriptor, int Slice)>();
        var changed = false;

        foreach (var join in joinsFor(current))
        {
            changed |= align(current, join, joined);
        }

        // GH-6608: last, so a trigger handler that one of the joins above could rename is renamed instead
        changed |= claimTriggerHandlers(current, joined);

        // Sources that already agreed on a name come back untouched, not merely equal: nothing
        // downstream should have to tell an alignment that did nothing from one that did.
        return changed ? current : descriptors;
    }

    /// <summary>
    ///     GH-6005 (jasperfx#1298). Give a derived slice's <see cref="ActorDescriptor" /> the name a lower rung
    ///     declared for the same slice, keeping the derived roles. The code knows the roles an endpoint requires
    ///     (<c>[Authorize(Roles = "dispatch")]</c>) and nothing about the persona ("Coordinator"), so the derived
    ///     source names the actor by its roles; left there, the merge compared "dispatch [dispatch]" with
    ///     "Coordinator [dispatch]" and reported a disagreement about a name nobody disputed. With the name
    ///     aligned, the merge compares the roles -- which is the finding the role exists for.
    /// </summary>
    /// <remarks>
    ///     Run after <see cref="AlignSliceNames" />, so the slices are matched by their final names. Only an actor
    ///     on a higher rung takes a lower rung's name; two declarations are left to the merge.
    /// </remarks>
    public static IReadOnlyList<EventModelDescriptor> AlignActorNames(IReadOnlyList<EventModelDescriptor> descriptors)
    {
        if (descriptors.Count < 2) return descriptors;

        var current = descriptors.ToArray();
        var changed = false;

        for (var i = 0; i < current.Length; i++)
        {
            var slices = current[i].Slices.ToList();
            var touched = false;

            for (var j = 0; j < slices.Count; j++)
            {
                var slice = slices[j];
                if (slice.Actor is not { } actor) continue;
                var rung = slice.Provenance ?? EventModelProvenance.Declared;

                var declared = current
                    .Where((_, index) => index != i)
                    .SelectMany(x => x.Slices)
                    .Where(x => string.Equals(x.Name, slice.Name, StringComparison.Ordinal) && x.Actor is not null)
                    .Where(x => rung.Outranks(x.Provenance ?? EventModelProvenance.Declared))
                    .Select(x => x.Actor!)
                    .FirstOrDefault(x => !string.Equals(x.Name, actor.Name, StringComparison.Ordinal));

                if (declared is null) continue;

                slices[j] = slice with { Actor = new ActorDescriptor(declared.Name, actor.RequiredRoles) };
                touched = true;
            }

            if (!touched) continue;
            current[i] = current[i] with { Slices = slices };
            changed = true;
        }

        return changed ? current : descriptors;
    }

    /// <summary>
    ///     GH-6553. A slice pattern that a declared Event Model gives a slice always wins: every higher-rung slice of
    ///     the same name takes the declared <see cref="EventModelSliceDescriptor.Pattern" />. The derived rung
    ///     outranks a declaration everywhere else (the code is what ships), but the pattern is <em>why</em> a message
    ///     arrives -- a person asked, or the system reacted -- which a handler signature cannot know and the board
    ///     can. Left to the merge, a board's <c>Automation&lt;T&gt;()</c> lost to the code's default
    ///     <see cref="SlicePattern.Command" /> and minted a disagreement hotspot that only <c>[SlicePattern]</c> on
    ///     the handler could silence.
    /// </summary>
    /// <remarks>
    ///     Run after <see cref="AlignSliceNames" />, so the slices are matched by their final names. Only the
    ///     <see cref="EventModelProvenance.Declared" /> rung declares a model; when two declared models disagree on a
    ///     slice's pattern nothing is aligned and the merge reports the disagreement between them. A pattern the code
    ///     itself declares with <see cref="SlicePatternAttribute" /> is a declaration too, so it is not overwritten
    ///     either: when it disagrees with the board, the merge still raises the disagreement, which is how a stale
    ///     attribute shows up.
    /// </remarks>
    public static IReadOnlyList<EventModelDescriptor> AlignDeclaredPatterns(IReadOnlyList<EventModelDescriptor> descriptors)
        => AlignDeclaredPatterns(descriptors, DeclaresPatternInCode);

    /// <summary>
    ///     <see cref="AlignDeclaredPatterns(IReadOnlyList{EventModelDescriptor})" />, with the test for "the code
    ///     declares this slice's pattern itself" supplied by the caller.
    /// </summary>
    public static IReadOnlyList<EventModelDescriptor> AlignDeclaredPatterns(IReadOnlyList<EventModelDescriptor> descriptors,
        Func<EventModelSliceDescriptor, bool> declaresPatternInCode)
    {
        if (descriptors.Count < 2) return descriptors;

        var declared = new Dictionary<string, SlicePattern?>(StringComparer.Ordinal);
        foreach (var slice in descriptors.SelectMany(x => x.Slices))
        {
            if ((slice.Provenance ?? EventModelProvenance.Declared) != EventModelProvenance.Declared) continue;
            if (slice.Pattern is not { } pattern) continue;

            // two declarations that disagree are left to the merge: null marks the name as contested
            declared[slice.Name] = declared.TryGetValue(slice.Name, out var existing) && existing != pattern ? null : pattern;
        }

        if (declared.Count == 0) return descriptors;

        var current = descriptors.ToArray();
        var changed = false;

        for (var i = 0; i < current.Length; i++)
        {
            var slices = current[i].Slices.ToList();
            var touched = false;

            for (var j = 0; j < slices.Count; j++)
            {
                var slice = slices[j];
                if ((slice.Provenance ?? EventModelProvenance.Declared) == EventModelProvenance.Declared) continue;
                if (!declared.TryGetValue(slice.Name, out var pattern) || pattern is null || slice.Pattern == pattern) continue;
                if (declaresPatternInCode(slice)) continue;

                slices[j] = slice with { Pattern = pattern };
                touched = true;
            }

            if (!touched) continue;
            current[i] = current[i] with { Slices = slices };
            changed = true;
        }

        return changed ? current : descriptors;
    }

    /// <summary>
    ///     GH-6553. Whether the handler or endpoint behind a derived slice declares its pattern with
    ///     <see cref="SlicePatternAttribute" />, on its <see cref="EventModelSliceDescriptor.HandlerMethod" /> or its
    ///     <see cref="EventModelSliceDescriptor.HandlerType" />. Read by reflection off the loaded assemblies, because
    ///     the slice carries the handler only as a descriptor.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Diagnostic only. Reached at runtime in a native image too (the service capabilities assemble the Event Model for CritterWatch), but it only reads [SlicePattern] off a handler or endpoint type that handler discovery roots. Should the trimmer drop the type or its attribute, the code declaration is missed and the declared model's pattern applies; nothing fails.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Diagnostic only. Reached at runtime in a native image too (the service capabilities assemble the Event Model for CritterWatch), but it only reads [SlicePattern] off a handler or endpoint type that handler discovery roots. Should the trimmer drop the type or its attribute, the code declaration is missed and the declared model's pattern applies; nothing fails.")]
    public static bool DeclaresPatternInCode(EventModelSliceDescriptor slice)
    {
        if (slice.HandlerType is not { } descriptor) return false;

        var type = AppDomain.CurrentDomain.GetAssemblies()
            .Where(x => string.Equals(x.GetName().Name, descriptor.AssemblyName, StringComparison.Ordinal))
            .Select(x => x.GetType(descriptor.FullName))
            .FirstOrDefault(x => x is not null);
        if (type is null) return false;

        if (slice.HandlerMethod is { } methodName &&
            type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                .Any(x => x.Name == methodName && x.IsDefined(typeof(SlicePatternAttribute), true)))
        {
            return true;
        }

        return type.IsDefined(typeof(SlicePatternAttribute), true);
    }

    /// <summary>What two slices on different rungs can agree on, most specific first.</summary>
    private static readonly Func<EventModelSliceDescriptor, JoinKey?>[] Joins =
    {
        slice => slice.HandlerType?.FullName is { } handler ? new JoinKey(null, handler, null) : null,
        slice => triggerOf(slice) is { } trigger && slice.Domain is { } domain ? new JoinKey(trigger, null, domain) : null,
        slice => triggerOf(slice) is { } trigger ? new JoinKey(trigger, null, null) : null,
        slice => slice.Pattern == SlicePattern.View && slice.ReadModelTypes.Count == 1
            ? new JoinKey(slice.ReadModelTypes[0], "view", null)
            : null,
        // GH-6670. A Query over HTTP and the GET at its route
        slice => GetRouteOf(slice) is { } route ? new JoinKey(null, "GET " + route, null) : null,
        // GH-4975. A Query reads its read model rather than producing it, so it joins on what it reads --
        // apart from the View producing the same type ("query" vs "view"): a view and the query reading it
        // are two slices, and joining them would fold one into the other.
        slice => slice.Pattern == SlicePattern.Query && slice.ReadsFrom.Count == 1
            ? new JoinKey(slice.ReadsFrom[0], "query", null)
            : null,
    };

    // GH-6711. The joins in order, with the command an automation issues tried straight after the handler type, before the
    // events it reacts to
    private static IEnumerable<Func<EventModelSliceDescriptor, JoinKey?>> joinsFor(EventModelDescriptor[] descriptors)
    {
        yield return Joins[0];

        var commands = automationCommandsOf(descriptors);
        if (commands.Count > 0)
        {
            yield return slice => automationCommandOf(slice, commands) is { } command && slice.Domain is { } domain
                ? new JoinKey(command, "automation command", domain)
                : null;
            yield return slice => automationCommandOf(slice, commands) is { } command
                ? new JoinKey(command, "automation command", null)
                : null;
        }

        foreach (var join in Joins.Skip(1)) yield return join;
    }

    // An automation that hears at least one event and issues a command of its own: Automation(...).On<T>().Command<C>()
    private static bool issuesACommand(EventModelSliceDescriptor slice)
        => slice.Pattern == SlicePattern.Automation && slice.ConsumedEvents.Count > 0 && slice.CommandType is { } command &&
           !slice.ConsumedEvents.Any(x => EventModelSliceDescriptor.SameType(x, command));

    // GH-6711. The commands an automation issues and nothing else claims: one automation issues it, and no other slice of
    // the automation's own descriptor handles it (a Command<C>() slice the board declares beside the automation owns its
    // handler, as the scaffold has it)
    private static IReadOnlyList<TypeDescriptor> automationCommandsOf(EventModelDescriptor[] descriptors)
    {
        var commands = new List<TypeDescriptor>();
        var contested = new List<TypeDescriptor>();

        foreach (var descriptor in descriptors)
        foreach (var automation in descriptor.Slices.Where(issuesACommand))
        {
            var command = automation.CommandType!;
            if (contested.Any(x => EventModelSliceDescriptor.SameType(x, command))) continue;

            var issuedElsewhere = descriptors.SelectMany(x => x.Slices).Any(other =>
                issuesACommand(other) && !string.Equals(other.Name, automation.Name, StringComparison.Ordinal) &&
                EventModelSliceDescriptor.SameType(other.CommandType!, command));
            var handledBeside = descriptor.Slices.Any(other => !ReferenceEquals(other, automation) &&
                                                               other.CommandType is { } handled &&
                                                               EventModelSliceDescriptor.SameType(handled, command));
            if (issuedElsewhere || handledBeside)
            {
                contested.Add(command);
                commands.RemoveAll(x => EventModelSliceDescriptor.SameType(x, command));
                continue;
            }

            if (!commands.Any(x => EventModelSliceDescriptor.SameType(x, command))) commands.Add(command);
        }

        return commands;
    }

    // The automation itself, or a slice that handles its command; never a View or a Query
    private static TypeDescriptor? automationCommandOf(EventModelSliceDescriptor slice, IReadOnlyList<TypeDescriptor> commands)
    {
        if (slice.Pattern is SlicePattern.View or SlicePattern.Query) return null;
        if (slice.CommandType is not { } command) return null;
        return commands.Any(x => EventModelSliceDescriptor.SameType(x, command)) ? command : null;
    }

    // The message that starts a slice: the one event an Automation reacts to, else its command. A View
    // is started by nothing it handles, so it joins on its read model instead. A Query (GH-4975) is started
    // by its request when it has one -- a query message, an HTTP request type -- and otherwise falls through
    // to the join on what it reads.
    private static TypeDescriptor? triggerOf(EventModelSliceDescriptor slice)
    {
        if (slice.Pattern == SlicePattern.View) return null;
        return slice.ConsumedEvents.Count == 1 ? slice.ConsumedEvents[0] : slice.CommandType;
    }

    /// <summary>
    ///     GH-6670. The GET route a slice answers at, normalized for comparison, or null when it is no GET: the route a
    ///     slice derived from an HTTP GET was derived from, else for a Query slice the one it declares or, declared over
    ///     HTTP (<see cref="TriggerKind.Http" /> or <see cref="TriggerKind.Human" />) with none, the one
    ///     <c>wolverine scaffold</c> gives its endpoint (<see cref="Scaffolding.SliceScaffolder.QueryRouteFor" />).
    /// </summary>
    public static string? GetRouteOf(EventModelSliceDescriptor slice)
    {
        if (slice.TriggerOrigin is { HttpRoute: { Length: > 0 } route } origin)
        {
            var isGet = origin.HttpMethod is { Length: > 0 } method
                ? method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                : slice.Pattern == SlicePattern.Query;
            return isGet ? normalizeRoute(route) : null;
        }

        if (slice.Pattern != SlicePattern.Query) return null;
        if (Scaffolding.SliceScaffolder.RouteNamedBy(slice.Name) is { } named) return normalizeRoute(named);

        // Only a declaration lacks the route: a derived GET always knows its own
        if ((slice.Provenance ?? EventModelProvenance.Declared) != EventModelProvenance.Declared) return null;
        if (slice.TriggerKind is not (TriggerKind.Http or TriggerKind.Human)) return null;

        return Scaffolding.SliceScaffolder.QueryRouteFor(slice) is { } scaffolded ? normalizeRoute(scaffolded) : null;
    }

    // Case and a trailing slash aside, and each route parameter as a hole whatever it is named or constrained by
    private static string normalizeRoute(string route)
    {
        var trimmed = route.Trim().TrimEnd('/');
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return System.Text.RegularExpressions.Regex.Replace(trimmed, @"\{[^}]*\}", "{}").ToLowerInvariant();
    }

    private sealed record JoinKey(TypeDescriptor? Type, string? Text, string? Domain)
    {
        public bool Matches(JoinKey other)
            => string.Equals(Text, other.Text, StringComparison.Ordinal)
               && string.Equals(Domain, other.Domain, StringComparison.Ordinal)
               && (Type is null
                   ? other.Type is null
                   : other.Type is not null && EventModelSliceDescriptor.SameType(Type, other.Type));
    }

    private sealed record Candidate(int Descriptor, int Slice, string Name, EventModelProvenance Rung, JoinKey Key);

    // GH-6742. Publishes: what the declared automation publishes, the hops its own handlers may pass between them on the
    // way to its command. ThroughPublished: Trigger is one of those hops (MailFolio), not an event it hears
    private sealed record DeclaredAutomation(string Name, EventModelProvenance Rung, TypeDescriptor Trigger, TypeDescriptor Command,
        IReadOnlyList<TypeDescriptor> Publishes, bool ThroughPublished = false);

    // GH-6608. A declared Automation(...).On<T>().Command<C>() -- each T it hears, GH-6711 -- claims the slice a higher rung derived for the handler
    // of T that publishes C -- or whose publications the code cannot read (an OutgoingMessages, an IMessageBus):
    // that slice is dropped and its handler recorded as an entry point of the slice named for the automation in the
    // same descriptor, which the merge then folds with the declaration. Only the declaration says the two handlers are
    // one automation (GH-4829, GH-6553), so nothing here is claimed without one, and it is left alone when two
    // automations hear T, or when T's handler publishes the commands of several automations.
    private static bool claimTriggerHandlers(EventModelDescriptor[] descriptors, HashSet<(int Descriptor, int Slice)> joined)
    {
        // GH-6711: one entry per event the automation hears, On<A>().On<B>() claiming a handler of each. GH-6742: and one per
        // message the automation publishes on the way to its command (FolioMailer: FolioSettled -> MailFolio -> RecordFolioSent),
        // whose handler is claimed only when it issues the command
        var automations = descriptors
            .SelectMany(x => x.Slices)
            .Where(issuesACommand)
            .SelectMany(x =>
            {
                var rung = x.Provenance ?? EventModelProvenance.Declared;
                var publishes = x.PublishedMessages
                    .Where(m => !EventModelSliceDescriptor.SameType(m, x.CommandType!))
                    .ToList();

                return x.ConsumedEvents
                    .Select(trigger => new DeclaredAutomation(x.Name, rung, trigger, x.CommandType!, publishes))
                    .Concat(publishes.Select(hop => new DeclaredAutomation(x.Name, rung, hop, x.CommandType!, publishes, true)));
            })
            .ToList();
        if (automations.Count == 0) return false;

        var claimed = new Dictionary<(int Descriptor, int Slice), int>();
        foreach (var automation in automations)
        {
            if (automations.Any(other => !string.Equals(other.Name, automation.Name, StringComparison.Ordinal) &&
                                         EventModelSliceDescriptor.SameType(other.Trigger, automation.Trigger)))
            {
                continue;
            }

            for (var i = 0; i < descriptors.Length; i++)
            {
                var slices = descriptors[i].Slices;

                var handlers = Enumerable.Range(0, slices.Count)
                    .Where(j => !joined.Contains((i, j)) && !claimed.ContainsKey((i, j)))
                    .Where(j => !string.Equals(slices[j].Name, automation.Name, StringComparison.Ordinal))
                    .Where(j => slices[j].Pattern is not (SlicePattern.View or SlicePattern.Query))
                    .Where(j => slices[j].CommandType is { } command && EventModelSliceDescriptor.SameType(command, automation.Trigger))
                    .Where(j => (slices[j].Provenance ?? EventModelProvenance.Declared).Outranks(automation.Rung))
                    .ToList();

                // one handler of T in this descriptor, or none can be told apart from the others
                if (handlers.Count != 1) continue;
                var handler = slices[handlers[0]];
                if (!publishesOnlyTheCommandOf(handler, automation, automations)) continue;

                var target = Enumerable.Range(0, slices.Count)
                    .Where(j => string.Equals(slices[j].Name, automation.Name, StringComparison.Ordinal))
                    .Where(j => slices[j].CommandType is { } command && EventModelSliceDescriptor.SameType(command, automation.Command))
                    .Cast<int?>()
                    .FirstOrDefault();
                if (target is null) continue;

                claimed[(i, handlers[0])] = target.Value;
            }
        }

        if (claimed.Count == 0) return false;

        foreach (var group in claimed.GroupBy(x => x.Key.Descriptor))
        {
            var descriptor = descriptors[group.Key];
            var slices = descriptor.Slices.ToList();

            foreach (var claim in group)
            {
                var handler = slices[claim.Key.Slice];
                var target = slices[claim.Value];
                var entryPoint = new EventModelEntryPoint(handler.TriggerKind ?? TriggerKind.MessageHandler,
                    handler.HandlerType, handler.HandlerMethod, handler.Origin);

                if (target.AdditionalEntryPoints.Any(x => sameEntryPoint(x, entryPoint))) continue;
                slices[claim.Value] = target with { AdditionalEntryPoints = target.AdditionalEntryPoints.Append(entryPoint).ToList() };
            }

            var dropped = group.Select(x => x.Key.Slice).ToHashSet();
            descriptors[group.Key] = descriptor with { Slices = slices.Where((_, j) => !dropped.Contains(j)).ToList() };
        }

        return true;
    }

    // C is published, or nothing the code can read is; and no other automation's command is published alongside it.
    // GH-6742: or only messages the automation itself publishes on the way to C. The handler of such a hop is claimed
    // when it issues C or publishes nothing the code can read, never when it emits events of its own
    private static bool publishesOnlyTheCommandOf(EventModelSliceDescriptor handler, DeclaredAutomation automation,
        IReadOnlyList<DeclaredAutomation> automations)
    {
        var commandsOfOthers = automations
            .Where(x => !string.Equals(x.Name, automation.Name, StringComparison.Ordinal))
            .Any(other => handler.PublishedMessages.Any(x => EventModelSliceDescriptor.SameType(x, other.Command)));
        if (commandsOfOthers) return false;

        bool isHop(TypeDescriptor message) => EventModelSliceDescriptor.SameType(message, automation.Command) ||
                                              automation.Publishes.Any(x => EventModelSliceDescriptor.SameType(x, message));

        var issuesTheCommand = handler.PublishedMessages.Any(x => EventModelSliceDescriptor.SameType(x, automation.Command));

        if (automation.ThroughPublished)
        {
            // It issues C (passing nothing else on but the automation's own hops), or what it publishes can't be read
            // (an OutgoingMessages, as MailFolioHandler returns)
            if (handler.EmittedEvents.Count > 0) return false;
            return handler.PublishedMessages.Count == 0 ||
                   (issuesTheCommand && handler.PublishedMessages.All(isHop));
        }

        if (issuesTheCommand) return true;

        if (handler.PublishedMessages.Count > 0 && handler.EmittedEvents.Count == 0 &&
            handler.PublishedMessages.All(isHop))
        {
            return true;
        }

        return handler.PublishedMessages.Count == 0 && handler.EmittedEvents.Count == 0;
    }

    private static bool sameEntryPoint(EventModelEntryPoint first, EventModelEntryPoint second)
        => first.Kind == second.Kind
           && string.Equals(first.HandlerType?.FullName, second.HandlerType?.FullName, StringComparison.Ordinal)
           && string.Equals(first.HandlerMethod, second.HandlerMethod, StringComparison.Ordinal);

    private static bool align(EventModelDescriptor[] descriptors, Func<EventModelSliceDescriptor, JoinKey?> keyOf,
        HashSet<(int Descriptor, int Slice)> joined)
    {
        var candidates = new List<Candidate>();
        for (var i = 0; i < descriptors.Length; i++)
        {
            var slices = descriptors[i].Slices;
            for (var j = 0; j < slices.Count; j++)
            {
                if (joined.Contains((i, j))) continue;
                if (keyOf(slices[j]) is not { } key) continue;
                candidates.Add(new Candidate(i, j, slices[j].Name, slices[j].Provenance ?? EventModelProvenance.Declared, key));
            }
        }

        // A key carried by two or more slices of the same descriptor cannot identify one of them, so it
        // identifies none -- and neither does one that matches two slices of some other descriptor.
        var usable = candidates.Where(c => !candidates.Any(other => !ReferenceEquals(other, c) &&
                                                                   other.Descriptor == c.Descriptor &&
                                                                   other.Key.Matches(c.Key)))
            .ToList();
        usable = usable.Where(c => usable.Where(other => other.Descriptor != c.Descriptor && other.Key.Matches(c.Key))
                .GroupBy(other => other.Descriptor)
                .All(group => group.Count() == 1))
            .ToList();

        var clusters = new List<List<Candidate>>();
        foreach (var candidate in usable)
        {
            var cluster = clusters.FirstOrDefault(x => x.All(member => member.Key.Matches(candidate.Key)));
            if (cluster is null) clusters.Add(new List<Candidate> { candidate });
            else cluster.Add(candidate);
        }

        var changed = false;
        foreach (var cluster in clusters)
        {
            // Only a *different* rung is evidence of a declaration meeting the code it describes.
            if (cluster.Select(x => x.Rung).Distinct().Count() < 2) continue;

            // The lowest rung names the slice; a tie keeps the first descriptor's name.
            var winner = cluster.OrderBy(x => x.Rung).ThenBy(x => x.Descriptor).First().Name;

            foreach (var member in cluster)
            {
                if (string.Equals(member.Name, winner, StringComparison.Ordinal))
                {
                    joined.Add((member.Descriptor, member.Slice));
                    continue;
                }

                // A name already spoken for in this descriptor belongs to some other slice; taking it would
                // fold two distinct slices into one, which is a worse answer than leaving this one unjoined.
                var descriptor = descriptors[member.Descriptor];
                if (descriptor.Slices.Any(x => string.Equals(x.Name, winner, StringComparison.Ordinal))) continue;

                var slices = descriptor.Slices.ToList();
                slices[member.Slice] = slices[member.Slice] with { Name = winner };
                descriptors[member.Descriptor] = descriptor with { Slices = slices };
                joined.Add((member.Descriptor, member.Slice));
                changed = true;
            }
        }

        return changed;
    }
}
