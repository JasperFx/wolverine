using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Wolverine.Persistence.EventSourcing;
using Xunit;

namespace CoreTests.Persistence;

/// <summary>
///     GH-6478. The decider workflow finds the command's expected-version member directly, instead of
///     constructing JasperFx's <see cref="AggregateVersioning{T}" /> over the command type with
///     <c>CloseAndBuildAs</c> (which a Native AOT image could not do: the constructor was trimmed). Since JasperFx
///     3.26.0 (jasperfx#1403) Wolverine asks <see cref="AggregateVersioning.VersionMemberFor" /> rather than keeping
///     its own copy of the rule. Every shape here is held to three answers: the member named in the test, the one
///     <see cref="AggregateVersioning.VersionMemberFor" /> picks, and the one <see cref="AggregateVersioning{T}" />
///     itself picks under the JIT, so a change to JasperFx's rule, or Wolverine drifting from it, fails here.
/// </summary>
public class finding_the_command_version_member_6478
{
    public static IEnumerable<object?[]> Shapes() =>
    [
        [typeof(NoVersionMember6478), null],
        [typeof(IntVersionProperty6478), nameof(IntVersionProperty6478.Version)],
        [typeof(LongVersionProperty6478), nameof(LongVersionProperty6478.Version)],
        [typeof(LowerCaseVersionField6478), nameof(LowerCaseVersionField6478.version)],
        [typeof(UpperCaseVersionProperty6478), nameof(UpperCaseVersionProperty6478.VERSION)],
        [typeof(PrivateSetterVersion6478), nameof(PrivateSetterVersion6478.Version)],
        [typeof(ReadOnlyVersionProperty6478), null],
        [typeof(StringVersionProperty6478), null],
        [typeof(IgnoredVersionProperty6478), null],
        [typeof(MarkedMemberWinsOverVersionName6478), nameof(MarkedMemberWinsOverVersionName6478.ExpectedRevision)],
        [typeof(MarkedFieldWinsOverVersionProperty6478), nameof(MarkedFieldWinsOverVersionProperty6478.Revision)],
        [typeof(MarkedStringMemberIsNotAVersion6478), nameof(MarkedStringMemberIsNotAVersion6478.Version)],
        [typeof(InheritedVersionProperty6478), nameof(VersionedCommandBase6478.Version)],
        [typeof(StructCommandWithVersion6478), nameof(StructCommandWithVersion6478.Version)]
    ];

    [Theory]
    [MemberData(nameof(Shapes))]
    public void finds_the_member_jasperfx_would(Type commandType, string? expected)
    {
        var member = AggregateHandling.DetermineVersionMember(commandType);

        member?.Name.ShouldBe(expected);
        if (expected == null) member.ShouldBeNull();

        var versioning = (IAggregateVersioning)Activator.CreateInstance(
            typeof(AggregateVersioning<>).MakeGenericType(commandType), AggregationScope.SingleStream)!;

        describe(member).ShouldBe(describe(versioning.VersionMember));
        describe(member).ShouldBe(describe(AggregateVersioning.VersionMemberFor(commandType)));
    }

    private static string? describe(MemberInfo? member) =>
        member == null ? null : $"{member.DeclaringType!.FullNameInCode()}.{member.Name} ({member.MemberType})";
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public class Version6478Attribute : Attribute, IVersionAttribute;

public record NoVersionMember6478(Guid Id, string Name);

public record IntVersionProperty6478(Guid Id, int Version);

public record LongVersionProperty6478(Guid Id, long Version);

public class LowerCaseVersionField6478
{
    public Guid Id;
    public long version;
}

public class UpperCaseVersionProperty6478
{
    public Guid Id { get; set; }
    public int VERSION { get; set; }
}

public class PrivateSetterVersion6478
{
    public Guid Id { get; set; }
    public long Version { get; private set; }
}

public class ReadOnlyVersionProperty6478
{
    public Guid Id { get; set; }
    public long Version => 3;
}

public record StringVersionProperty6478(Guid Id, string Version);

public class IgnoredVersionProperty6478
{
    public Guid Id { get; set; }

    [JasperFxIgnore]
    public long Version { get; set; }
}

public class MarkedMemberWinsOverVersionName6478
{
    public Guid Id { get; set; }
    public long Version { get; set; }

    [Version6478]
    public long ExpectedRevision { get; set; }
}

public class MarkedFieldWinsOverVersionProperty6478
{
    public Guid Id { get; set; }
    public long Version { get; set; }

    [Version6478]
    public int Revision;
}

public class MarkedStringMemberIsNotAVersion6478
{
    public Guid Id { get; set; }

    [Version6478]
    public string Tag { get; set; } = "";

    public int Version { get; set; }
}

public abstract class VersionedCommandBase6478
{
    public long Version { get; set; }
}

public class InheritedVersionProperty6478 : VersionedCommandBase6478
{
    public Guid Id { get; set; }
}

public record struct StructCommandWithVersion6478(Guid Id, long Version);
