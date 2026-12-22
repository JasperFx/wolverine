using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CommandLine.Descriptions;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Routing;
using Wolverine.Transports.Local;
using Wolverine.Util;

namespace Wolverine;

internal class WolverineSystemPart : SystemPartBase
{
    // Scoped to the current async flow (AsyncLocal) rather than a process-global mutable field.
    // A description pass (FindResources / describe) sets this true so MessageRoute may take a
    // null Sender for display-only routing. As a global static, that "null Sender is OK" state
    // could bleed across an await into concurrent route building on another task — or another
    // host in the same process — and poison the runtime cache, NRE'ing on send. AsyncLocal keeps
    // it confined to the description call tree that set it. See GH-2897.
    private static readonly AsyncLocal<bool> _withinDescription = new();

    public static bool WithinDescription
    {
        get => _withinDescription.Value;
        set => _withinDescription.Value = value;
    }

    private readonly WolverineRuntime _runtime;

    public WolverineSystemPart(IWolverineRuntime runtime) : base("Wolverine", new Uri("wolverine://" + runtime.Options.ServiceName))
    {
        _runtime = (WolverineRuntime)runtime;
    }

    [RequiresUnreferencedCode(
        "Renders the full WolverineOptions and HandlerGraph diagnostic surface to the console via OptionsDescription, " +
        "which reflects over each subject's runtime-type properties. Trimmed-away properties are silently omitted. " +
        "Annotation matches the SystemPartBase.WriteToConsole base method.")]
    public override async Task WriteToConsole()
    {
        WithinDescription = true;
        try
        {
            // GH-5156. Before anything that needs the values, so an unresolved name is visible even though the
            // application cannot start without it
            if (WriteNamedConnectionStrings())
            {
                AnsiConsole.WriteLine();
            }

            try
            {
                await _runtime.StartLightweightAsync();
            }
            catch (MissingNamedConnectionStringsException e)
            {
                AnsiConsole.MarkupLine($"[red]{e.Message.EscapeMarkup()}[/]");
                return;
            }

            _runtime.Options.WriteToConsole();

            AnsiConsole.WriteLine();

            await _runtime.Options.HandlerGraph.WriteToConsole();
            AnsiConsole.WriteLine();
            WriteMessageSubscriptions();
            AnsiConsole.WriteLine();
            WriteRecurringSchedules();
            AnsiConsole.WriteLine();
            WriteSendingEndpoints();
            AnsiConsole.WriteLine();
            WriteListeners();
            AnsiConsole.WriteLine();
            WriteErrorHandling();
            AnsiConsole.WriteLine();

            // GH-6680
            WriteSendingFailureRules();
            AnsiConsole.WriteLine();

            // GH-5670
            if (WriteSagaFlows())
            {
                AnsiConsole.WriteLine();
            }

            // GH-5671. Always, whether or not the startup warning is turned on: describe is an explicit diagnostic
            if (await WriteUnknownStoredMessageTypesAsync())
            {
                AnsiConsole.WriteLine();
            }
        }
        finally
        {
            // Don't leave the description flag set for anything that reuses this flow.
            WithinDescription = false;
        }
    }
    
    /// <summary>
    /// GH-5156. Every connection string this application resolves by name, what needs it, and whether
    /// IConfiguration has it. Names only -- a connection string value is a credential and is never written.
    /// </summary>
    /// <param name="console">Defaults to <see cref="AnsiConsole.Console"/></param>
    /// <returns>Whether anything was written</returns>
    public bool WriteNamedConnectionStrings(IAnsiConsole? console = null)
    {
        var dependencies = _runtime.Options.NamedConfigurationDependencies;
        if (!dependencies.Any()) return false;

        var configuration = _runtime.Services.GetService<IConfiguration>();

        var table = new Table
        {
            Title = new TableTitle("Named Connection Strings") { Style = new Style(decoration: Decoration.Bold) }
        }.AddColumns("Name", "Required By", "Status", "Aspire AppHost");

        foreach (var dependency in dependencies)
        {
            var resolved = configuration != null && !string.IsNullOrEmpty(configuration.GetConnectionString(dependency.Name));
            table.AddRow(
                dependency.Name.EscapeMarkup(),
                $"{dependency.Kind} {dependency.Usage}".EscapeMarkup(),
                resolved ? "[green]Resolved[/]" : "[red]Missing[/]",
                dependency.AspireResourceMethod == null
                    ? "n/a"
                    : $"builder.{dependency.AspireResourceMethod}(\"{dependency.Name}\")".EscapeMarkup());
        }

        (console ?? AnsiConsole.Console).Write(table);
        return true;
    }

