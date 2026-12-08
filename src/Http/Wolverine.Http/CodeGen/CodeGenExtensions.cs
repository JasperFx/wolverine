using System.Globalization;
using System.Text;

namespace Wolverine.Http.CodeGen;

internal static class CodeGenExtensions
{
    /// <summary>
    ///     A query string, form or header name as a generated variable name: every character a C# identifier
    ///     cannot hold, such as the brackets in <c>filter[status]</c>, becomes an underscore, and a name that
    ///     cannot start an identifier gets a leading underscore.
    /// </summary>
    /// <remarks>
    ///     F# accepts the same characters, so the name serves both languages. A name that was already an
    ///     identifier keeps its spelling, except that <c>@</c> is replaced too, as F# has no verbatim identifiers.
    /// </remarks>
    public static string SanitizeFormNameForVariable(this string variableName)
    {
        if (variableName.Length == 0)
        {
            return variableName;
        }

        var builder = new StringBuilder(variableName.Length + 1);
        foreach (var character in variableName)
        {
            builder.Append(canContinueIdentifier(character) ? character : '_');
        }

        if (!canStartIdentifier(builder[0]))
        {
            builder.Insert(0, '_');
        }

        return builder.ToString();
    }

    /// <summary>
    ///     GH-6322. Whether a generated local can't be named <paramref name="identifier"/>: a C# or F# keyword
    ///     (the generated code is either language), or a lone underscore, which both languages read as a discard.
    /// </summary>
    public static bool IsReservedIdentifier(this string identifier)
    {
        return identifier == "_" || CSharpKeywords.Contains(identifier) || FSharpKeywords.Contains(identifier);
    }

    /// <summary>
    ///     GH-6322. The name a binding variable can declare as a local: its sanitised name, with an underscore
    ///     appended when that name is a keyword.
    /// </summary>
    public static string ToBindingVariableName(this string name)
    {
        var sanitised = name.SanitizeFormNameForVariable();
        return sanitised.IsReservedIdentifier() ? sanitised + "_" : sanitised;
    }

    // Reserved keywords only. Contextual keywords such as var, value or async are legal local names
    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while"
    };

    // Keywords and the identifiers F# reserves for future use
    private static readonly HashSet<string> FSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "and", "as", "assert", "base", "begin", "class", "default", "delegate", "do", "done",
        "downcast", "downto", "elif", "else", "end", "exception", "extern", "false", "finally", "fixed", "for",
        "fun", "function", "global", "if", "in", "inherit", "inline", "interface", "internal", "lazy", "let",
        "match", "member", "module", "mutable", "namespace", "new", "not", "null", "of", "open", "or", "override",
        "private", "public", "rec", "return", "select", "sig", "static", "struct", "then", "to", "true", "try",
        "type", "upcast", "use", "val", "void", "when", "while", "with", "yield", "const", "break", "checked",
        "component", "constraint", "continue", "event", "external", "include", "mixin", "parallel", "process",
        "protected", "pure", "sealed", "tailcall", "trait", "virtual"
    };

    /// <summary>
    ///     GH-6322. The stem for the extra locals a collection binding declares (<c>{stem}Value</c>,
    ///     <c>{stem}_List</c>): the variable's own local name, which the chain has already made unique, or, for a
    ///     value bound straight onto a property, its sanitised binding name.
    /// </summary>
    public static string LocalNameRoot(this HttpElementVariable variable)
    {
        return variable.Usage.Contains('.') ? variable.Name.ToBindingVariableName() : variable.Usage;
    }

    /// <summary>
    ///     GH-6322. The form field an <c>IFormFile</c> or <c>IFormFileCollection</c> parameter is read from: its
    ///     <c>[FromForm(Name = …)]</c>, or its own name
    /// </summary>
    public static string FormNameFor(this System.Reflection.ParameterInfo parameter)
    {
        var name = parameter.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.FromFormAttribute), true)
            .OfType<Microsoft.AspNetCore.Mvc.FromFormAttribute>().FirstOrDefault()?.Name;

        return string.IsNullOrEmpty(name) ? parameter.Name! : name;
    }

    // The identifier grammar in the C# specification, by Unicode category
    private static bool canStartIdentifier(char character)
    {
        return character == '_' || CharUnicodeInfo.GetUnicodeCategory(character) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.LetterNumber => true,
            _ => false
        };
    }

    private static bool canContinueIdentifier(char character)
    {
        return canStartIdentifier(character) || CharUnicodeInfo.GetUnicodeCategory(character) switch
        {
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation
                or UnicodeCategory.Format => true,
            _ => false
        };
    }
}
