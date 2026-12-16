#if NET10_0
using System.Reflection;
using System.Text.RegularExpressions;
using Alba;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Resources;
using JasperFx.RuntimeCompiler;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace Wolverine.Bobcat.EventModel.Tests.GoldenScaffold;

/// <summary>
/// GH-6621: the golden scaffold fixture. <c>scaffold --pending-specs</c> over ShopFloor, a ShoppingCart-sized model
/// declaring every pattern (<see cref="ShopFloorApp"/>), with everything it writes and reports checked against
/// <c>Goldens/shopfloor-scaffold.txt</c>; then the scaffolded application and the spec project it wrote compile, the
/// application's code generation compiles every handler and endpoint, and its host starts on Marten and runs them.
/// Regenerate the golden file with <c>WOLVERINE_UPDATE_SPEC_GOLDENS=1</c> and read the diff before committing it.
/// </summary>
public class GoldenScaffoldTests : IClassFixture<ScaffoldedShopFloor>
{
    private readonly ScaffoldedShopFloor _shop;

    public GoldenScaffoldTests(ScaffoldedShopFloor shop)
    {
        _shop = shop;
    }

    [Fact]
    public void everything_the_scaffold_writes_and_reports_matches_the_golden_file()
    {
        Goldens.Check("shopfloor-scaffold", _shop.Snapshot);
    }

    [Fact]
    public void the_scaffolded_application_compiles()
    {
        _shop.App.GetType("ShopFloor.Boxes.PackMealEndpoint", true).ShouldNotBeNull();
    }

    [Fact]
    public void the_spec_project_the_scaffold_wrote_compiles_against_the_application()
    {
        _shop.SpecErrors.ShouldBeEmpty();
    }

    [Fact]
    public void the_spec_project_went_into_the_solution()
    {
        File.ReadAllText(Path.Combine(_shop.Root, "ShopFloor.slnx")).ShouldContain("<Project Path=\"ShopFloor.Specs/ShopFloor.Specs.csproj\" />");
        _shop.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.SpecProjectCheck && x.Message.Contains("not in ShopFloor.slnx"));
    }

    [Fact]
    public void no_generated_file_carries_a_banner()
    {
        foreach (var (path, content) in _shop.Files)
        {
            content.ShouldNotContain("Scaffolded by", customMessage: path);
            content.ShouldNotContain("It is yours now", customMessage: path);
            content.ShouldNotContain("Written by", customMessage: path);
        }
    }
}

