#if NET10_0
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6085, end to end and in memory: what <c>critterstack model import</c> runs back to back. The import writes the
/// stubs and the chapter's definition, <c>write-specs</c> writes the specifications, and <c>scaffold</c> plans the
/// skeletons from the compiled definition. Everything compiles together, and every act reaches a skeleton: a
/// <c>WhenReceived</c> a handler for its message, a <c>WhenPosted</c> an endpoint at its route. Then the review step's
/// edit (<c>TriggerKind.Human</c> to <c>TriggerKind.Http</c>), and the same again with the regenerated specifications.
/// </summary>
public class ModelImportRoundTripTests
{
    private static readonly Regex Received = new(@"WhenReceived\(Specify<(\w+)>", RegexOptions.Compiled);
    private static readonly Regex Posted = new(@"WhenPosted\(Specify<(\w+)>\(\)[^;]*?, ""([^""]+)""\);", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex Endpoint = new(@"\[WolverinePost\(""([^""]+)""\)\]", RegexOptions.Compiled);

    [Fact]
    public async Task a_human_triggered_board_imports_specifies_and_scaffolds_into_specs_that_reach_their_handlers()
    {
        var (specs, stubs) = K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides);
        var app = appSources(stubs);
        app.Single(x => x.Key.EndsWith("FosteringADogModel.cs")).Value.ShouldContain("TriggerKind.Human)");

        var round = await roundTrip(app, specs.Files.Select(x => (x.Path, x.Content)).ToList());

        // Every command is a message handler, and every specification receives its message
        round.Received.Order().ShouldBe(["ApplyToFoster", "ApproveFosterCaregiver", "PlaceDogInFoster"]);
        round.Posted.ShouldBeEmpty();
        round.Endpoints.ShouldBeEmpty();
        round.Received.Except(round.Handled).ShouldBeEmpty("a message no scaffolded handler takes");

        // ...and reaches the TODO the scaffold left in it, not a 404
        round.Todo["PlaceDogInFoster"].ShouldBeOfType<NotImplementedException>().Message.ShouldStartWith("TODO");
    }

    [Fact]
    public async Task after_the_review_makes_the_trigger_http_the_regenerated_specs_post_to_the_scaffolded_endpoints()
    {
        var (_, stubs) = K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides);
        var app = appSources(stubs);

        // The review step, as the README and the demo runbook write it
        var definition = app.Single(x => x.Key.EndsWith("FosteringADogModel.cs")).Key;
        app[definition] = app[definition].Replace("TriggerKind.Human)", "TriggerKind.Http)");

        // write-specs reads the application's compiled definition, so it follows the edit
        var (assembly, context) = compile("CritterCrush.Reviewed", app.Select(x => (x.Key, x.Value)).ToList());
        CodeDeclarations declared;
        try
        {
            declared = new CodeDeclarations(await definitionsIn(assembly));
        }
        finally
        {
            context.Unload();
        }

