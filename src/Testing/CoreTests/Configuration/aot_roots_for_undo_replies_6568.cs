using CoreTests.Persistence.Sagas;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
///     GH-6568. <c>SagaUndo.TryConvertToUndoReply</c> builds an <c>UndoReply&lt;TSaga&gt;</c> with
///     <c>Activator.CreateInstance</c> at runtime, in a native image too, and its suppression says the constructor
///     survives because the generated rooting block names the closed type. This is what makes that true: the saga's own
///     chain handles <c>UndoReply&lt;TSaga&gt;</c>, so it is a routed message type, rooted with
///     <c>DynamicallyAccessedMemberTypes.All</c>.
/// </summary>
public class aot_roots_for_undo_replies_6568
{
    [Fact]
    public void the_undo_reply_of_a_compensating_saga_is_rooted()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Discovery.DisableConventionalDiscovery()
                        .IncludeType(typeof(PartySaga))
                        .IncludeType(typeof(PartyCaterer));
                })
                .Build();

            var collections = host.Services.GetServices<ICodeFileCollection>().ToArray();
            var code = new DynamicCodeBuilder(host.Services, collections)
            {
                ServiceVariableSource = host.Services.GetService<IServiceVariableSource>()
            }.GenerateAllCode();

            code.ShouldContain(
                "DynamicDependency(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.All, typeof(global::Wolverine.Persistence.Sagas.UndoReply<CoreTests.Persistence.Sagas.PartySaga>))");
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }
}
