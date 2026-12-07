using Aspire.Hosting;

// What the Aspire AppHost SDK generates for each <ProjectReference> of an AppHost project. The AppHost snippets of
// the Aspire samples in https://github.com/JasperFx/CritterStackSamples name their pinger projects this way.
namespace Projects;

public class AspireWithLocalStack_Pinger : IProjectMetadata
{
    public string ProjectPath => "../Pinger/AspireWithLocalStack.Pinger.csproj";
}

public class AspireWithPubsub_Pinger : IProjectMetadata
{
    public string ProjectPath => "../Pinger/AspireWithPubsub.Pinger.csproj";
}

public class AspireWithPulsar_Pinger : IProjectMetadata
{
    public string ProjectPath => "../Pinger/AspireWithPulsar.Pinger.csproj";
}
