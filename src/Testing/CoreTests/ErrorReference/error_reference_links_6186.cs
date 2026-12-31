using System.Text.Json;
using System.Text.RegularExpressions;
using JasperFx;
using Microsoft.CodeAnalysis.Diagnostics;
using Wolverine.Actors;
using Wolverine.Analyzers;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Recurring;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.ErrorReference;

/// <summary>
///     GH-6186: Wolverine's exceptions link to their page in the Wolverine error reference through
///     <see cref="Exception.HelpLink" /> and the last line of their message, every page ends with the generated callout
///     naming the AI skill that covers it, and so do the analyzer pages each diagnostic's help link points at.
/// </summary>
public class error_reference_links_6186
{
    public static TheoryData<string, Exception> Linked => new()
    {
        { "apply-item-exception", ApplyItemException.DeadLetterAndReplayOthers("poison") },
        { "invalid-listener-configuration-exception", new InvalidListenerConfigurationException("bad listener") },
        { "invalid-handler-exception", new InvalidHandlerException("bad handler") },
        { "tenant-database-braked-exception", new TenantDatabaseBrakedException("tenant1") },
        // GH-7158
        { "ancillary-store-braked-exception", new AncillaryStoreBrakedException("orders") },
        { "invalid-entity-load-usage-exception", new InvalidEntityLoadUsageException(new EntityAttribute("id"),
            typeof(error_reference_links_6186).GetMethod(nameof(loads), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetParameters()[0]) },
        { "missing-deduplication-id-exception", new MissingDeduplicationIdException("PlaceOrder") },
        { "required-data-missing-exception", new RequiredDataMissingException("missing") },
        { "indeterminate-saga-state-id-exception", new IndeterminateSagaStateIdException(new Envelope()) },
        { "invalid-saga-exception", new InvalidSagaException("No known Saga persistence provider") },
        { "invalid-saga-exception", new InvalidSagaException("bad saga", new DivideByZeroException()) },
        { "unknown-saga-exception", new UnknownSagaException(typeof(string), "abc") },
        // GH-6203
        { "lightweight-saga-storage-exception", new LightweightSagaStorageException("saga") },
        { "recurring-schedule-paused-exception", new RecurringSchedulePausedException("nightly") },
        { "wolverine-request-reply-exception", new WolverineRequestReplyException("it broke") },
        { "indeterminate-routes-exception", new IndeterminateRoutesException(typeof(string)) },
        { "saga-concurrency-exception", new SagaConcurrencyException("stale saga") },
        { "message-too-large-exception", new MessageTooLargeException(new Envelope { MessageType = "big" }, 10) },
        { "send-rejected-exception", new SendRejectedException("rejected") },
        { "unknown-broker-tenant-exception", new UnknownBrokerTenantException("tenant1", "PlaceOrder", new Uri("rabbitmq://queue/one")) },
        // GH-6392
        { "invalid-actor-exception", new InvalidActorException("bad actor") },
        // GH-6437
        { "endpoint-name-collision-exception", new EndpointNameCollisionException("Orders and orders") },
        { "unknown-partitioned-handler-type-exception", new UnknownPartitionedHandlerTypeException(new Envelope(),
            "Renamed.Handler", new PartitionedSlotMembers(new MessageHandlerGroup(typeof(string)), [], [])) }
    };

    private static void loads([Entity] string order)
    {
    }

    [Theory]
    [MemberData(nameof(Linked))]
    public void links_to_its_page_once_as_the_last_line_of_its_message(string page, Exception ex)
    {
        var url = WolverineErrorReference.Root + page;

        ex.HelpLink.ShouldBe(url);
        ex.Message.ShouldEndWith(Environment.NewLine + "See " + url);
        ex.Message.Split("See " + url).Length.ShouldBe(2);
        ex.ToString().ShouldContain("See " + url);
    }

    [Theory]
    [MemberData(nameof(Linked))]
    public void the_page_it_links_to_exists_in_the_docs(string page, Exception ex)
    {
        // A link to a page that was never written is worse than no link
        var docs = Path.Combine(DocsDirectory, "errors", page + ".md");

        File.Exists(docs).ShouldBeTrue($"{ex.GetType().Name} links to {page}, but {docs} does not exist");
    }

    [Fact]
    public void the_lightweight_saga_storage_exception_is_still_an_argument_out_of_range_exception()
    {
        // GH-6203: code that caught the old ArgumentOutOfRangeException still catches it
        var ex = new LightweightSagaStorageException("saga");

        ex.ShouldBeAssignableTo<ArgumentOutOfRangeException>();
        ex.ParamName.ShouldBe("saga");
        ex.Message.ShouldStartWith(LightweightSagaStorageException.MissingIdMessage);
    }

    [Fact]
    public void the_message_for_clients_leaves_out_the_help_link_line()
    {
        // GH-6202: what an API response carries
        var ex = new UnknownSagaException(typeof(string), "abc");

        WolverineErrorReference.MessageForClients(ex).ShouldBe(
            "Could not find an expected saga document of type string for id 'abc'. Note: new Sagas will not be available in storage until the first message succeeds.");
        ex.Message.ShouldEndWith("See " + ex.HelpLink);
    }

    [Fact]
    public void the_message_for_clients_of_an_aggregate_leaves_out_every_inner_help_link_line()
    {
        var ex = new AggregateException(new UnknownSagaException(typeof(string), "a"),
            new ConcurrencyException("stale"));

        var message = WolverineErrorReference.MessageForClients(ex);

        message.ShouldContain("'a'");
        message.ShouldContain("stale");
        message.ShouldNotContain("See https://");
    }

    [Fact]
    public void the_message_for_clients_of_an_exception_without_a_link_is_its_message()
    {
        WolverineErrorReference.MessageForClients(new InvalidOperationException("boom")).ShouldBe("boom");
    }

    [Fact]
    public void the_message_without_the_link_is_unchanged()
    {
        var ex = new RequiredDataMissingException("missing") { HelpLink = null };
        ex.Message.ShouldBe("missing");
    }

    [Fact]
    public void every_wolverine_exception_the_ai_skills_cover_has_a_page_with_the_callout()
    {
        var covers = JsonSerializer.Deserialize<Dictionary<string, string[]>>(
            File.ReadAllText(Path.Combine(DocsDirectory, ".vitepress", "data", "ai-skills-covers.json")))!;

        var called = Directory.GetFiles(Path.Combine(DocsDirectory, "errors"), "*.md")
            .SelectMany(file => calloutKeysIn(File.ReadAllText(file)))
            .ToHashSet();

        var ours = covers.Keys
            .Where(x => x.StartsWith("Wolverine.") || x.StartsWith("Bobcat.CritterStack."))
            .ToArray();

        ours.ShouldNotBeEmpty();
        ours.Where(x => !called.Contains(x)).ShouldBeEmpty("covered by an AI skill, but no page in docs/errors names it");
    }

    [Fact]
    public void every_error_page_ends_with_the_callout()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(DocsDirectory, "errors"), "*.md"))
        {
            if (Path.GetFileName(file) == "index.md") continue;

            File.ReadAllText(file).TrimEnd().ShouldEndWith("/>", customMessage: file);
            calloutKeysIn(File.ReadAllText(file)).ShouldNotBeEmpty(file);
        }
    }

    public static TheoryData<string, string> AnalyzerHelpLinks()
    {
        var data = new TheoryData<string, string>();
        DiagnosticAnalyzer[] analyzers =
            [new HandlerConventionsAnalyzer(), new SagaIdentityAnalyzer(), new MessageBusFromHostServicesAnalyzer()];

        foreach (var descriptor in analyzers.SelectMany(x => x.SupportedDiagnostics).DistinctBy(x => x.Id))
        {
            data.Add(descriptor.Id, descriptor.HelpLinkUri);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AnalyzerHelpLinks))]
    public void an_analyzer_page_ends_with_the_callout_for_its_id(string id, string helpLinkUri)
    {
        helpLinkUri.ShouldBe("https://wolverinefx.io/guide/analyzers/" + id.ToLowerInvariant());

        var page = Path.Combine(DocsDirectory, "guide", "analyzers", id.ToLowerInvariant() + ".md");
        File.Exists(page).ShouldBeTrue(page);
        calloutKeysIn(File.ReadAllText(page)).ShouldContain(id);
    }

    private static IEnumerable<string> calloutKeysIn(string markdown)
        => Regex.Matches(markdown, "<AiSkillCallout covers=\"([^\"]+)\"")
            .SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private static string DocsDirectory
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "wolverine.slnx")))
            {
                directory = directory.Parent;
            }

            return Path.Combine(directory?.FullName ?? throw new InvalidOperationException(
                $"Could not find wolverine.slnx above {AppContext.BaseDirectory}"), "docs");
        }
    }
}
