global using Xunit;

// The actor types of these specifications keep static records of what they did, and every backend runs the same
// actor types, so the whole assembly runs one test at a time. Collections would run beside each other, and the specifications
// have several (GH-7087: Specs/SharedHosts.cs), so running in parallel is turned off as well
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
