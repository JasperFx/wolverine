using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx.CommandLine;
using JasperFx.Core;
using Wolverine.Tracking;

namespace Wolverine.Configuration.Capabilities;

public class CapabilitiesInput : NetCoreInput
{
    [Description("Name of the file to write the capabilities as json")]
    public string FileName { get; set; } = "wolverine.json";
}

[Description("Write the Wolverine capabilities of this application as JSON, to wolverine.json by default", Name = "capabilities")]
public class CapabilitiesCommand : JasperFxAsyncCommand<CapabilitiesInput>
{
    public CapabilitiesCommand()
    {
        Usage("Write the Wolverine capabilities to wolverine.json");
        // GH-6420. Without the argument this usage could never match, so `capabilities x.json` was refused
        Usage("Write the Wolverine capabilities to the designated file name").Arguments(x => x.FileName);
    }

    // CapabilitiesCommand is a CLI tool (dotnet run -- capabilities) — not on the
    // dispatch hot path. The JsonSerializer.SerializeAsync<TValue> overload is
    // reflection-based; the ServiceCapabilities type tree is bounded but
    // sufficiently large that a JsonSerializerContext upgrade is a separate
    // refactor (chunk N's NodeRecord precedent). Suppress at the leaf and
    // document the migration target.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "CLI tool, not dispatch path; ServiceCapabilities serialization should migrate to JsonSerializerContext (see chunk N pattern). See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "CLI tool, not dispatch path; ServiceCapabilities serialization should migrate to JsonSerializerContext (see chunk N pattern). See AOT guide.")]
    public override async Task<bool> Execute(CapabilitiesInput input)
    {
        if (input.FileName.IsEmpty())
        {
            Console.WriteLine("No file name supplied.");
            return false;
        }
        
        // GH-6420. A full start, unlike describe's lightweight one: the snapshot reports what the running application
        // would report to CritterWatch, and a lightweight start changes that. It stubs the external transports, so
        // endpoints a routing convention adds as the transports start are missing and the brokers lose their
        // connection details, and it reports the durability mode as MediatorOnly with the durability agent off
        using var host = input.BuildHost();
        await host.StartAsync();

        var runtime = host.GetRuntime();

        var capabilities = await ServiceCapabilities.ReadFrom(runtime, null, CancellationToken.None);

        await using var stream = new FileStream(input.FileName, FileMode.Create);

        await JsonSerializer.SerializeAsync(stream, capabilities);

        await stream.FlushAsync();
        
        Console.WriteLine("Wrote Wolverine ServiceCapabilities to " + input.FileName.ToFullPath());

        // Stop before the host is disposed, so this node removes itself from node persistence and the durable
        // receivers release their inbox rows while the database is still there to talk to
        await host.StopAsync();

        return true;
    }
}