    /// <summary>
    /// GH-5670. Each saga's flow as a Mermaid diagram, in a Markdown <c>```mermaid</c> block that pastes into a README.
    /// The <c>saga-flow</c> command writes the same thing on its own, or to a file.
    /// </summary>
    /// <param name="console">Defaults to <see cref="AnsiConsole.Console"/></param>
    /// <returns>Whether anything was written</returns>
    public bool WriteSagaFlows(IAnsiConsole? console = null)
    {
        var sagas = Configuration.Capabilities.ServiceCapabilities.ReadSagaDescriptors(_runtime);
        if (sagas.Count == 0) return false;

        console ??= AnsiConsole.Console;
        console.Write(new Rule("Saga Flows") { Justification = Justify.Left });
        console.WriteLine();
        // Straight to the writer: Spectre would wrap the long lines at the console's width, and the Markdown has to
        // paste as it is
        var writer = console.Profile.Out.Writer;
        foreach (var saga in sagas)
        {
            writer.WriteLine(Configuration.Capabilities.SagaFlowDiagram.ToMarkdown(saga));
        }

        writer.Flush();

        return true;
    }

    /// <summary>
    /// GH-5671. Stored messages whose message type name no handler or message type alias recognises, in every message
    /// store. Nothing is written when there is no message store
    /// </summary>
    /// <param name="console">Defaults to <see cref="AnsiConsole.Console"/></param>
    /// <returns>Whether anything was written</returns>
    public async Task<bool> WriteUnknownStoredMessageTypesAsync(IAnsiConsole? console = null)
    {
        if (_runtime.Stores.Cardinality() == JasperFx.Descriptors.DatabaseCardinality.None) return false;

        console ??= AnsiConsole.Console;

        UnknownStoredMessageTypeReport report;
        try
        {
            report = await UnknownStoredMessageTypes.FindAsync(_runtime);
        }
        catch (Exception e)
        {
            console.MarkupLine(
                $"[yellow]Could not check the message stores for stored messages with unknown message types: {e.Message.EscapeMarkup()}[/]");
            return true;
        }

        if (report.HasUnknownTypes)
        {
            var table = new Table
            {
                Title = new TableTitle("Stored Messages With Unknown Message Types")
                {
                    Style = new Style(decoration: Decoration.Bold)
                }
            }.AddColumns("Message Type", "Location", "Count", "Message Store", "Tenants");

            foreach (var unknown in report.UnknownTypes)
            {
                table.AddRow(
                    unknown.MessageType.EscapeMarkup(),
                    unknown.Location.ToString(),
                    unknown.Count.ToString(),
                    $"{unknown.StoreName} ({unknown.StoreUri})".EscapeMarkup(),
                    unknown.TenantIds.Join(", ").EscapeMarkup());
            }

            console.Write(table);
            console.MarkupLine(
                "[yellow]No handler or message type alias recognises these type names, so these messages cannot be handled. " +
                $"A renamed message type is the usual cause. See {UnknownStoredMessageTypeReport.AliasDocumentationUrl.EscapeMarkup()}[/]");
        }
        else if (report.Failures.Count == 0)
        {
            console.MarkupLine("[green]Every stored message has a message type that a handler or message type alias recognises[/]");
        }

        foreach (var failure in report.Failures)
        {
            console.MarkupLine(
                $"[yellow]Could not check message store '{failure.StoreName.EscapeMarkup()}' ({failure.StoreUri.ToString().EscapeMarkup()}) for unknown message types: {failure.Reason.EscapeMarkup()}[/]");
        }

        foreach (var uri in report.UncheckedStores)
        {
            console.MarkupLine(
                $"[gray]Message store {uri.ToString().EscapeMarkup()} cannot count its stored messages by message type, so it was not checked[/]");
        }

        return true;
    }

