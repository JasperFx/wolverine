using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Wolverine.Configuration;

/// <summary>
///     GH-4810. Checks, from inside a running Native AOT image, that the types a generated registry roots really
///     survived: <see cref="Wolverine.Runtime.Handlers.HandlerRegistry.RootedTypes" /> and its HTTP twin.
/// </summary>
/// <remarks>
///     <para>
///         Meant for smoke tests and an application's own native-image self-check, not for production paths. It
///         exists because the failure it looks for produces no diagnostic at any earlier stage: a
///         <c>[DynamicDependency]</c> over a value-type instantiation is accepted, the root is emitted correctly,
///         and ILC simply generates no code for it (GH-4805). The first sign used to be a production crash.
///     </para>
///     <para>
///         The checks are the ones measured on GH-4810. A constructed generic with a public parameterless
///         constructor is instantiated, which is exactly where GH-4805 blocker 1 and GH-4778's
///         <c>MissingMethodException</c> fire. Any other constructed generic must still have its constructors,
///         and any other class must still have members (GH-4825's <c>SideEffectPolicy</c> asking a trimmed
///         <c>IStartStream</c> for <c>Execute</c> and getting null). Interfaces are rooted for their metadata and
///         type handle only; a member-less marker interface legitimately has no members, so they are not checked.
///     </para>
/// </remarks>
public static class AotRootVerification
{
    /// <summary>
    ///     Verify each rooted type, returning one description per type that did not survive. Empty is a pass.
    /// </summary>
    public static IReadOnlyList<string> Verify(IEnumerable<Type> rootedTypes)
    {
        var failures = new List<string>();

        foreach (var type in rootedTypes)
        {
            try
            {
                var problem = verify(type);
                if (problem != null)
                {
                    failures.Add($"{type.FullName}: {problem}");
                }
            }
            catch (Exception e)
            {
                failures.Add($"{type.FullName}: {e.GetType().Name}: {e.Message}");
            }
        }

        return failures;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "GH-4810. See Verify: instantiating the rooted type is the check, and a missing constructor is the finding.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification =
            "GH-4810. Verification, not construction: every type here is named by the emitted rooting block with DynamicallyAccessedMemberTypes.All, and a member that is missing in spite of that is the finding this method exists to report.")]
    private static string? verify(Type type)
    {
        if (type.IsInterface)
        {
            return null;
        }

        if (type.IsConstructedGenericType)
        {
            if (!type.IsAbstract && type.GetConstructor(Type.EmptyTypes) != null)
            {
                return Activator.CreateInstance(type) == null ? "could not be instantiated" : null;
            }

            return type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length == 0
                ? "no constructors survived"
                : null;
        }

        return type.GetMembers().Length == 0 ? "no members survived" : null;
    }
}
