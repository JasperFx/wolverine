using JasperFx.CommandLine;
using JasperFx.CommandLine.Help;
using JasperFx.Core.Reflection;
using Spectre.Console;
using Wolverine;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance;

// GH-7034. `help <command>` writes each flag's description into a Spectre.Console table, which reads square brackets as
// markup, so `help scaffold` stopped with "Encountered malformed markup tag" on the description of --documents. Every
// command Wolverine ships has to render its help
public class help_for_every_command_7034
{
    public static TheoryData<string> CommandTypes()
    {
        var data = new TheoryData<string>();
        foreach (var type in typeof(WolverineOptions).Assembly.GetExportedTypes()
                     .Where(x => x.IsConcrete() && x.Closes(typeof(IJasperFxCommand<>)))
                     .OrderBy(x => x.FullName))
        {
            data.Add(type.FullName!);
        }

        return data;
    }

    // What `help <command>` writes, through the same UsageGraph JasperFx's help command uses
    private static (string Help, string CommandName) helpFor(Type commandType)
    {
        var usage = new UsageGraph(commandType);

        var writer = new StringWriter();
        var original = AnsiConsole.Console;
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors
        });

        try
        {
            usage.WriteUsages("app");
        }
        finally
        {
            AnsiConsole.Console = original;
        }

        return (writer.ToString(), usage.CommandName);
    }

    [Theory]
    [MemberData(nameof(CommandTypes))]
    public void the_help_of_the_command_renders(string commandTypeName)
    {
        var (help, commandName) = helpFor(typeof(WolverineOptions).Assembly.GetType(commandTypeName)!);

        help.ShouldContain(commandName);
    }

    [Fact]
    public void the_help_of_scaffold_lists_the_documents_flag()
    {
        // The repro's own case: the flags of scaffold, --documents among them
        var (help, _) = helpFor(typeof(ScaffoldCommand));

        help.ShouldContain("--documents");
        help.ShouldContain("ScaffoldDocuments");
    }
}
