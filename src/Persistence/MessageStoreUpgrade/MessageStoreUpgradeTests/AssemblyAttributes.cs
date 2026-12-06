// Every test builds a store from scratch out of process, listens on TCP and starts a Wolverine host against it; one at
// a time keeps the hosts, ports and the 6.x seeder's own process from tripping over each other
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