/// <summary>The scaffold run over ShopFloor, the compiled results, and a host started on them, once for every test.</summary>
public class ScaffoldedShopFloor : IAsyncLifetime
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "wolverine-golden-scaffold-" + Guid.NewGuid().ToString("N"));
    public string AppDirectory => Path.Combine(Root, ShopFloorApp.Name);
    public string SpecsDirectory => Path.Combine(Root, ShopFloorApp.Name + ".Specs");

    public IReadOnlyList<ScaffoldNotice> Notices { get; private set; } = [];
    public IReadOnlyList<(string Path, string Content)> Files { get; private set; } = [];
    public string Snapshot { get; private set; } = "";
    public Assembly App { get; private set; } = null!;
    public string[] SpecErrors { get; private set; } = [];

    public ValueTask InitializeAsync()
    {
        ShopFloorApp.Write(Root);

        // What `wolverine scaffold` resolves name-only declarations against: the application as it is before the scaffold
        // A name of its own per fixture: both test classes build one, and a second emit to one path collides with the
        // first fixture's loaded assembly
        var pristine = compile($"ShopFloorPristine{Guid.NewGuid():N}", appSources(), out var pristineErrors);
        pristineErrors.ShouldBeEmpty();

        var model = ShopFloorApp.Model();
        var types = pristine!.GetTypes().Where(x => !x.IsNested).GroupBy(x => x.Name).ToDictionary(x => x.Key, x => x.First());
        Func<TypeDescriptor, Type?> resolve = descriptor => types.GetValueOrDefault(descriptor.Name);

        var plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = ShopFloorApp.Name,
            ResolveType = resolve,
            FileExists = path => File.Exists(Path.Combine(AppDirectory, path)),
            FindSourceFile = findSourceFile,
            WolverineHttp = true,
            ImplicitUsings = true,
            MultiStreamProjectionBase = "Marten.Events.Projections.MultiStreamProjection",
            StreamIdentity = StreamIdentity.AsGuid,
            // What ScaffoldCommand reads off the host: Marten, with Marten.AspNetCore through WolverineFx.Http.Marten
            EventStore = "marten",
            StoreAspNetCoreReferenced = true
        });

        // As ScaffoldCommand writes the plan: new files, Apply methods inserted, handlers appended
        foreach (var file in plan.Files)
        {
            var target = Path.Combine(AppDirectory, file.RelativePath);
            if (file.InsertInto is not null)
            {
                File.WriteAllText(target, SliceScaffolder.InsertInto(File.ReadAllText(target), file).ShouldNotBeNull());
            }
            else if (file.AppendClass is not null)
            {
                File.WriteAllText(target, SliceScaffolder.AppendTo(File.ReadAllText(target), file).ShouldNotBeNull());
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, file.Code);
            }
        }

        // GH-6685: the application's host as ScaffoldCommand has it, built from the pristine ShopFloorHost and never started
        using var unstarted = Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            pristine.GetType("ShopFloor.ShopFloorHost", true)!.GetMethod("Configure")!.Invoke(null, [opts]);
            opts.Discovery.DisableConventionalDiscovery();
        }).Build();

        var specs = new PendingSpecScaffolder().Scaffold(new PendingSpecRequest
        {
            Model = model,
            Plan = plan,
            RootNamespace = ShopFloorApp.Name,
            OutputDirectory = AppDirectory,
            ResolveType = resolve,
            WolverineHttp = true,
            Store = "marten",
            StreamIdentity = StreamIdentity.AsGuid,
            // What ScaffoldCommand reads off the host: the kitchen's listener
            ExternalTransports = ["TCP Sockets"],
            // GH-6685: and, as ScaffoldCommand reads them off the host built but never started, the courier's sending
            // failure rule and the kitchen's raw-JSON listener
            SendingFailureRoutes = ScaffoldCommand.SendingFailureRoutesOf(unstarted.GetRuntime(),
                model.Slices.SelectMany(x => x.PublishedMessages).Select(resolve).OfType<Type>()),
            RawJsonListeners = ScaffoldCommand.RawJsonListenersOf(unstarted.GetRuntime().Options)
        });

        Notices = plan.Notices.Concat(specs.Notices).ToList();
        Files = Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
            .Select(x => (Path: Path.GetRelativePath(Root, x).Replace('\\', '/'), Content: File.ReadAllText(x).ReplaceLineEndings("\n")))
            .OrderBy(x => x.Path, StringComparer.Ordinal)
            .ToList();
        Snapshot = snapshot();

        App = compile($"ShopFloor{Guid.NewGuid():N}", appSources(), out var appErrors)!;
        appErrors.ShouldBeEmpty();

        compile($"ShopFloorSpecs{Guid.NewGuid():N}",
            Directory.GetFiles(SpecsDirectory, "*.cs", SearchOption.AllDirectories).Select(x => (x, File.ReadAllText(x)))
                .Append(("SpecImplicitUsings.cs", implicitUsings(SdkUsings))),
            out var specErrors, App, emit: false);
        SpecErrors = specErrors;

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // a file still held open: the temp directory is cleaned up eventually
        }

        return ValueTask.CompletedTask;
    }

    // The application as `dotnet build` sees it: every source file but Program.cs's top-level statements, the Web SDK's
    // implicit usings, and the Program the spec project's fixture starts
    private IEnumerable<(string Path, string Content)> appSources()
        => Directory.GetFiles(AppDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(x => Path.GetFileName(x) != "Program.cs")
            .Select(x => (x, File.ReadAllText(x)))
            .Append(("ImplicitUsings.cs", implicitUsings(WebSdkUsings)))
            .Append(("ProgramStub.cs", "public partial class Program;\n"));

    // As ScaffoldCommand.SourceFiles finds a declaration: the file named for the type first, then any that declares it
    private string? findSourceFile(Type type)
    {
        var declaration = new Regex($@"\b(class|record|struct|interface)\s+(class\s+|struct\s+)?{Regex.Escape(type.Name)}\b");
        var files = Directory.GetFiles(AppDirectory, "*.cs", SearchOption.AllDirectories);
        var found = files.Where(x => Path.GetFileNameWithoutExtension(x) == type.Name).FirstOrDefault(x => declaration.IsMatch(File.ReadAllText(x)))
                    ?? files.FirstOrDefault(x => declaration.IsMatch(File.ReadAllText(x)));
        return found is null ? null : Path.GetRelativePath(AppDirectory, found);
    }

    // Every file under the solution root, the notices, and nothing that changes from one Wolverine or Bobcat release to
    // the next: the pinned package versions read as a placeholder
    private string snapshot()
    {
        string normalize(string text)
            => Regex.Replace(text.Replace(Root, "<root>"), @"<(\w+Version) Condition=""'\$\(\1\)' == ''"">[^<]+</\1>",
                m => $"<{m.Groups[1].Value} Condition=\"'$({m.Groups[1].Value})' == ''\">*</{m.Groups[1].Value}>");

        var files = Files.Select(x => $"// ===== {x.Path} =====\n{normalize(x.Content).TrimEnd('\n')}\n");
        var notices = Notices.Select(x => normalize(x.ToString()));

        return string.Join("\n", files) + "\n// ===== notices =====\n" + string.Join("\n", notices) + "\n";
    }

    private static readonly string[] SdkUsings =
        ["System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks"];

    private static readonly string[] WebSdkUsings =
    [
        .. SdkUsings, "System.Net.Http.Json", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Http",
        "Microsoft.AspNetCore.Routing", "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging"
    ];

    private static string implicitUsings(IEnumerable<string> namespaces) => string.Concat(namespaces.Select(x => $"global using global::{x};\n"));

    private static readonly Lazy<MetadataReference[]> references = new(() =>
    {
        // What the application and the spec project build against: everything this test project has, which is what
        // WolverineFx.Http.Marten, WolverineFx.Bobcat.Http, Alba and xunit.v3 bring
        Type[] loaded =
        [
            typeof(IDocumentStore), typeof(WolverineHttpOptions), typeof(IAlbaHost), typeof(global::Bobcat.Xunit.BobcatSpecAttribute),
            typeof(Wolverine.Bobcat.Http.WolverineHttpSpec), typeof(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryContentRootAttribute)
        ];
        loaded.ShouldNotBeEmpty();

        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Concat(Directory.GetFiles(AppContext.BaseDirectory, "*.dll"))
            .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && x.Location.Length > 0).Select(x => x.Location));

        return paths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(x => (MetadataReference)MetadataReference.CreateFromFile(x.First()))
            .ToArray();
    });

    private Assembly? compile(string name, IEnumerable<(string Path, string Content)> sources, out string[] errors, Assembly? app = null,
        bool emit = true)
    {
        var refs = app is null ? references.Value : [..references.Value, MetadataReference.CreateFromFile(app.Location)];
        var compilation = withEventSourceGenerator(CSharpCompilation.Create(name,
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, path: x.Path)),
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)));

        if (!emit)
        {
            errors = compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToArray();
            return null;
        }

        var path = Path.Combine(Path.GetTempPath(), name + ".dll");
        var emitted = compilation.Emit(path);
        errors = emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToArray();
        return emitted.Success ? Assembly.LoadFrom(path) : null;
    }

    // An application's build runs JasperFx.Events.SourceGenerator over its files, the version the store packages bring
    private static CSharpCompilation withEventSourceGenerator(CSharpCompilation compilation)
    {
        var version = typeof(IEvent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var path = Path.Combine(packages, "jasperfx.events.sourcegenerator", version, "analyzers", "dotnet", "cs", "JasperFx.Events.SourceGenerator.dll");
        File.Exists(path).ShouldBeTrue($"JasperFx.Events.SourceGenerator {version} is not at {path}");

        var generators = Assembly.LoadFrom(path).GetTypes()
            .Where(x => !x.IsAbstract && typeof(IIncrementalGenerator).IsAssignableFrom(x) && x.IsDefined(typeof(GeneratorAttribute)))
            .Select(x => ((IIncrementalGenerator)Activator.CreateInstance(x)!).AsSourceGenerator())
            .ToArray();

        CSharpGeneratorDriver.Create(generators).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _);
        return (CSharpCompilation)generated;
    }

    /// <summary>The scaffolded application's host on Marten, as its Program.cs builds it, with the kitchen's broker stubbed out.</summary>
    public async Task<IAlbaHost> StartAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            App.GetType("ShopFloor.ShopFloorHost", true)!.GetMethod("Configure")!.Invoke(null, [opts]);

            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Policies.AutoApplyTransactions();
            // The scaffolded application is the application assembly: its handlers are found by their Handler suffix, as
            // they would be in the application itself
            opts.ApplicationAssembly = App;
            opts.Discovery.IncludeAssembly(App);
        });

        builder.Services.DisableAllExternalWolverineTransports();
        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "golden_scaffold_6621";
            m.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine().UseLightweightSessions();
        builder.Services.AddWolverineHttp();

        // Set up, never reset: a reset clears resources other hosts in this test run share
        builder.Services.AddResourceSetupOnStartup();

        var app = App;
        return await AlbaHost.For(builder, web => web.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("A scaffolded endpoint", type => type.Assembly == app);
                q.Excludes.WithCondition("Not a scaffolded endpoint", type => type.Assembly != app);
            })));
    }
}

