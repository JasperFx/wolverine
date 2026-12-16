using Bobcat.EventModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel;

/// <summary>
/// GH-6666. Rewrites generated code so that a type a namespace would shadow is named <c>global::</c>-qualified: a
/// specification in <c>ShoppingCart.Specs.Cart</c> -- the chapter <c>Cart</c> -- that names the aggregate <c>Cart</c>
/// would otherwise bind <c>Cart</c> to the namespace (CS0118), as would one in any chapter of an application with a
/// <c>ShoppingCart.Cart</c> namespace. Every other name, and a file with none, is left exactly as it was written.
/// GH-6669: <c>write-specs</c> qualifies what it writes from a board the same way (<see cref="For"/>).
/// </summary>
internal sealed class ShadowedTypeNames
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private readonly IReadOnlyDictionary<string, string> _types;
    private readonly IReadOnlyList<string> _namespaces;

    /// <param name="types">The types the code may name, by simple name, with the namespace each is declared in.</param>
    /// <param name="namespaces">Every namespace the compilation has, as far as the scaffold knows them.</param>
    public ShadowedTypeNames(IReadOnlyDictionary<string, string> types, IEnumerable<string> namespaces)
    {
        _types = types;
        _namespaces = namespaces.Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// GH-6669. What <c>write-specs</c> qualifies by: every type the stubs declare, where <paramref name="layout"/> puts it,
    /// the strong-typed identifiers in <paramref name="rootNamespace"/>, and every namespace and top-level type the files
    /// it writes declare -- the stubs, the definitions and the specifications, each chapter a namespace.
    /// </summary>
    public static ShadowedTypeNames For(ModelLayout layout, string rootNamespace, IEnumerable<string> identities, IEnumerable<GeneratedFile> files)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var namespaces = new List<string> { rootNamespace };
        namespaces.AddRange(layout.Namespaces);

        foreach (var type in layout.Types) types.TryAdd(type, layout.NamespaceOf(type));
        foreach (var identity in identities) types.TryAdd(identity, rootNamespace);

        foreach (var file in files)
        {
            var root = CSharpSyntaxTree.ParseText(file.Content, ParseOptions).GetRoot();
            // A namespace's name is inside its own declaration, so its scope is its full name
            foreach (var ns in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()) namespaces.Add(scopeOf(ns.Name));

            foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(x => x.Parent is not BaseTypeDeclarationSyntax))
            {
                types.TryAdd(type.Identifier.ValueText, scopeOf(type));
            }
        }

        return new ShadowedTypeNames(types, namespaces);
    }

    /// <summary><paramref name="code"/>, with every shadowed type name qualified; the same string when nothing is.</summary>
    public string Qualify(string code)
    {
        // Cheap first: a file that mentions no type a namespace could shadow is not parsed at all
        var candidates = _types.Keys.Where(x => code.Contains(x, StringComparison.Ordinal)).ToList();
        if (candidates.Count == 0) return code;

        var root = CSharpSyntaxTree.ParseText(code, ParseOptions).GetRoot();

        // A local, parameter or member that happens to have the type's name is never qualified
        var declared = root.DescendantNodes().SelectMany(declaredNames).ToHashSet(StringComparer.Ordinal);

        var shadowed = root.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(x => _types.ContainsKey(x.Identifier.ValueText) && !declared.Contains(x.Identifier.ValueText) && isTypeReference(x))
            .Where(x => isShadowed(x.Identifier.ValueText, scopeOf(x)))
            .ToList();
        if (shadowed.Count == 0) return code;

        return root.ReplaceNodes(shadowed, (original, _) =>
                SyntaxFactory.ParseName(SliceScaffolder.GlobalName(original.Identifier.ValueText, _types[original.Identifier.ValueText]))
                    .WithTriviaFrom(original))
            .ToFullString();
    }

    // GH-6669: C# looks a simple name up in each enclosing namespace, innermost first, so code in the namespace the type
    // is declared in -- the chapter Cart's own definition, beside the aggregate Cart -- finds the type before any namespace
    // further out; only one found nearer than that shadows it (SliceScaffolder.NamesANamespace, from there in)
    private bool isShadowed(string name, string scope)
    {
        var declaredIn = _types[name];
        if (scope == declaredIn) return false;
        if (declaredIn.Length > 0 && !scope.StartsWith(declaredIn + ".", StringComparison.Ordinal))
        {
            return SliceScaffolder.NamesANamespace(name, scope, _namespaces);
        }

        // The type's own namespace encloses the code: only a namespace inside it, nearer the code, can shadow the type
        var nearer = declaredIn.Length == 0 ? scope : scope[(declaredIn.Length + 1)..];
        return SliceScaffolder.NamesANamespace(name, nearer,
            _namespaces.Where(x => declaredIn.Length == 0 || x.StartsWith(declaredIn + ".", StringComparison.Ordinal))
                .Select(x => declaredIn.Length == 0 ? x : x[(declaredIn.Length + 1)..]));
    }

    private static string scopeOf(SyntaxNode node)
        => string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(x => x.Name.ToString()));

    private static IEnumerable<string> declaredNames(SyntaxNode node) => node switch
    {
        VariableDeclaratorSyntax x => [x.Identifier.ValueText],
        ParameterSyntax x => [x.Identifier.ValueText],
        SingleVariableDesignationSyntax x => [x.Identifier.ValueText],
        PropertyDeclarationSyntax x => [x.Identifier.ValueText],
        MethodDeclarationSyntax x => [x.Identifier.ValueText],
        _ => []
    };

    // A name in a position where a type, or a type's static member, is named -- not the member side of a.b, an
    // argument or initializer name, or anything already qualified
    private static bool isTypeReference(IdentifierNameSyntax name)
    {
        if (name.Ancestors().Any(x => x is UsingDirectiveSyntax)) return false;
        if (name.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(x => x.Name.Span.Contains(name.Span))) return false;

        return name.Parent switch
        {
            QualifiedNameSyntax x => x.Left == name,
            AliasQualifiedNameSyntax => false,
            MemberAccessExpressionSyntax x => x.Expression == name,
            MemberBindingExpressionSyntax => false,
            NameEqualsSyntax or NameColonSyntax => false,
            AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } x => x.Left != name,
            _ => true
        };
    }
}