    public void WriteMessageSubscriptions()
    {
        var messageTypes = _runtime.Options.Discovery.FindAllMessages(_runtime.Options.HandlerGraph);

        if (!messageTypes.Any())
        {
            AnsiConsole.Markup("[gray]No message types found");
            return;
        }

        var table = new Table(){Title = new TableTitle("Message Routing")
        {
            Style = new Style(decoration:Decoration.Bold)
        }}.AddColumns(".NET Type", "Message Type Alias", "Destination", "Content Type");
        foreach (var messageType in messageTypes.Where(x => x.Assembly != Assembly.GetExecutingAssembly()).OrderBy(x => x.FullName))
        {
            var routes = _runtime.RoutingFor(messageType).Routes;
            if (routes.Any())
            {
                foreach (var route in routes.OfType<MessageRoute>())
                {
                    table.AddRow(messageType.FullNameInCode().EscapeMarkup(), messageType.ToMessageTypeName().EscapeMarkup(), route.Uri.ToString().EscapeMarkup(),
                        route.Serializer?.ContentType.EscapeMarkup() ?? "application/json");
                }
            }
            else
            {
                table.AddRow(messageType.FullNameInCode().EscapeMarkup(), messageType.ToMessageTypeName().EscapeMarkup(), "No Routes",
                    "n/a".EscapeMarkup());
            }
            

        }

        AnsiConsole.Write(table);
    }

    public void WriteRecurringSchedules()
    {
        var schedules = _runtime.Options.Schedules;
        if (!schedules.Any()) return;

        // Static configuration only, deliberately — this runs in description mode, possibly with
        // no reachable database, so the durable pause/tracking state is out of scope here. The
        // capabilities snapshot (ServiceCapabilities.RecurringSchedules) carries the live half.
        var table = new Table
        {
            Title = new TableTitle("Recurring Messages") { Style = new Style(decoration: Decoration.Bold) }
        }.AddColumns("Schedule", "Cron", "Time Zone", "Message Type", "Execution", "Next Occurrence (UTC)");

        // GH-6821: the clock the recurring agents fire on
        var now = _runtime.Options.Durability.Clock.GetUtcNow();
        foreach (var schedule in schedules.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var next = schedule.Schedule.NextOccurrence(now);
            table.AddRow(
                schedule.Name.EscapeMarkup(),
                schedule.Schedule.Expression.EscapeMarkup(),
                schedule.Schedule.TimeZone.Id.EscapeMarkup(),
                schedule.MessageType.FullNameInCode().EscapeMarkup(),
                // GH-5168
                (schedule.ExecutionPath == RecurringExecutionPath.Timer
                    ? $"Timer agent ({schedule.TimerAgentUri})"
                    : "Scheduled messages").EscapeMarkup(),
                next?.ToUniversalTime().ToString("u").EscapeMarkup() ?? "none");
        }

        AnsiConsole.Write(table);
    }

    public void WriteSendingEndpoints()
    {
        // This just forces Wolverine to go find and build any extra sender agents
        var messageTypes = _runtime.Options.Discovery.FindAllMessages(_runtime.Options.HandlerGraph);
        foreach (var messageType in messageTypes) _runtime.RoutingFor(messageType);


        var table = new Table(){Title = new TableTitle("Senders"){Style = new Style(decoration:Decoration.Bold)}};

        table.AddColumn("Uri", c => c.NoWrap = true);
        table.AddColumn("Name");
        table.AddColumn("Mode");
        table.AddColumn("Serializer(s)", c => c.NoWrap = true);

        // Restrict to endpoints that have actually been wired up as senders. Without
        // this filter, the table includes every endpoint registered in any transport
        // — including listener-only queues — which makes it look like e.g. a Durable
        // listener queue is actually a BufferedInMemory sender. An endpoint may also
        // appear in both Senders and Listeners tables when it acts as both. See
        // GH-2588.
        var senders = _runtime
            .Endpoints
            .ActiveSendingAgents()
            .Select(x => x.Endpoint)
            .Distinct()
            .OrderBy(x => x.Uri.ToString());

        foreach (var endpoint in senders)
        {
            table.AddRow(
                endpoint.Uri.ToString(),
                endpoint.EndpointName,
                endpoint.Mode.ToString(),
                endpoint.SerializerDescription(_runtime.Options)
            );
        }

        AnsiConsole.Write(table);
    }