/// <summary>GH-6621: the scaffolded ShopFloor's code generation, and its host started on Marten (PostgreSQL).</summary>
public class GoldenScaffoldHostTests : IClassFixture<ScaffoldedShopFloor>, IAsyncLifetime
{
    private readonly ScaffoldedShopFloor _shop;
    private IAlbaHost _host = null!;

    public GoldenScaffoldHostTests(ScaffoldedShopFloor shop)
    {
        _shop = shop;
    }

    public async ValueTask InitializeAsync() => _host = await _shop.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public void codegen_compiles_every_handler_and_endpoint_the_scaffold_wrote()
    {
        // What `codegen test` does: generate the code for every chain and compile it, one file at a time
        var collections = _host.Services.GetServices<ICodeFileCollection>().ToArray();
        var builder = new DynamicCodeBuilder(_host.Services, collections)
        {
            ServiceVariableSource = _host.Services.GetService<IServiceVariableSource>()
        };

        var compiler = _host.Services.GetRequiredService<IAssemblyGenerator>();
        var compiled = new List<string>();
        builder.TryBuildAndCompileAll((assembly, services) =>
        {
            compiler.Compile(assembly, services);
            compiled.AddRange(assembly.GeneratedTypes.Select(x => x.TypeName));
        });

        // The six endpoints and the five message handlers the scaffold wrote, each compiled
        var names = string.Join(", ", compiled);
        foreach (var expected in new[]
                 {
                     "open_box", "pack_meal", "unpack_meal", "seal_box", "relabel_box", "boxes_boxId", "RecipeStockReported", "BoxSealed", "DispatchBox",
                     "RecipeRetired", "SwapMeal"
                 })
        {
            compiled.ShouldContain(x => x.Contains(expected, StringComparison.OrdinalIgnoreCase), $"{expected} is not among {names}");
        }
    }

