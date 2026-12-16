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
            .Where(x => SliceScaffolder.NamesANamespace(x.Identifier.ValueText, scopeOf(x), _namespaces))
            .ToList();
        if (shadowed.Count == 0) return code;

        return root.ReplaceNodes(shadowed, (original, _) =>
                SyntaxFactory.ParseName(SliceScaffolder.GlobalName(original.Identifier.ValueText, _types[original.Identifier.ValueText]))
                    .WithTriviaFrom(original))
            .ToFullString();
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
