// GH-6393: ReadyToRun smoke for runtime-async. See the csproj header. Run by CIAotSmoke after
// `dotnet publish -f net11.0 -p:PublishReadyToRun=true` with the expect-ready-to-run argument.
using System.Reflection;
using System.Reflection.PortableExecutable;
using JasperFx.CodeGeneration;
using Wolverine;
using Wolverine.Http;

var expectReadyToRun = args.Contains("expect-ready-to-run");
var failures = new List<string>();

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWolverine(opts =>
{
    opts.ServiceName = "ready-to-run-smoke";
    opts.Durability.Mode = DurabilityMode.Solo;
    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PingHandler));

    // Runtime-compiled handlers, so the generated code goes through CodeGeneration.UseRuntimeAsync as well
    opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
});
builder.Services.AddWolverineHttp();
builder.WebHost.UseUrls("http://127.0.0.1:0");

var app = builder.Build();
app.MapWolverineEndpoints();
await app.StartAsync();

try
{
    var bus = app.Services.GetRequiredService<IMessageBus>();
    var pong = await bus.InvokeAsync<Pong>(new Ping("hello"));
    if (pong.Text != "HELLO") failures.Add($"InvokeAsync returned '{pong.Text}'");

    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    var body = await client.GetStringAsync("/ready-to-run/42");
    if (body != "HTTP 42") failures.Add($"GET /ready-to-run/42 returned '{body}'");

#if NET11_0_OR_GREATER
    if (!app.Services.GetRequiredService<WolverineOptions>().CodeGeneration.UseRuntimeAsync)
    {
        failures.Add("CodeGeneration.UseRuntimeAsync is false on net11.0");
    }
#endif

    if (expectReadyToRun)
    {
        foreach (var assembly in new[] { typeof(IMessageBus).Assembly, typeof(WolverineGetAttribute).Assembly })
        {
            var name = assembly.GetName().Name;
            using var pe = new PEReader(File.OpenRead(assembly.Location));
            var readyToRun = pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size > 0;
            if (!readyToRun) failures.Add($"{name} is not a ReadyToRun image");

            // MethodImplAttributes.Async (0x2000) marks a runtime-async method
            var runtimeAsync = assembly.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                                              BindingFlags.Public | BindingFlags.NonPublic))
                .Count(m => ((int)m.MethodImplementationFlags & 0x2000) != 0);

            Console.WriteLine($"{name}: ReadyToRun={readyToRun}, runtime-async methods={runtimeAsync}");

#if WOLVERINE_RUNTIME_ASYNC
            if (runtimeAsync == 0) failures.Add($"{name} has no runtime-async methods");
#endif
        }
    }
}
catch (Exception e)
{
    failures.Add(e.ToString());
}
finally
{
    await app.StopAsync();
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("ReadyToRun smoke FAILED:");
    foreach (var failure in failures) Console.Error.WriteLine("  " + failure);
    return 1;
}

Console.WriteLine("ReadyToRun smoke passed");
return 0;

public record Ping(string Text);

public record Pong(string Text);

public static class PingHandler
{
    public static async Task<Pong> Handle(Ping ping, CancellationToken token)
    {
        await Task.Yield();
        return new Pong(ping.Text.ToUpperInvariant());
    }
}

public static class ReadyToRunEndpoint
{
    [WolverineGet("/ready-to-run/{id}")]
    public static async Task<string> Get(int id, IMessageBus bus)
    {
        var pong = await bus.InvokeAsync<Pong>(new Ping("http " + id));
        return pong.Text;
    }
}