    [Fact]
    public void a_keyed_read_that_finds_nothing_is_a_null_not_a_404()
    {
        // GH-6625: [Entity(nameof(PackMeal.RecipeId))] RecipeStock? is not required by its nullability, so the scaffold
        // writes no Required = false, and the generated endpoint loads the RecipeStock without stopping on a null
        _shop.Snapshot.ShouldContain("[Entity(nameof(PackMeal.RecipeId))] RecipeStock? recipeStock)");
        _shop.Snapshot.ShouldNotContain("Required = false");

        var collections = _host.Services.GetServices<ICodeFileCollection>().ToArray();
        var builder = new DynamicCodeBuilder(_host.Services, collections)
        {
            ServiceVariableSource = _host.Services.GetService<IServiceVariableSource>()
        };

        var compiler = _host.Services.GetRequiredService<IAssemblyGenerator>();
        string? source = null;
        builder.TryBuildAndCompileAll((assembly, services) =>
        {
            compiler.Compile(assembly, services);
            // pack_meal, not unpack_meal
            source ??= assembly.GeneratedTypes
                .FirstOrDefault(x => Regex.IsMatch(x.TypeName, "(^|_)pack_meal$", RegexOptions.IgnoreCase))?.SourceCode;
        });

        source.ShouldNotBeNull();
        source.ShouldContain("recipeStock", Case.Sensitive, source);
        source.ShouldNotMatch(@"recipeStock\s*(==|is)\s*null", source);
    }