    public void WriteListeners()
    {
        var table = new Table(){Title = new TableTitle("Listeners"){Style = new Style(decoration:Decoration.Bold)}};

        table.AddColumn("Uri");
        table.AddColumn("Name");
        table.AddColumn("Mode");
        table.AddColumn(nameof(Endpoint.MaxDegreeOfParallelism));
        table.AddColumn("Serializers");

        var listeners = _runtime
            .Options
            .Transports
            .SelectMany(x => x.Endpoints())
            .Where(x => x.IsListener || x is LocalQueue)
            .OrderBy(x => x.EndpointName);

        foreach (var listener in listeners)
        {
            table.AddRow(
                listener.Uri.ToString(),
                listener.EndpointName,
                listener.Mode.ToString(),
                listener.DescribeMaxDegreeOfParallelism(),
                listener.SerializerDescription(_runtime.Options)
            );
        }

        AnsiConsole.Write(table);
    }
    
    public void WriteErrorHandling()
    {
        AnsiConsole.Write("Error Handling");

        AnsiConsole.WriteLine("Failure rules specific to a message type");
        AnsiConsole.WriteLine("are applied before the global failure rules");
        AnsiConsole.WriteLine();

        Action<FailureRuleCollection, string> writeTree = (rules, name) =>
        {
            var tree = new Tree(name);

            if (rules.Any())
            {
                foreach (var failure in rules)
                {
                    var node = tree.AddNode(failure.Match.Description);
                    foreach (var slot in failure) node.AddNode(slot.Describe());

                    node.AddNode(new MoveToErrorQueue(new Exception()).ToString());
                }
            }
            else
            {
                var node = tree.AddNode(new AlwaysMatches().Description);
                node.AddNode(new MoveToErrorQueue(new Exception()).ToString());
            }

            AnsiConsole.Write(tree);
        };

        writeTree(_runtime.Options.HandlerGraph.Failures, "Global Failure Rules");

        // GH-5133: EveryChain() rather than Chains, so the failure rules of Separated (and sticky) handler
        // chains are shown too
        foreach (var chain in _runtime.Handlers.EveryChain().Where(x => x.Failures.Any()))
        {
            AnsiConsole.WriteLine();
            writeTree(chain.Failures, ErrorHandlingTitleFor(chain));
        }
    }
    

    /// <summary>
    /// GH-6680. The sending failure rules: the global ones from <see cref="WolverineOptions.SendingFailure"/> and each
    /// sending endpoint's own from <c>ConfigureSending(...)</c>, which are tried before the global ones. Senders are
    /// built first, the way <see cref="WriteSendingEndpoints"/> does, so a <c>ConfigureSending(...)</c> applied by
    /// delayed or conventional routing configuration is in place.
    /// </summary>
    /// <param name="console">Defaults to <see cref="AnsiConsole.Console"/></param>
    /// <returns>Whether any sending failure rule was written</returns>
    public bool WriteSendingFailureRules(IAnsiConsole? console = null)
    {
        console ??= AnsiConsole.Console;

        // Forces Wolverine to find and build the sending agents, which compiles their endpoints
        var messageTypes = _runtime.Options.Discovery.FindAllMessages(_runtime.Options.HandlerGraph);
        foreach (var messageType in messageTypes) _runtime.RoutingFor(messageType);

        var global = _runtime.Options.SendingFailure;

        var endpoints = _runtime.Endpoints.ActiveSendingAgents()
            .Select(x => x.Endpoint)
            .Concat(_runtime.Options.Transports.SelectMany(x => x.Endpoints()))
            .Where(x => x.SendingFailure is { HasAnyRules: true })
            .Distinct()
            .OrderBy(x => x.Uri.ToString())
            .ToArray();

        console.Write(new Rule("Sending Failure Rules") { Justification = Justify.Left });

        if (!global.HasAnyRules && endpoints.Length == 0)
        {
            console.MarkupLine(
                "[gray]No sending failure rules. A failed send is retried, and enough failures in a row trip the sending endpoint's circuit breaker[/]");
            return false;
        }

        console.WriteLine("An endpoint's own rules (ConfigureSending()) are tried before the global sending failure rules.");
        console.WriteLine("A failure that no rule matches is retried, and trips the circuit breaker as usual.");
        console.WriteLine();

        if (global.HasAnyRules)
        {
            console.Write(SendingFailureTree("Global Sending Failure Rules", global));
        }

        foreach (var endpoint in endpoints)
        {
            if (global.HasAnyRules) console.WriteLine();

            var title = $"Sending to {endpoint.Uri} ({endpoint.EndpointName})";
            if (global.HasAnyRules) title += ", then the global sending failure rules";

            console.Write(SendingFailureTree(title, endpoint.SendingFailure!));
        }

        return true;
    }

