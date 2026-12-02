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
/// skeletons from the compiled definition, with nobody reviewing the screen-triggered (<c>TriggerKind.Human</c>)
/// commands in between. Everything compiles together, every act reaches a skeleton -- a <c>WhenPosted</c> an endpoint
/// at its route, a <c>WhenReceived</c> a handler for its message -- and that skeleton throws the scaffold's TODO, which
/// is where a red specification lands instead of a 404.
/// </summary>
public class ModelImportRoundTripTests
{
    private static readonly Regex Received = new(@"WhenReceived\(Specify<(\w+)>", RegexOptions.Compiled);
    private static readonly Regex Posted = new(@"WhenPosted\(Specify<(\w+)>\(\)[^;]*?, ""([^""]+)""\);", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly string[] Commands = ["ApplyToFoster", "ApproveFosterCaregiver", "PlaceDogInFoster"];

    [Fact]
    public async Task a_human_triggered_board_imports_specifies_and_scaffolds_into_specs_that_reach_their_endpoints()
    {
        var (specs, stubs) = K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides);
        var app = appSources(stubs);
        app.Single(x => x.Key.EndsWith("FosteringADogModel.cs")).Value.ShouldContain("TriggerKind.Human)");

        var round = await roundTrip(app, specs, wolverineHttp: true);

        // write-specs --acts board posts every screen-triggered command, and scaffold writes the endpoint it posts to
        round.Received.ShouldBeEmpty();
        round.Posted.Select(x => x.Command).Order().ShouldBe(Commands);
        round.Posted.Select(x => x.Route).Except(round.Endpoints.Keys).ShouldBeEmpty("a route no scaffolded endpoint answers");
        round.Posted.ShouldContain(("PlaceDogInFoster", "/api/place-dog-in-foster"));

        // ...and each endpoint throws the TODO the scaffold left in it
        foreach (var (_, route) in round.Posted) round.Endpoints[route].ShouldBeTodo(route);
    }

    [Fact]
    public async Task without_wolverine_http_the_message_acts_reach_the_scaffolded_handlers()
    {
        // The application maps no Wolverine.HTTP endpoints: scaffold writes handlers, and its notice says --acts message
        var (specs, stubs) = K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides, acts: ActStyle.Message);
        var round = await roundTrip(appSources(stubs), specs, wolverineHttp: false);

        round.Posted.ShouldBeEmpty();
        round.Endpoints.ShouldBeEmpty();
        round.Received.Order().ShouldBe(Commands);
        round.Received.Except(round.Handlers.Keys).ShouldBeEmpty("a message no scaffolded handler takes");

        foreach (var command in round.Received) round.Handlers[command].ShouldBeTodo(command);
    }

    private sealed record RoundTrip(
        IReadOnlyList<string> Received,
        IReadOnlyList<(string Command, string Route)> Posted,
        IReadOnlyDictionary<string, Exception?> Endpoints,
        IReadOnlyDictionary<string, Exception?> Handlers);

    /// <summary>The application as the import leaves it: the stubs (identities among them) and the chapter's definition, by path.</summary>
    private static Dictionary<string, string> appSources(global::Bobcat.EventModel.CSharpModelWriter.Output stubs)
    {
        var app = stubs.StubFiles.Concat(stubs.DefinitionFiles).ToDictionary(x => "App/" + x.Path, x => x.Content);
        app["App/Program.cs"] = "public class Program;\n";
        return app;
    }

    /// <summary>
    /// Compiles the application, plans the scaffold from its compiled definition, compiles the application, the
    /// skeletons and the specifications together, and calls each skeleton: an endpoint by its route, a handler by the
    /// message it takes.
    /// </summary>
    private static async Task<RoundTrip> roundTrip(Dictionary<string, string> app, GeneratedSpecs generated, bool wolverineHttp)
    {
        var (appAssembly, appContext) = compile("CritterCrush", app.Select(x => (x.Key, x.Value)).ToList());
        ScaffoldPlan plan;
        try
        {
            var model = (await definitionsIn(appAssembly)).ShouldHaveSingleItem();
            plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = "CritterCrush",
                ResolveType = d => appAssembly.GetTypes().FirstOrDefault(x => x.Name == d.Name),
                WolverineHttp = wolverineHttp,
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
        var specs = generated.Files.Select(x => (x.Path, x.Content)).ToList();
        var specCode = string.Join("\n", specs.Select(x => x.Content));

        var (assembly, context) = compile("CritterCrush.Specs", app.Select(x => (x.Key, x.Value)).Concat(skeletons).Concat(specs).ToList());
        try
        {
            var methods = assembly.GetTypes()
                .Where(x => x.Namespace?.StartsWith("CritterCrush", StringComparison.Ordinal) == true && !x.Namespace.Contains(".Specs"))
                .SelectMany(x => x.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .ToList();

            var endpoints = new Dictionary<string, Exception?>();
            var handlers = new Dictionary<string, Exception?>();
            foreach (var method in methods)
            {
                var post = method.GetCustomAttributesData().FirstOrDefault(x => x.AttributeType.Name == "WolverinePostAttribute");
                if (post is not null)
                {
                    endpoints[(string)post.ConstructorArguments[0].Value!] = await call(method);
                }
                else if (method.Name is "Handle" or "HandleAsync" && method.GetParameters().Length > 0)
                {
                    handlers[method.GetParameters()[0].ParameterType.Name] = await call(method);
                }
            }

            return new RoundTrip(
                Received.Matches(specCode).Select(x => x.Groups[1].Value).ToList(),
                Posted.Matches(specCode).Select(x => (x.Groups[1].Value, x.Groups[2].Value)).ToList(),
                endpoints,
                handlers);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// Calls a skeleton with a blank command first and nothing else: it throws before it reads anything. The exception
    /// it throws, or null when it returned.
    /// </summary>
    private static async Task<Exception?> call(MethodInfo method)
    {
        var parameters = method.GetParameters();
        var arguments = parameters.Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        if (parameters.Length > 0 && parameters[0].ParameterType is { IsClass: true, IsAbstract: false } first && first != typeof(string))
        {
            arguments[0] = RuntimeHelpers.GetUninitializedObject(first);
        }

        var target = method.IsStatic ? null : RuntimeHelpers.GetUninitializedObject(method.DeclaringType!);
        try
        {
            var result = method.Invoke(target, arguments);
            if (result is Task task) await task;
            return null;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            return e.InnerException;
        }
        catch (Exception e)
        {
            return e;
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

internal static class SkeletonAssertions
{
    /// <summary>The skeleton threw the scaffold's <c>NotImplementedException("TODO: …")</c>.</summary>
    public static void ShouldBeTodo(this Exception? thrown, string skeleton)
        => thrown.ShouldBeOfType<NotImplementedException>($"{skeleton} should throw the scaffold's TODO")
            .Message.ShouldStartWith("TODO", customMessage: skeleton);
}
#endif
