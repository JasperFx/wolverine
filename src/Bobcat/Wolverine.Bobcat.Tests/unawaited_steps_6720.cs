using System.Collections.Immutable;
using System.Reflection;
using Bobcat;
using Bobcat.CritterStack;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Wolverine.Bobcat.Tests.UnawaitedSteps;

// GH-6720 (item 2). Found in the Wolverine 7.2 HotelManagement rehearsal: six sending-failure specs called
// ThenSendAttempts(...) without `await`, and the only warning was CS4014 -- none at all in a synchronous test -- so the
// assertion ran unobserved and the specs passed. Bobcat's BOBCAT043 reports an unawaited step, but on Bobcat 1.5.0 it
// knows a step only by a step attribute or an Event Model attribute, and the GH-6688 steps carried [StepText] alone.
// Bobcat will read [StepText] too (bobcat#973); until a release carries that, every awaitable step here states a role.

public class every_awaitable_step_carries_a_marker_bobcat043_recognises
{
    // The one step that cannot: a Document role needs a parameter or type parameter to name (BOBCAT034 is an error),
    // and every other Event Model attribute changes the model -- an act, a trigger or an outcome on a Given. It is
    // reported once Bobcat reads [StepText] as a step (bobcat#973).
    private static readonly string[] NotMarkableOnBobcat150 =
    [
        "CritterStackScenario.AfterAsyncDaemonsCatchUpAsync()",
        "CritterStackSpec.AfterAsyncDaemonsCatchUpAsync()"
    ];

    [Fact]
    public void every_task_returning_public_step_states_a_step_or_event_model_attribute()
    {
        var unmarked = VocabularySteps.Awaitable(typeof(WolverineSpec).Assembly)
            .Where(x => !VocabularySteps.CarriesAMarker(x))
            .Select(VocabularySteps.Describe)
            .Except(NotMarkableOnBobcat150)
            .ToList();

        unmarked.ShouldBeEmpty(
            "BOBCAT043 cannot report a forgotten await on these. Give each the Event Model role it plays, or " +
            "[EventModelRole(SliceRole.Document, nameof(...))] when it plays none (never [Then], which records the call twice)");
    }

    [Fact]
    public void the_audit_reads_the_steps_it_should()
    {
        var steps = VocabularySteps.Awaitable(typeof(WolverineSpec).Assembly).Select(VocabularySteps.Describe).ToList();

        // The GH-6688 delivery steps, on the spec and on the scenario
        steps.ShouldContain("WolverineSpec.ThenSendAttempts(Uri, Int32)");
        steps.ShouldContain("WolverineScenario.ThenSendAttempts(String, Int32)");
        steps.ShouldContain("WolverineSpec.ThenOutboxIsEmpty(String)");
        steps.ShouldContain("WolverineSpec.ThenNoOutgoingEnvelopesFor(Uri, String)");
        steps.ShouldContain("WolverineSpec.WhenReceivedRaw(Uri, Byte[], IReadOnlyDictionary`2, Func`2)");

        // ...and the exemptions name steps that still exist
        foreach (var exempt in NotMarkableOnBobcat150) steps.ShouldContain(exempt);

        // A getter that hands back a value is not a step
        steps.ShouldNotContain(x => x.Contains(".TheStreamVersion("));
    }
}

public class bobcat043_reports_an_unawaited_wolverine_step
{
    private static string specCalling(string body, string modifiers = "async Task") =>
        $$"""
          using System;
          using System.Threading.Tasks;
          using Bobcat;
          using Wolverine.Bobcat;

          namespace Specs;

          public record ReserveRoom(Guid Id);

          [BobcatFeature("Hotel")]
          public class sending_failures : WolverineSpec
          {
              public sending_failures() : base((IServiceProvider)null!) { }

              public {{modifiers}} a_failed_send_is_retried()
              {
                  {{body}}
              }
          }
          """;

    [Theory]
    [InlineData("ThenSendAttempts(\"stub://rooms\", 3);", "ThenSendAttempts")]
    [InlineData("ThenSendAttempts(new Uri(\"stub://rooms\"), 3);", "ThenSendAttempts")]
    [InlineData("ThenOutboxIsEmpty();", "ThenOutboxIsEmpty")]
    [InlineData("ThenNoOutgoingEnvelopesFor(\"stub://rooms\");", "ThenNoOutgoingEnvelopesFor")]
    [InlineData("WhenReceivedRaw(\"stub://rooms\", \"{}\");", "WhenReceivedRaw")]
    [InlineData("_ = ThenSaga<global::Wolverine.Saga>(Guid.NewGuid());", "ThenSaga")]
    public void an_unawaited_step_is_reported_at_the_call(string body, string step)
    {
        var warning = GeneratorRun.Diagnostics(specCalling(body)).Where(x => x.Id == "BOBCAT043").ShouldHaveSingleItem();

        warning.GetMessage().ShouldStartWith($"'{step}' returns ");
        warning.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(warning.Location.SourceSpan).ShouldStartWith(step);
    }

    [Fact]
    public void the_rehearsals_case_a_synchronous_test_where_the_compiler_says_nothing_is_reported()
    {
        var diagnostics = GeneratorRun.Diagnostics(specCalling("ThenSendAttempts(\"stub://rooms\", 3);", modifiers: "void"));

        diagnostics.Where(x => x.Id == "BOBCAT043").ShouldHaveSingleItem()
            .GetMessage().ShouldStartWith("'ThenSendAttempts' returns Task and is not awaited");
    }

    [Theory]
    [InlineData("await ThenSendAttempts(\"stub://rooms\", 3);")]
    [InlineData("await ThenOutboxIsEmpty();")]
    [InlineData("ThenNoEvents();")]
    public void an_awaited_step_and_a_synchronous_one_are_not(string body)
        => GeneratorRun.Diagnostics(specCalling(body)).Where(x => x.Id == "BOBCAT043").ShouldBeEmpty();
}

/// <summary>
/// Bobcat's generator, the one this project builds with, run over a snippet that references this test host's own
/// assemblies -- WolverineFx.Bobcat among them -- so the vocabulary is read from metadata, as a spec project reads it.
/// </summary>
internal static class GeneratorRun
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Where(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        .Select(x => (MetadataReference)MetadataReference.CreateFromFile(x))
        .ToImmutableArray());

    private static readonly Lazy<ImmutableArray<IIncrementalGenerator>> Generators = new(() =>
    {
        var path = typeof(GeneratorRun).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(x => x.Key == "BobcatGenerators").Value;
        path.ShouldNotBeNullOrEmpty("the test project stamps the path of Bobcat.Generators.dll it builds with");

        return Assembly.LoadFrom(path!).GetTypes()
            .Where(x => typeof(IIncrementalGenerator).IsAssignableFrom(x) && !x.IsAbstract &&
                        x.GetCustomAttributes<GeneratorAttribute>().Any())
            .Select(x => (IIncrementalGenerator)Activator.CreateInstance(x)!)
            .ToImmutableArray();
    });

    public static IReadOnlyList<Diagnostic> Diagnostics(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create("SpecProject",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        // The snippet itself must compile, or a missing diagnostic proves nothing
        compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        Generators.Value.ShouldNotBeEmpty();
        CSharpGeneratorDriver.Create(Generators.Value.Select(x => x.AsSourceGenerator()), parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);

        return diagnostics;
    }
}
