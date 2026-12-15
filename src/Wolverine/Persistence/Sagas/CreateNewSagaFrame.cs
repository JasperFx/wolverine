using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;

namespace Wolverine.Persistence.Sagas;

internal class CreateNewSagaFrame : SyncFrame
{
    public CreateNewSagaFrame(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)]
        Type sagaType)
    {
        if (!sagaType.HasDefaultConstructor())
        {
            throw new ArgumentOutOfRangeException(nameof(sagaType),
                $"For now, Wolverine requires that Saga types have a public, no-arg default constructor. Missing on {sagaType.FullNameInCode()}");
        }

        Saga = new Variable(sagaType, this);
    }

    public Variable Saga { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"var {Saga.Usage} = {NewInstanceCode(Saga.VariableType)};");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"{Saga.FSharpAssignmentUsage} = {NewInstanceFSharpCode(Saga.VariableType)}");
        Next?.GenerateFSharpCode(method, writer);
    }

    /// <summary>
    /// GH-6601. The expression that creates a new, empty saga. <c>new T()</c> does not compile (CS9035) for a saga with
    /// <c>required</c> members that its parameterless constructor does not set, so such a saga is created with
    /// <see cref="Activator.CreateInstance{T}()" />, which runs the same constructor and field initializers. Its type
    /// parameter is annotated for the public parameterless constructor, so the generated code stays trim and AOT safe.
    /// Every other saga keeps <c>new T()</c>, so existing generated code does not change
    /// </summary>
    internal static string NewInstanceCode(Type sagaType) => NeedsActivator(sagaType)
        ? $"{typeof(Activator).FullName}.{nameof(Activator.CreateInstance)}<{sagaType.FullNameInCode()}>()"
        : $"new {sagaType.FullNameInCode()}()";

    /// <inheritdoc cref="NewInstanceCode" />
    internal static string NewInstanceFSharpCode(Type sagaType) => NeedsActivator(sagaType)
        ? $"{typeof(Activator).FullName}.{nameof(Activator.CreateInstance)}<{sagaType.FSharpName()}>()"
        : $"{sagaType.FSharpName()}()";

    /// <summary>
    /// GH-6601. Does the saga type, or one of its base types, declare <c>required</c> members that its parameterless
    /// constructor does not promise to set with <see cref="SetsRequiredMembersAttribute" />?
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Saga types are application-rooted through handler discovery and must have a public default constructor (CreateNewSagaFrame and CreateMissingSagaFrame refuse one without); this only reads that constructor's attributes")]
    internal static bool NeedsActivator(Type sagaType)
    {
        var constructor = sagaType.GetConstructor(Type.EmptyTypes);
        if (constructor != null && constructor.IsDefined(typeof(SetsRequiredMembersAttribute), false)) return false;

        for (var type = sagaType; type != null && type != typeof(object); type = type.BaseType)
        {
            if (type.IsDefined(typeof(RequiredMemberAttribute), false)) return true;
        }

        return false;
    }
}