    [Fact]
    public async Task the_streamed_view_query_is_a_404_for_a_box_that_does_not_exist()
    {
        // GH-6649: StreamAggregate<BoxContents> streams the view straight from Marten, and answers 404 for an unknown stream
        _shop.Snapshot.ShouldContain("public static StreamAggregate<BoxContents> Get(Guid boxId, IDocumentSession session) => new(session, boxId);");

        await _host.Scenario(x =>
        {
            x.Get.Url($"/api/boxes/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public void an_endpoint_returning_events_to_append_first_is_a_204_without_empty_response()
    {
        // GH-6649 (GH-6647): the scaffold writes no [EmptyResponse] where Wolverine.HTTP infers no body by itself
        var relabel = _shop.Files.Single(x => x.Path == "ShopFloor/Boxes/RelabelBox.cs").Content;
        relabel.ShouldContain("public static EventsToAppend Post(RelabelBox command, [WriteModel] Box box)");
        relabel.ShouldNotContain("[EmptyResponse]");

        var endpoint = _host.Services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == "/api/relabel-box");
        var produces = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().ToArray();
        produces.ShouldContain(x => x.StatusCode == 204);
        produces.ShouldNotContain(x => x.StatusCode == 200);
    }

    [Fact]
    public void the_streamed_view_query_is_described_as_the_view_and_a_404()
    {
        // GH-6649: what OpenAPI reads -- a 200 with BoxContents' schema as JSON, and the 404
        var endpoint = _host.Services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == "/api/boxes/{boxId}");
        var produces = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().ToArray();

        produces.ShouldContain(x => x.StatusCode == 200 && x.Type == _shop.App.GetType("ShopFloor.Boxes.BoxContents", true) &&
                                    x.ContentTypes.Contains("application/json"));
        produces.ShouldContain(x => x.StatusCode == 404);
    }

    [Fact]
    public void a_scaffolded_validate_is_a_pure_function_yielding_nothing_until_its_rules_are_written()
    {
        // GH-6649: IEnumerable<string>, one yield per declared refusal behind a guard that is false until the rule is written,
        // so the pending unit tests can call it directly
        var endpoint = _shop.App.GetType("ShopFloor.Boxes.SealBoxEndpoint", true)!;
        var validate = endpoint.GetMethod("Validate")!;
        validate.ReturnType.ShouldBe(typeof(IEnumerable<string>));

        var command = Activator.CreateInstance(_shop.App.GetType("ShopFloor.Boxes.SealBox", true)!, Guid.NewGuid())!;
        var box = Activator.CreateInstance(_shop.App.GetType("ShopFloor.Boxes.Box", true)!)!;
        ((IEnumerable<string>)validate.Invoke(null, [command, box])!).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_scaffolded_endpoint_runs_to_its_placeholder()
    {
        var exception = await Should.ThrowAsync<Exception>(() => _host.Scenario(x =>
        {
            x.Post.Json(new { SubscriberId = Guid.NewGuid() }).ToUrl("/api/open-box");
        }));

        exception.ToString().ShouldContain("TODO: OpenBox -- ");
    }
}
#endif
