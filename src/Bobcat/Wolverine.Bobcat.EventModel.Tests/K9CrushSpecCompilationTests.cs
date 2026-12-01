#if NET10_0
using System.Reflection;
using System.Runtime.Loader;
using Bobcat.Xunit;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6075 / GH-6077: what <c>write-specs</c> writes for the two K9CRUSH chapters compiles against the stubs written
/// beside it (the bound identity member and the carried step prop have the stubs' types), and exactly the examples no
/// implementation can pass load as pending specifications. In memory, as <see cref="PendingSpecCompilationTests"/>.
/// </summary>
public class K9CrushSpecCompilationTests
{
    [Fact]
    public void the_generated_specifications_compile_and_only_the_unpassable_ones_are_pending()
    {
        var declared = new CodeDeclarations([PendingSpecScaffolderTests.declared(m =>
        {
            m.Slice("EditDogListing").Command("EditDogListing").Against("DogListing").Emits("DogListingEdited");
            m.Slice("RemoveDogListing").Command("RemoveDogListing").Against("DogListing").Emits("DogListingRemoved");
        })]);

        var outputs = new[]
        {
            K9CrushBoards.Write(K9CrushBoards.FosteringADog, K9CrushBoards.FosteringADogOverrides),
            K9CrushBoards.Write(K9CrushBoards.ShelterManagingListings, K9CrushBoards.ShelterManagingListingsOverrides, declared: declared),
        };

        var pending = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (index, (specs, stubs)) in outputs.Index())
        {
            var sources = specs.Files.Select(x => (Path: x.Path, Content: x.Content))
                .Concat(stubs.StubFiles.Select(x => (Path: "App/" + x.Path, Content: x.Content)))
                .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
                .ToList();

            foreach (var (method, isPending) in compile($"CritterCrush{index}.Specs", sources)) pending[method] = isPending;
        }

        pending.Where(x => x.Value).Select(x => x.Key).Order(StringComparer.Ordinal).ShouldBe([
            "shelter_managing_listings.applicant_notified_of_listing_change",
            "shelter_managing_listings.applications_cancelled_for_removed_listing",
            "shelter_managing_listings.dog_listing_added",
            "edit_dog_listing.dog_listing_edited",
            "remove_dog_listing.dog_listing_removed",
            "shelter_dog_listings_feature.shelter_dog_listings",
        ], ignoreOrder: true);

        pending.Where(x => !x.Value).Select(x => x.Key).ShouldBe([
            "apply_to_foster.foster_application_submitted",
            "approve_foster_caregiver.foster_caregiver_approved",
            "place_dog_in_foster.dog_placed_in_foster",
            "add_dog_listing.dog_listing_added",
            "update_listing_status.listing_status_updated",
            "update_listing_status.listing_status_update_blocked_when_target_is_adopted",
        ], ignoreOrder: true);
    }

    /// <summary>Each specification method as <c>{class}.{method}</c>, and whether it loads as pending.</summary>
    private static IEnumerable<(string Method, bool Pending)> compile(string name, IReadOnlyList<(string Path, string Content)> sources)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(PendingSpecCompilationTests).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => MetadataReference.CreateFromFile(x));

        var compilation = CSharpCompilation.Create(name,
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, new CSharpParseOptions(LanguageVersion.Preview), x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        using var assembly = new MemoryStream();
        var emitted = compilation.Emit(assembly);
        var errors = emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors));

        var context = new AssemblyLoadContext(name, isCollectible: true);
        try
        {
            assembly.Position = 0;
            return context.LoadFromStream(assembly).GetTypes()
                .SelectMany(x => x.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Select(x => (Method: x, Fact: x.GetCustomAttribute<Xunit.FactAttribute>()))
                .Where(x => x.Fact is not null)
                .Select(x => ($"{x.Method.DeclaringType!.Name}.{x.Method.Name}", x.Fact is BobcatSpecAttribute { Pending: true }))
                .ToList();
        }
        finally
        {
            context.Unload();
        }
    }
}
#endif
