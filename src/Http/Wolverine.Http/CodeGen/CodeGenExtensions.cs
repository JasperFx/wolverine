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