        var (specs, _) = K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides, declared: declared);
        var round = await roundTrip(app, specs.Files.Select(x => (x.Path, x.Content)).ToList());

        round.Received.ShouldBeEmpty();
        round.Posted.Select(x => x.Command).Order().ShouldBe(["ApplyToFoster", "ApproveFosterCaregiver", "PlaceDogInFoster"]);
        round.Posted.Select(x => x.Route).Except(round.Endpoints).ShouldBeEmpty("a route no scaffolded endpoint answers");
        round.Posted.ShouldContain(("PlaceDogInFoster", "/api/place-dog-in-foster"));
    }

    private sealed record RoundTrip(
        IReadOnlyList<string> Received,
        IReadOnlyList<(string Command, string Route)> Posted,
        IReadOnlyList<string> Endpoints,
        IReadOnlyList<string> Handled,
        IReadOnlyDictionary<string, Exception> Todo);

    /// <summary>The application as the import leaves it: the stubs (identities among them) and the chapter's definition, by path.</summary>
    private static Dictionary<string, string> appSources(global::Bobcat.EventModel.CSharpModelWriter.Output stubs)
    {
        var app = stubs.StubFiles.Concat(stubs.DefinitionFiles).ToDictionary(x => "App/" + x.Path, x => x.Content);
        app["App/Program.cs"] = "public class Program;\n";
        return app;
    }

    /// <summary>
    /// Compiles the application, plans the scaffold from its compiled definition, compiles the application, the
    /// skeletons and the specifications together, and reads what the acts call for against what the skeletons give.
    /// </summary>
    private static async Task<RoundTrip> roundTrip(Dictionary<string, string> app, IReadOnlyList<(string Path, string Content)> specs)
    {
        var (appAssembly, appContext) = compile("CritterCrush", app.Select(x => (x.Key, x.Value)).ToList());
        ScaffoldPlan plan;
        try
        {
            var models = await definitionsIn(appAssembly);
            var model = models.ShouldHaveSingleItem();
            plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = "CritterCrush",
                ResolveType = d => appAssembly.GetTypes().FirstOrDefault(x => x.Name == d.Name),
                WolverineHttp = true,
                StrongTypedIds = true,
            });
        }
        finally
        {
            appContext.Unload();
        }

        // The skeletons land in files of their own here: nothing reports where the stubs live, so nothing is appended
        var skeletons = plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null).Select(x => ("Scaffold/" + x.RelativePath, x.Code!)).ToList();
        skeletons.ShouldNotBeEmpty();
        var skeletonCode = string.Join("\n", skeletons.Select(x => x.Item2));
        var specCode = string.Join("\n", specs.Select(x => x.Content));

        var (assembly, context) = compile("CritterCrush.Specs", app.Select(x => (x.Key, x.Value)).Concat(skeletons).Concat(specs).ToList());
        try
        {
            // A handler is a class whose Handle method takes the command first, outside an HTTP endpoint
            var handlerMethods = assembly.GetTypes()
                .SelectMany(x => x.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(x => x.Name is "Handle" or "HandleAsync" && x.GetParameters().Length > 0
                            && !x.GetCustomAttributes().Any(a => a.GetType().Name == "WolverinePostAttribute"))
                .ToList();

            var todo = new Dictionary<string, Exception>();
            foreach (var method in handlerMethods)
            {
                var commandType = method.GetParameters()[0].ParameterType;
                // The handler throws before it reads anything, so a blank command and no services are enough
                var arguments = method.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
                arguments[0] = RuntimeHelpers.GetUninitializedObject(commandType);
                var target = method.IsStatic ? null : RuntimeHelpers.GetUninitializedObject(method.DeclaringType!);

                try
                {
                    var result = method.Invoke(target, arguments);
                    if (result is Task task) await task;
                }
                catch (TargetInvocationException e) when (e.InnerException is not null)
                {
                    todo[commandType.Name] = e.InnerException;
                }
                catch (Exception e)
                {
                    todo[commandType.Name] = e;
                }
            }

            return new RoundTrip(
                Received.Matches(specCode).Select(x => x.Groups[1].Value).ToList(),
                Posted.Matches(specCode).Select(x => (x.Groups[1].Value, x.Groups[2].Value)).ToList(),
                Endpoint.Matches(skeletonCode).Select(x => x.Groups[1].Value).ToList(),
                handlerMethods.Select(x => x.GetParameters()[0].ParameterType.Name).Distinct().ToList(),
                todo);
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task<IReadOnlyList<EventModelDescriptor>> definitionsIn(Assembly assembly)
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var models = new List<EventModelDescriptor>();
        foreach (var type in assembly.GetTypes().Where(x => typeof(EventModelDefinition).IsAssignableFrom(x) && !x.IsAbstract))
        {
            if (await EventModelDefinitionSource.For(type).TryCreateAsync(services, CancellationToken.None) is { } model) models.Add(model);
        }

        return models;
    }

    private static (Assembly Assembly, AssemblyLoadContext Context) compile(string name, IReadOnlyList<(string Path, string Content)> sources)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(PendingSpecCompilationTests).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => MetadataReference.CreateFromFile(x));

        var compilation = CSharpCompilation.Create(name,
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, new CSharpParseOptions(LanguageVersion.Preview), x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        var errors = emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors));

        var context = new AssemblyLoadContext(name, isCollectible: true);
        stream.Position = 0;
        return (context.LoadFromStream(stream), context);
    }
}
#endif