    /// <summary>
    /// GH-6685. The same rules as <see cref="SendingFailureTree"/>, one line each, for the comments of a scaffolded
    /// delivery failure specification: what the rule matches, then what each send attempt does
    /// </summary>
    internal static IEnumerable<string> SendingFailureLines(SendingFailurePolicies policies)
    {
        foreach (var rule in policies.Failures)
        {
            var attempts = rule.Select(slot => $"send attempt {slot.Attempt}: {slot.Describe()}").ToList();
            if (rule.InfiniteSlot != null)
            {
                attempts.Add($"{(attempts.Count > 0 ? "every send attempt after that" : "every send attempt")}: {rule.InfiniteSlot.Describe()}");
            }
            else
            {
                attempts.Add("after that: move to error queue");
            }

            yield return $"{rule.Match.Description}: {string.Join("; ", attempts)}";
        }
    }

    internal static Tree SendingFailureTree(string title, SendingFailurePolicies policies)
    {
        var tree = new Tree(title.EscapeMarkup());
        foreach (var rule in policies.Failures)
        {
            var node = tree.AddNode(rule.Match.Description.EscapeMarkup());
            foreach (var slot in rule)
            {
                node.AddNode($"Send attempt {slot.Attempt}: {slot.Describe()}".EscapeMarkup());
            }

            if (rule.InfiniteSlot != null)
            {
                var prefix = rule.Any() ? "Every send attempt after that" : "Every send attempt";
                node.AddNode($"{prefix}: {rule.InfiniteSlot.Describe()}".EscapeMarkup());
            }
            else
            {
                node.AddNode("After that: Move to error queue");
            }
        }

        return tree;
    }

    internal static string ErrorHandlingTitleFor(HandlerChain chain)
    {
        var title = $"Message: {chain.MessageType.FullNameInCode()}";
        if (!chain.Endpoints.Any()) return title;

        var handlerTypes = chain.Handlers.Select(x => x.HandlerType).Distinct().Select(x => x.FullNameInCode()).Join(", ");
        if (handlerTypes.IsEmpty()) handlerTypes = chain.TypeName;

        return $"{title}, Handler: {handlerTypes} ({chain.Endpoints.Select(x => x.Uri.ToString()).Join(", ")})";
    }

    public override async ValueTask<IReadOnlyList<IStatefulResource>> FindResources()
    {
        WithinDescription = true;

        try
        {
            var list = new List<IStatefulResource>();
        
            // These have to run first. Right now, the only options are for building multi-tenanted
            // databases with EF Core
            // GH-5126/5127. The resources commands build transports and message stores without starting the
            // host, so anything configured by connection-string name has to receive its value here, first.
            _runtime.ApplyNamedConnectionStrings();

            list.AddRange(_runtime.Services.GetServices<IResourceCreator>());

            if (!_runtime.Options.ExternalTransportsAreStubbed)
            {
                foreach (var transport in _runtime.Options.Transports.ToArray())
                {
                    if (transport.TryBuildStatefulResource(_runtime, out var resource))
                    {
                        // Not the full InitializeAsync: that connects to the broker/database during
                        // discovery, before any resource's Setup() — defeating the database-building
                        // IResourceCreators deliberately added first. Each resource reconnects per
                        // operation, by which time the creators have run.
                        await transport.InitializeEndpointsAsync(_runtime);
                        list.Add(resource!);
                    }
                }

                // Force Wolverine to find all message types...
                var messageTypes = _runtime.Options.Discovery.FindAllMessages(_runtime.Options.HandlerGraph);

                // ...and force Wolverine to *also* execute the routing, which
                // may discover new endpoints
                foreach (var messageType in messageTypes.Where(x => x.Assembly != GetType().Assembly))
                {
                    _runtime.RoutingFor(messageType);
                }

                // Clear the cached routes created above so they'll be properly
                // rebuilt with active sending agents when the host actually starts.
                // Routes created during FindResources() have null Sender because
                // WithinDescription=true allows that, but those cached routes would
                // cause NullReferenceExceptions if reused for actual message sending.
                foreach (var messageType in messageTypes.Where(x => x.Assembly != GetType().Assembly))
                {
                    _runtime.ClearRoutingFor(messageType);
                }
            }

            var stores = await _runtime.Stores.FindAllAsync();
        
            list.AddRange(stores.Select(store => new MessageStoreResource(_runtime.Options, store, _runtime)));

            return list;
        }
        finally
        {
            WithinDescription = false;
        }
    }
}