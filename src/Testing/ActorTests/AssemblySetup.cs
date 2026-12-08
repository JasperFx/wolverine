global using Xunit;

// The actor types of these specifications keep static records of what they did, and every backend runs the same
// actor types, so the whole assembly runs one test at a time
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
