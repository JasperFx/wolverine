using System.Text.Json;
using JasperFx;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CoreTests.Acceptance;

public class capabilities_command
{
    [Fact]
    public async Task writes_to_wolverine_json_without_a_file_name()
    {
        var path = Path.Combine(Directory.GetCurrentDirectory(), "wolverine.json");
        if (File.Exists(path)) File.Delete(path);

        var exitCode = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.ServiceName = "capabilities-default-file")
            .RunJasperFxCommands(["capabilities"]);

        exitCode.ShouldBe(0);
        serviceNameIn(path).ShouldBe("capabilities-default-file");
    }

    // GH-6420. The file name usage declared no argument, so `capabilities x.json` was refused as invalid usage
    [Fact]
    public async Task writes_to_the_file_name_given_as_the_argument()
    {
        var directory = Path.Combine(Path.GetTempPath(), "capabilities-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "x.json");

        try
        {
            var exitCode = await Host.CreateDefaultBuilder()
                .UseWolverine(opts => opts.ServiceName = "capabilities-named-file")
                .RunJasperFxCommands(["capabilities", path]);

            exitCode.ShouldBe(0);
            serviceNameIn(path).ShouldBe("capabilities-named-file");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string? serviceNameIn(string path)
    {
        File.Exists(path).ShouldBeTrue();

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("Properties").EnumerateArray()
            .Single(x => x.GetProperty("Name").GetString() == "ServiceName")
            .GetProperty("Value").GetString();
    }
}
