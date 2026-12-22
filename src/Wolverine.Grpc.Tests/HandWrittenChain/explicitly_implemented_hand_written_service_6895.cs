using System.ServiceModel;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.CodeGeneration.Services;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc;
using Shouldly;
using Xunit;

namespace Wolverine.Grpc.Tests.HandWrittenChain;

// GH-6895. The delegation wrapper of a hand-written service called the RPC on the service class itself, so a class that
// implements its contract explicitly -- as every F# class does -- failed to compile with CS1061. It is called through
// the contract now
public class explicitly_implemented_hand_written_service_6895
{
    [Fact]
    public async Task the_wrapper_calls_an_explicitly_implemented_rpc_through_the_contract()
    {
        var registry = new ServiceCollection();
        registry.AddTransient<IServiceVariableSource>(c =>
            new ServiceCollectionServerVariableSource((ServiceContainer)c.GetRequiredService<IServiceContainer>()));
        registry.AddSingleton<IServiceCollection>(registry);
        registry.AddSingleton<IServiceContainer, ServiceContainer>();
        registry.AddSingleton<IAssemblyGenerator, JasperFx.RuntimeCompiler.AssemblyGenerator>();

        var services = registry.BuildServiceProvider();
        var container = services.GetRequiredService<IServiceContainer>();
        var parent = new GrpcGraph(new WolverineOptions { ApplicationAssembly = GetType().Assembly }, container);

        var chain = new HandWrittenGrpcServiceChain(typeof(ExplicitlyImplementedService)) { Parent = parent };
        chain.As<ICodeFile>().InitializeSynchronously(parent.Rules, parent, parent.Container.Services);

        chain.GeneratedType.ShouldNotBeNull();

        var wrapper = (IExplicitlyImplementedService)Activator.CreateInstance(chain.GeneratedType!, services)!;
        var reply = await wrapper.Echo(new HandWrittenTestRequest { Text = "explicit" });

        reply.Echo.ShouldBe("explicit, explicitly");
    }
}

[ServiceContract]
public interface IExplicitlyImplementedService
{
    Task<HandWrittenTestReply> Echo(HandWrittenTestRequest request, CallContext context = default);
}

// No "GrpcService" suffix and no [WolverineGrpcService]: built directly by the test above, never discovered
public class ExplicitlyImplementedService : IExplicitlyImplementedService
{
    Task<HandWrittenTestReply> IExplicitlyImplementedService.Echo(HandWrittenTestRequest request, CallContext context)
        => Task.FromResult(new HandWrittenTestReply { Echo = $"{request.Text}, explicitly" });
}
