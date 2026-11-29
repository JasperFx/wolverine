using JasperFx;

// write-specs is discovered by JasperFx's command line, like Wolverine's own scaffold, in any application that
// references this package (GH-5082)
[assembly: JasperFxAssembly]

// GH-6009: `scaffold --pending-specs` is core Wolverine's command; the specifications it asks for are written here,
// by the writer write-specs uses, so the package names its implementation for the command to find
[assembly: Wolverine.Configuration.EventModeling.Scaffolding.PendingSpecScaffolder(typeof(Wolverine.Bobcat.EventModel.PendingSpecScaffolder))]
