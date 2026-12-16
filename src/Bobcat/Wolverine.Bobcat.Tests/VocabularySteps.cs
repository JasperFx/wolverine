using System.Reflection;
using Bobcat;
using Bobcat.CritterStack;

namespace Wolverine.Bobcat.Tests.UnawaitedSteps;

// GH-6720: the awaitable steps of a WolverineFx.Bobcat vocabulary assembly, and whether each carries a marker BOBCAT043
// recognises on Bobcat 1.5.0. Linked into Wolverine.Bobcat.Http.Tests too, for the HTTP vocabulary.
internal static class VocabularySteps
{
    private static readonly string[] StepAttributeNames =
        ["GivenAttribute", "WhenAttribute", "ThenAttribute", "CheckAttribute", "StepAttribute", "BobcatStepAttribute"];

    private static readonly Type[] EventModelAttributes =
    [
        typeof(EventModelRoleAttribute), typeof(EventModelTriggerAttribute), typeof(EventModelActAttribute),
        typeof(EventModelOutcomeAttribute)
    ];

    private static readonly string[] Keywords = ["Given", "When", "Then", "After"];

    /// <summary>
    /// The public steps returning Task or ValueTask declared on the scenario vocabulary in <paramref name="assembly" />:
    /// what carries [StepText], or opens with a step keyword.
    /// </summary>
    public static IEnumerable<MethodInfo> Awaitable(Assembly assembly)
        => assembly.GetExportedTypes()
            .Where(isVocabulary)
            .SelectMany(x => x.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(x => !x.IsSpecialName && isAwaitable(x.ReturnType))
            .Where(x => x.GetCustomAttribute<StepTextAttribute>(inherit: true) != null || opensWithAKeyword(x.Name));

    public static bool CarriesAMarker(MethodInfo method)
        => method.GetCustomAttributes(inherit: true).Any(attribute =>
            EventModelAttributes.Contains(attribute.GetType()) || isStepAttribute(attribute.GetType()));

    public static string Describe(MethodInfo method)
        => $"{method.DeclaringType!.Name}.{method.Name}({string.Join(", ", method.GetParameters().Select(x => x.ParameterType.Name))})";

    private static bool isVocabulary(Type type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (current == typeof(CritterStackScenario) || current == typeof(CritterStackSpec)) return true;
        }

        return false;
    }

    private static bool isAwaitable(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        return definition == typeof(Task) || definition == typeof(Task<>) || definition == typeof(ValueTask) ||
               definition == typeof(ValueTask<>);
    }

    private static bool isStepAttribute(Type type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (StepAttributeNames.Contains(current.Name)) return true;
        }

        return false;
    }

    private static bool opensWithAKeyword(string name)
        => Keywords.Any(k => name.StartsWith(k, StringComparison.Ordinal)
                             && (name.Length == k.Length || char.IsUpper(name[k.Length])));
}
