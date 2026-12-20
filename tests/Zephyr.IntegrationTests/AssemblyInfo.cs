// A test can run a compiler with four solver workers, an editor server
// and a child process. Bound the number of concurrent integration scenarios
// independently of the CPU count reported by the build agent.
[assembly: CollectionBehavior(MaxParallelThreads = 4)]
